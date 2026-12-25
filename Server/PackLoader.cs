using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using System.Reflection;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Models.Common;

namespace VisitAPI.Server;

/// VisitAPI 服务端的总入口（开服时跑一次）：把内容包编译好的数据灌进原生表（任务、对话、好感、章节、文案、日记、章节先后、
/// 图片 / 声音网址、场景、变量组、兵种物品池、剧情物品刷新点），挂原生做不到的补丁，再把已有存档按新数据补一遍。
/// 客户端插件要的数据由各个 *Router 按请求端出去，不在这里。
/// PostLoad：排在数据库导入之后，原生表已经在内存里。
/// ⚠️ 每一步各包一层 try（Step）：SPT 逐个 await IOnLoad、不接异常，哪一步抛出来整个服务端就起不来。
[Injectable(typePriority: OnLoadOrder.PostLoad)]
public class PackLoader(
    ISptLogger<PackLoader> log,
    QuestInjector quests,
    DialogueFinishPatcher finish,
    ChapterGate chapterGate,
    NotesInjector notes,
    DialogueInjector dialogue,
    LocaleInjector locales,
    ImageRoutes images,
    LootLoader loot,
    StoryState story,
    StuckTasks stuck,
    NativeStoryFixes nativeFixes,
    StoryQuestMail mail,
    QuestTraderLock traderLock,
    MenuQuestNotes menuNotes,
    DialogueStanding standing,
    MainStoryChapterHelper chapterRules,
    NativeRewards rewards,
    ChapterOrder chapterOrder,
    AudioRoutes audio,
    SceneTable scenes,
    VariableGroupLoader variableGroups,
    BotLootLoader botLoot,
    TimedQuestList timedList,
    TraderProfiles traderProfiles,
    MapNames mapNames) : IOnLoad
{
    /// 清掉 MainStoryChapterHelper 缓存的章节清单，让它下次按完整的任务表重建。
    /// ⚠️ 存档迁移在 SaveCallbacks 阶段（比 PostLoad 早）就把缓存建好了，那时内容包的章节还没进表，不清的话 SPT 永远不认识它们。
    void ResetChapterRuleCache()
    {
        foreach (var name in new[] { "_taskChapters", "_chapterStarters", "_dialogueAcceptedQuests" })
        {
            var field = typeof(MainStoryChapterHelper).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null) { log.Error($"[VisitAPI] MainStoryChapterHelper 没有字段 {name}，内容包的章节可能开不了"
                + $" / MainStoryChapterHelper has no field {name}, so content pack chapters may not start"); continue; }
            field.SetValue(chapterRules, null);
        }
    }

    /// 开服入口：原版章节补丁先挂；没有内容包就只做原版章节接续，有就按序加载并补存档。
    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        // 原版剧情章节的接续补丁（互斥分支汇合 / 任务表缺任务）先挂上，和内容包没关系，包为空也做
        Step("挂原版章节接续补丁", "hook the stock chapter continuation", () => nativeFixes.Apply());

        var packs = Step<IReadOnlyList<PackInfo>>("找内容包", "find content packs", () => ContentPacks.All(log), Array.Empty<PackInfo>());
        if (packs.Count == 0)
        {
            Step("列对话里接取的隐藏任务", "list hidden quests taken in dialogue", () => nativeFixes.RefreshAfterPacks());
            await StepAsync("原版章节：已有存档接上该接的任务", "stock chapters: start due quests in existing profiles", nativeFixes.AdvanceAllSaved);
            return;
        }

        LoadTables(packs);
        LoadPackFiles(packs);
        Step("清 SPT 的章节规则缓存", "clear SPT's chapter rule cache", () => ResetChapterRuleCache());
        Step("内容包进表后重建原版章节接续的清单", "rebuild the stock chapter continuation lists after loading content packs", () => nativeFixes.RefreshAfterPacks());
        await ReconcileSaved(packs);
    }

    /// 任务 / 对话 / 好感 / 章节 / 文案 / 日记进原生表。
    /// ⚠️ 顺序别调：任务先于日记（日记要翻任务的 notes、找章节）；文案必须排在日记前（日记要把裸 id 文案复制成 `<id> questNoteText`，文案没合进去就复制不到，游戏里显示原始键名）。
    void LoadTables(IReadOnlyList<PackInfo> packs)
    {
        Step("任务进表", "quests into the table", () => quests.Load(packs));
        PrepareQuestRules();
        // 内容包的章节是线性的，SPT 的「上一条完成」规则够用，接续补丁别碰它们
        Step("原版章节接续：排除我们自己的章节", "stock chapter continuation: leave out our own chapters", () => nativeFixes.ExcludeChapters(quests.Files.Where(f => f.Chapter != null).Select(f => f.Chapter!.Value)));
        // 由对话完成的任务（「对话即目标」换成读变量、「做完目标再对话交」保留目标）：必须排在 chapterGate 前，后者要知道哪些任务不能补 instantComplete
        Step("对话完成的任务", "quests finished in dialogue", () => finish.Apply(packs));
        Step("对话进表", "dialogue into the table", () => dialogue.Load(packs));
        // 聊天邀请占位的对话 id，要等对话进表、商人入口对话登记好之后才能换
        Step("聊天邀请指向入口对话", "point chat invites at entry dialogues", () => quests.LinkInviteDialogues());
        // 对话里加 / 减好感：编译器写的变量 → 好感表在包的 standing\ 里
        Step("对话好感表", "dialogue standing tables", () => standing.Load(packs));
        // 要在任务都进表之后做（它要翻章节的任务列表、找启动器）
        Step("章节收尾", "chapter endings", () => chapterGate.Apply(quests.Files, finish.HandIn));
        // 合成的隐藏任务（二选一、加话挂的）的文案键补成空串，免得客户端找不到文案
        Step("文案", "texts", () => locales.Load(packs, quests.ExtraLocaleKeys.Concat(dialogue.AddonLocaleKeys).ToList()));
        Step("日记", "notes", () => notes.Build(quests.Files, quests.ConditionNotes));
        // 要在日记之后：章节进了 mainQuestNotes 才算章节
        Step("剧情页章节先后", "chapter order on the story page", () => chapterOrder.Apply(quests.Files));
    }

    /// 任务刚进表就要记的几条规矩：剧情任务没附件不发信（要在 chapterGate 给非章节任务降级前记下原本的剧情任务）、
    /// 任务完成锁商人（`visitapi.lockTraders`）、菜单里接 / 交任务后日记当场显示、倒计时中的定时任务照样发（这两条只挂补丁）、任务奖励翻回原生。
    void PrepareQuestRules()
    {
        Step("剧情任务没附件不发信", "no mail for story quests without attachments", () => mail.Prepare(quests.Files));
        Step("任务完成锁商人", "lock traders when quests finish", () => traderLock.Prepare(quests.Files));
        Step("菜单里接 / 交任务的日记", "notes for accepting / handing in quests in the menu", () => menuNotes.Prepare());
        Step("倒计时中的定时任务照样发给游戏", "keep sending counting-down timed quests to the game", () => timedList.Apply());
        // visitapi.unlockDialogue / setVariables 翻成原生奖励
        Step("任务奖励翻回原生", "turn quest rewards back into native ones", () => rewards.Apply(quests.Files));
    }

    /// 开服的一步：出错只记下「哪一步 + 异常」，接着做下一步（步骤名中英各一份：what / whatEn）。⚠️ 不能让异常抛出去（SPT 不接，整个服务端起不来）；各加载器自己还逐文件 / 逐条兜着，这一层是最后的保险。
    T Step<T>(string what, string whatEn, Func<T> action, T fallback)
    {
        try { return action(); }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 开服加载「{what}」这一步出错，跳过、接着往下 / Startup step “{whatEn}” failed; skipped, carrying on: {e}");
            return fallback;
        }
    }

    void Step(string what, string whatEn, Action action) => Step(what, whatEn, () => { action(); return 0; }, 0);

    async Task StepAsync(string what, string whatEn, Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { log.Error($"[VisitAPI] 开服加载「{what}」这一步出错，跳过、接着往下 / Startup step “{whatEn}” failed; skipped, carrying on: {e}"); }
    }

    /// 和任务、章节没有先后关系的包文件：图片 / 声音 / 场景网址、变量组、兵种物品池、剧情物品刷新点（战利品进图时才生成），
    /// 再核一遍 spawns / zones / npcs 写的地图名（只报不改）。兵种物品池要查包物品，包物品在 TraderRegistration 那档已经进表（ItemLoader）。
    void LoadPackFiles(IReadOnlyList<PackInfo> packs)
    {
        Step("图片网址", "image URLs", () => images.Register(packs));
        Step("抉择窗的图", "key-choice window pictures", () => images.CheckChoices(packs));
        Step("声音网址", "sound URLs", () => audio.Register(packs));
        Step("场景表", "scene table", () => scenes.Build(packs));
        Step("变量组", "variable groups", () => variableGroups.Load(packs));
        Step("兵种物品池", "bot loot", () => botLoot.Apply(packs));
        Step("剧情物品刷新点", "story item spawn points", () => loot.Apply(packs));
        Step("核地图名", "check map names", () => mapNames.Check(packs));
    }

    /// 把已有存档按新数据补一遍（包任务用到的商人记录、撤离补剧情状态的名单、剧情状态、对话好感、原版章节）。存档在 SaveCallbacks 阶段就加载好了，比 PostLoad 早。
    async Task ReconcileSaved(IReadOnlyList<PackInfo> packs)
    {
        // 要排在补算对话好感前面：好感记在档案的商人记录上，没有记录那一条就加不上（DialogueStanding）
        Step("老档案补包任务用到的商人记录", "add trader records that pack quests need to old profiles", () => traderProfiles.FillSaved());
        Step("撤离后补剧情状态的名单", "lists for filling in story state after raids", () => story.Init(quests.Injected,
            quests.Files.Where(f => f.Chapter != null).Select(f => f.Chapter!.Value),
            finish.VariableFinished,
            // 撤离要抄回去的变量：对话写的 + 提示「弹过了」(HintRouter) + 只触发一次的对话点「用过了」(TriggerOnceRouter)
            // + 任务奖励写的 (NativeRewards) + 触发点接 / 交 / 失败任务写的 (TriggerQuestRouter)
            dialogue.ProfileVariables.Concat(HintRouter.OnceVariables(packs, log))
                .Concat(TriggerOnceRouter.OnceVariables(packs, log).Select(v => new MongoId(v)))
                .Concat(TriggerQuestRouter.QuestVariables(packs, log).Select(v => new MongoId(v)))
                .Concat(rewards.VariableIds),
            quests.EitherOrs));
        // 只记名单；已有存档里卡住的要等 PackLoadDone 再交（QuestFailPatcher 还没补失败条件）
        Step("卡住的章节任务的名单", "lists for stuck chapter quests", () => stuck.Init(quests.Injected, quests.Files.Where(f => f.Chapter != null).Select(f => f.Chapter!.Value)));
        await StepAsync("开服补剧情状态", "fill in story state at startup", story.ReconcileAllSaved);
        // 之前就选过的好感选项（或撤离补丁没赶上的）开服补算
        await StepAsync("开服补算对话好感", "catch up dialogue standing at startup", standing.ReconcileAllSaved);
        // 要排在 ExcludeChapters 之后
        await StepAsync("原版章节：已有存档接上该接的任务", "stock chapters: start due quests in existing profiles", nativeFixes.AdvanceAllSaved);
    }
}

/// VisitAPI 开服的最后一步（排在别的开服步骤后面：PackLoader 等是 PostLoad，QuestFailPatcher 是 PostLoad + 1）：已有存档里卡住的章节任务交掉（StuckTasks），再打一行「剧情注入成功」。
/// 控制台只打这一行（几个内容包、叫什么），开服过程别的只记报错（Warning / Error）。
[Injectable(typePriority: OnLoadOrder.PostLoad + 2)]
public class PackLoadDone(ISptLogger<PackLoader> log) : IOnLoad
{
    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { if (StuckTasks.Current is { } stuck) await stuck.HandInAllSaved(cancellationToken); }
        catch (Exception e) { log.Error($"[VisitAPI] 开服补交卡住的任务出错，跳过、接着往下 / Handing in stuck quests at startup failed; skipped, carrying on: {e}"); }

        try
        {
            var packs = ContentPacks.All(log);
            log.Info(packs.Count == 0 ? "[VisitAPI] 剧情注入成功：packs 里没有内容包 / Story loaded: there are no content packs in packs"
                : $"[VisitAPI] 剧情注入成功：{packs.Count} 个内容包（{string.Join(", ", packs.Select(p => p.Name))}）"
                + $" / Story loaded: {packs.Count} content pack{(packs.Count == 1 ? "" : "s")} ({string.Join(", ", packs.Select(p => p.Name))})");
        }
        catch (Exception e) { log.Error($"[VisitAPI] 开服收尾出错 / Finishing startup failed: {e.Message}"); }
    }
}
