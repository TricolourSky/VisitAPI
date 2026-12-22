using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;

namespace VisitAPI.Server;

/// 原版剧情章节的「接续」补丁，只动档案、不动数据文件和 SPT 代码。三个 Harmony 前缀：ChapterRailPatch（GetClientQuests 前，SPT 所有「算下一条」都经过它）
/// 按 Joins（点名的互斥分支汇合点）和「往前找」规则把该开的无前置章节任务开成 Started；
/// KeepAvailablePatch 让「隐藏 + 对话里接取 + 不在章节里」的任务回 AvailableForStart（不然被直接开成 Started，对话行出不来）；OwnChapterEndPatch 管内容包章节的收尾。
/// 不碰：对话里接取的章节任务、有任务 / 忠诚 / 好感前置的、内容包自己的章节（ExcludeChapters）、有 SPT 原生门的（quest.json 的 hiddenVariableGates / withheldQuests）。
/// ⚠️ 和原生门方向相反的条目不能写进 Joins，否则原生和这里会同时开出两条一样的任务。
[Injectable]
public class NativeStoryFixes(ISptLogger<NativeStoryFixes> log, TemplateTable templates, SaveServer saves, StoryProgressHelper storyProgress, QuestConfig questConfig)
{
    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取。
    internal static NativeStoryFixes? Current;
    [ThreadStatic] static bool running;

    /// 汇合点的一条触发：Done 那条任务 Success，再满足可选的变量值 / 其他任务状态要求。
    sealed record Clause(string Done, (string Var, int Value)? Var, (string Quest, QuestStatusEnum[] In)[] Status);
    static Clause After(string done) => new(done, null, []);
    static Clause AfterVar(string done, string var, int value) => new(done, (var, value), []);
    static Clause AfterStatus(string done, params (string Quest, QuestStatusEnum[] In)[] status) => new(done, null, status);

    /// 汇合点任务 → 任一子句满足就开始。互斥分支用 SPT 的「上一条」规则表达不了，只能点名，而且只写从对话文本里确认过语义的。
    /// 有 SPT 原生门（configs\quest.json 的 hiddenVariableGates / withheldQuests）的任务 Advance 不碰，写在这里也到不了，别往这里加。
    static readonly Dictionary<string, (Clause[] Any, string Why, string WhyEn)> Joins = new()
    {
        // ---- Boreas ----
        // 三条互斥开头任一和 Mechanic 聊完（他让你去修信号塔）→ 修信号塔
        ["69a9bc08babf5c053607fef7"] = ([After("69a05d3ae6778aebac085ca5"), After("69aae3aa97c076d9b503bceb"), After("69fbd3a50c305ca9a20553a6")],
                                        "Boreas：任一开头和 Mechanic 聊完 → 修信号塔", "Boreas: any opening, after talking to Mechanic → repair the signal tower")
    };

    readonly HashSet<MongoId> excluded = new();
    HashSet<MongoId>? acceptedInDialogue;
    HashSet<MongoId>? chapterTasks;
    HashSet<MongoId>? keepAvailable;
    List<MongoId>? chapterIds;
    bool patched;

    /// 服务端启动时调一次：挂补丁。对话里接取的隐藏任务清单等任务表齐了再列（RefreshAfterPacks）。
    public void Apply()
    {
        Current = this;
        if (patched) return;

        CheckJoins();

        var hooked = 0;
        var harmony = new HarmonyLib.Harmony("com.sora.visitapi.server.chapters");
        foreach (var (what, whatEn, target, patchClass, prefix) in new (string, string, Func<MethodBase>, Type, string)[]
                 {
                     ("互斥分支汇合 / 任务表缺任务时跳过", "merging exclusive branches / skipping quests missing from the table", ChapterRailPatch.Target, typeof(ChapterRailPatch), nameof(ChapterRailPatch.Prefix)),
                     ("对话里接取的隐藏任务不自动开始", "hidden quests taken in dialogue don't start on their own", KeepAvailablePatch.Target, typeof(KeepAvailablePatch), nameof(KeepAvailablePatch.Prefix)),
                     ("自制章节走到最后一步才收尾", "custom chapters end only at their last step", OwnChapterEndPatch.Target, typeof(OwnChapterEndPatch), nameof(OwnChapterEndPatch.Prefix))
                 })
            // 日志里的类名照实印（三处分别在 QuestHelper / StoryProgressHelper / MainStoryChapterHelper）
            if (Shared.Hook(log, harmony, target, patchClass, prefix, null,
                    m => $"[VisitAPI] 原版章节接续补丁 {m.DeclaringType?.Name}.{m.Name} 挂完一查没挂上，{what}不会生效"
                        + $" / The stock chapter continuation hook on {m.DeclaringType?.Name}.{m.Name} didn't stick, so “{whatEn}” won't work",
                    e => $"[VisitAPI] 原版章节接续补丁挂不上，{what}不会生效 / Couldn't hook the stock chapter continuation, so “{whatEn}” won't work: {e.Message}")) hooked++;
        patched = hooked > 0;
    }

    /// 点名的汇合点在不在任务表里（SPT 的数据变了先在这里看出来；触发任务缺了没关系：那条分支抓包没抓到，玩家走不到它）
    void CheckJoins()
    {
        foreach (var (quest, join) in Joins)
            if (!templates.Quests.ContainsKey(new MongoId(quest)))
                log.Warning($"[VisitAPI] 原版章节接续：汇合点 {quest} 不在任务表里（{join.Why}）—— SPT 的数据变了？"
                    + $" / Stock chapter continuation: join point {quest} isn't in the quest table ({join.WhyEn}) — has SPT's data changed?");
    }

    /// 内容包的任务和对话进表之后调（没有内容包时也调一次），当场把「对话里接取的隐藏任务」清单重建好。
    /// ⚠️ Apply 跑在注入之前，那时建的清单只有原版数据，内容包里「对话里接取」的隐藏任务会漏掉，被 SPT 直接开成 Started，玩家就没得选了，所以这里要重建。
    public void RefreshAfterPacks()
    {
        acceptedInDialogue = null;
        chapterTasks = null;
        chapterIds = null;
        keepAvailable = null;
        BuildKeepAvailableNow();
    }

    /// 我们自己内容包的章节不归这里管。
    public void ExcludeChapters(IEnumerable<MongoId> ours)
    {
        foreach (var id in ours) excluded.Add(id);
    }

    internal bool IsOwnChapter(MongoId chapterId) => excluded.Contains(chapterId);

    /// 清单最后一个任务已经失败、或者被它自己的失败条件关掉了（玩家选了另一条分线，这条线不会再来）：这一章照样收尾
    internal bool FinalStepClosed(MainStoryChapterHelper helper, PmcData profile, List<MongoId> tasks)
    {
        var last = tasks.FindLastIndex(helper.IsAvailableTask);
        if (last < 0 || !templates.Quests.TryGetValue(tasks[last], out var quest)) return false;
        var status = profile.Quests?.FirstOrDefault(q => q.QId == tasks[last])?.Status;
        return status == QuestStatusEnum.Fail || helper.FailConditionsMet(profile, quest);
    }

    /// 服务端启动时把已有存档过一遍，有改动就存盘。
    public async System.Threading.Tasks.Task AdvanceAllSaved()
    {
        var touched = 0;
        foreach (var (id, profile) in saves.GetProfiles())
        {
            try
            {
                var pmc = profile?.CharacterData?.PmcData;
                if (pmc?.Quests == null) continue;
                if (Advance(pmc) > 0) touched++;
            }
            catch (Exception e)
            {
                log.Error($"[VisitAPI] 存档 {id} 的原版章节接续检查失败 / The stock chapter continuation check failed for profile {id}: {e}");
            }
        }
        if (touched > 0) await saves.SaveAsync(System.Threading.CancellationToken.None);
    }

    /// GetClientQuests 之前调：把这份档案里该接上的原版章节任务开起来。
    internal void Before(MongoId sessionId)
    {
        if (running) return;     // 防重入：发奖励的调用万一绕回 GetClientQuests
        running = true;
        try
        {
            var pmc = Shared.FindProfile(saves, sessionId)?.CharacterData?.PmcData;     // ⚠️ 没档案时 GetProfile 直接抛
            if (pmc?.Quests == null) return;
            Advance(pmc);
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 原版章节接续检查失败（这次不动档案） / The stock chapter continuation check failed (the profile isn't touched this time): {e}");
        }
        finally { running = false; }
    }

    /// ResolveStorylineStatus 之前调：这条任务是不是「隐藏 ＋ 对话里接取 ＋ 不在章节里」—— 是就该给 AvailableForStart，不许自动开始。
    internal bool KeepAvailable(Quest? quest) => quest != null && (keepAvailable ??= BuildKeepAvailable()).Contains(quest.Id);

    /// 过一遍所有在跑的原版章节，返回开始了几条。
    public int Advance(PmcData pmc)
    {
        var records = new Dictionary<MongoId, QuestStatus>();
        foreach (var q in pmc.Quests!)
            if (q != null) records[q.QId] = q;

        var started = 0;
        foreach (var chapterId in Chapters())
        {
            if (!records.TryGetValue(chapterId, out var chapterRecord) || chapterRecord.Status != QuestStatusEnum.Started) continue;
            if (!templates.Quests.TryGetValue(chapterId, out var chapter) || chapter == null) continue;

            var list = TaskList(chapter);
            for (var i = 0; i < list.Count; i++)
            {
                var qid = list[i];
                if (!templates.Quests.TryGetValue(qid, out var tpl) || tpl == null) continue;          // 任务表里没有
                if (records.TryGetValue(qid, out var rec) && (int)rec.Status > 1) continue;            // SPT 认它已经在档案里
                if (questConfig.HiddenVariableGates.ContainsKey(qid) || questConfig.WithheldQuests.Contains(qid)) continue;  // 有 SPT 原生门 / 原生扣下 → 交给 SPT
                if (!RailCandidate(tpl)) continue;                                                     // 有任务 / 忠诚 / 好感前置 → SPT 自己的路
                if (!GateMet(tpl, pmc)) continue;                                                      // 变量门 / 等级门 / 可完成物品门没过
                if (AcceptedInDialogue(qid)) continue;                                                 // 对话里接的，SPT 给 AvailableForStart

                // 点名的汇合点：任一子句满足才开；其余按「往前找」的通用规则
                if (Joins.TryGetValue(qid.ToString(), out var join))
                {
                    if (!join.Any.Any(c => ClauseMet(c, records, pmc))) continue;
                }
                else if (!WalkBack(list, i, records, pmc)) continue;

                Start(pmc, records, qid);
                started++;
            }
        }
        return started;
    }

    bool ClauseMet(Clause c, Dictionary<MongoId, QuestStatus> records, PmcData pmc)
    {
        if (Status(records, new MongoId(c.Done)) != QuestStatusEnum.Success) return false;
        if (c.Var is { } v)
        {
            var have = pmc.Variables != null && pmc.Variables.TryGetValue(new MongoId(v.Var), out var val) ? val : 0;
            if (have != v.Value) return false;
        }
        foreach (var (quest, allowed) in c.Status)
            if (!allowed.Contains(Status(records, new MongoId(quest)))) return false;
        return true;
    }

    /// 无前置任务的通用规则：从清单里它的位置往前走，跳过这条分支上到不了的，碰到第一条有记录的：
    /// Success / 失败 → 开始；在进行 → 等。紧挨着的上一条就是 Success 时不插手（SPT 自己会开）。
    bool WalkBack(List<MongoId> list, int idx, Dictionary<MongoId, QuestStatus> records, PmcData pmc)
    {
        for (var j = idx - 1; j >= 0; j--)
        {
            var prev = list[j];
            if (records.TryGetValue(prev, out var rec))
            {
                if ((int)rec.Status <= 1) return false;                                   // SPT 眼里它是可接的 → 等它
                if (!Terminal(rec.Status)) return false;                                  // 在进行 / 时间锁 → 等
                if (j == idx - 1 && rec.Status == QuestStatusEnum.Success) return false;  // SPT 自己的规则就能开
                return true;                                                              // 前一条能到达的任务已完成 / 失败 → 开
            }
            if (Dead(prev, records, pmc, new HashSet<MongoId>(), 0)) continue;            // 到不了 → 跳过
            return false;                                                                 // 还可能开始 → 等它
        }
        return false;   // 前面全到不了 / 本来就是第一条 → 交给 SPT（启动器规则）
    }

    /// 「这条分支上到不了」：不在任务表里；或它的任务前置已到终态却不是要的那个（递归看前置的前置）；
    /// 或它的变量门现在没开（互斥路线由对话变量决定）；或它一开始就会触发自己的失败条件（互斥的兄弟任务已经开了）。
    /// 有记录的只有失败才算到不了。
    bool Dead(MongoId qid, Dictionary<MongoId, QuestStatus> records, PmcData pmc, HashSet<MongoId> seen, int depth)
    {
        if (records.TryGetValue(qid, out var rec)) return IsFailed(rec.Status);
        if (!templates.Quests.TryGetValue(qid, out var tpl) || tpl == null) return true;
        if (depth > 12 || !seen.Add(qid)) return false;

        foreach (var c in tpl.Conditions?.AvailableForStart ?? [])
        {
            if (c == null) continue;
            switch (c.ConditionType)
            {
                case "Quest":
                {
                    var target = SingleTarget(c);
                    if (target == null) continue;
                    if (records.TryGetValue(target.Value, out var tr))
                    {
                        if (c.Status?.Contains(tr.Status) == true) continue;     // 前置满足
                        if (Terminal(tr.Status)) return true;                    // 前置到了终态，不是要的那个 → 死
                        continue;                                                // 前置还在进行 → 还有可能
                    }
                    if (Dead(target.Value, records, pmc, seen, depth + 1)) return true;
                    continue;
                }
                case "GlobalVariableValue":
                    if (!VarMet(c, pmc)) return true;
                    continue;
            }
        }

        // 一开始就会失败：失败条件里「某任务处于某状态」已经成立（互斥的另一条线已经开了）
        foreach (var c in tpl.Conditions?.Fail ?? [])
        {
            if (c?.ConditionType != "Quest") continue;
            var target = SingleTarget(c);
            if (target != null && records.TryGetValue(target.Value, out var tr) && c.Status?.Contains(tr.Status) == true) return true;
        }
        return false;
    }

    /// 把任务开成 Started 并发 Started 档奖励（和 SPT 的 StartStorylineQuest 一样）。
    void Start(PmcData pmc, Dictionary<MongoId, QuestStatus> records, MongoId qid)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (records.TryGetValue(qid, out var rec))
        {
            rec.Status = QuestStatusEnum.Started;
            rec.StartTime = now;
            rec.StatusTimers ??= new Dictionary<QuestStatusEnum, double>();
            rec.StatusTimers[QuestStatusEnum.Started] = now;
        }
        else
        {
            rec = new QuestStatus
            {
                QId = qid,
                StartTime = now,
                Status = QuestStatusEnum.Started,
                StatusTimers = new Dictionary<QuestStatusEnum, double> { [QuestStatusEnum.Started] = now },
                CompletedConditions = new List<string>()
            };
            pmc.Quests!.Add(rec);
            records[qid] = rec;
        }

        try { storyProgress.ApplyAutoStartRewards(pmc, qid); }
        catch (Exception e) { log.Warning($"[VisitAPI] 原版章节接续：任务 {qid} 的 Started 档奖励没发出去 / Stock chapter continuation: the Started rewards of quest {qid} weren't given: {e.Message}"); }
    }

    // ---------- 对话里接取的隐藏任务 ----------

    /// 隐藏 ＋ 对话里接取 ＋ 不在任何章节清单里。
    HashSet<MongoId> BuildKeepAvailable()
    {
        var set = new HashSet<MongoId>();
        foreach (var (id, tpl) in templates.Quests)
        {
            if (tpl?.NotDisplayedQuest != true) continue;
            if (!AcceptedInDialogue(id)) continue;
            if (ChapterTasks().Contains(id)) continue;
            set.Add(id);
        }
        return set;
    }

    /// 当场建好这类任务的清单（建不了记一行，用到时再建）
    void BuildKeepAvailableNow()
    {
        try { keepAvailable ??= BuildKeepAvailable(); }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 列对话里接取的隐藏任务失败 / Listing hidden quests taken in dialogue failed: {e.Message}");
        }
    }

    // ---------- 判定用的小工具 ----------

    /// SPT 会走「前置那条路」的任务：AvailableForStart 里有任务 / 忠诚 / 好感条件。其余才按清单顺序。
    static bool RailCandidate(Quest tpl) =>
        !(tpl.Conditions?.AvailableForStart ?? []).Any(c => c?.ConditionType is "Quest" or "TraderLoyalty" or "TraderStanding");

    /// SPT 在算章节顺序之前先过的几道门（GlobalVariableRequirementsMet / CompletableItemRequirementsMet / 等级）。
    static bool GateMet(Quest tpl, PmcData pmc)
    {
        foreach (var c in tpl.Conditions?.AvailableForStart ?? [])
        {
            if (c == null) continue;
            switch (c.ConditionType)
            {
                case "GlobalVariableValue":
                    if (!VarMet(c, pmc)) return false;
                    break;
                case "CompletableItem":
                {
                    var target = SingleTarget(c);
                    if (target != null && !(pmc.CompletableItems?.TryGetValue(target.Value, out var have) == true && have)) return false;
                    break;
                }
                case "Level":
                    if (!Compare(pmc.Info?.Level ?? 0, c.CompareMethod, c.Value ?? 0)) return false;
                    break;
            }
        }
        return true;
    }

    static bool VarMet(QuestCondition c, PmcData pmc)
    {
        var target = SingleTarget(c);
        if (target == null) return true;
        var have = pmc.Variables != null && pmc.Variables.TryGetValue(target.Value, out var v) ? v : 0;
        return Compare(have, c.CompareMethod, c.Value ?? 0);
    }

    /// SPT 自己只认 == 和 >，其余一律当 >=；这里把 < <= != 也按字面算（原版数据里几乎只有 == 和 >=）。
    static bool Compare(double have, string? method, double want) => method switch
    {
        "==" => Math.Abs(have - want) < 0.0001,
        "!=" => Math.Abs(have - want) >= 0.0001,
        ">" => have > want,
        "<" => have < want,
        "<=" => have <= want,
        _ => have >= want
    };

    /// 认不出的 target 回 null。⚠️ 别写成 `? new MongoId(s) : null`：MongoId 有「字符串 → id」的隐式转换，那个 null 会被转成空 id，
    /// 调用方的 `== null` 永远不成立（同 StoryState.NoteFor）
    static MongoId? SingleTarget(QuestCondition c)
    {
        var s = Shared.FirstTarget(c);
        if (s == null || !MongoId.IsValidMongoId(s)) return null;
        return new MongoId(s);
    }

    static QuestStatusEnum Status(Dictionary<MongoId, QuestStatus> records, MongoId id) =>
        records.TryGetValue(id, out var r) ? r.Status : QuestStatusEnum.Locked;

    static bool IsFailed(QuestStatusEnum s) => s is QuestStatusEnum.Fail or QuestStatusEnum.MarkedAsFailed or QuestStatusEnum.Expired;
    static bool Terminal(QuestStatusEnum s) => s == QuestStatusEnum.Success || IsFailed(s);

    /// 章节完成条件清单里的任务，按顺序。和 SPT 的 PredecessorCompleted 一样只认单字符串 target。
    static List<MongoId> TaskList(Quest chapter)
    {
        var list = new List<MongoId>();
        foreach (var c in chapter.Conditions?.AvailableForFinish ?? [])
        {
            if (c?.ConditionType != "Quest") continue;
            var item = c.Target?.IsItem == true ? c.Target.Item : (string?)null;
            if (item != null && MongoId.IsValidMongoId(item)) list.Add(new MongoId(item));
        }
        return list;
    }

    /// 原版章节 = 被 mainQuestNotes 点名的章节，去掉我们自己的。
    IEnumerable<MongoId> Chapters()
    {
        // MainQuestNotes.ChapterId 在模型里是 string
        chapterIds ??= (templates.MainQuestNotes ?? [])
            .Select(n => n?.ChapterId?.ToString())
            .Where(id => id != null && MongoId.IsValidMongoId(id))
            .Select(id => new MongoId(id!))
            .Distinct()
            .ToList();
        return chapterIds.Where(id => !excluded.Contains(id));
    }

    /// 所有章节（包括我们的）清单里的任务。
    HashSet<MongoId> ChapterTasks()
    {
        if (chapterTasks != null) return chapterTasks;
        var set = new HashSet<MongoId>();
        foreach (var n in templates.MainQuestNotes ?? [])
        {
            var cid = n?.ChapterId?.ToString();
            if (cid == null || !MongoId.IsValidMongoId(cid) || !templates.Quests.TryGetValue(new MongoId(cid), out var chapter) || chapter == null) continue;
            set.UnionWith(TaskList(chapter));
        }
        return chapterTasks = set;
    }

    /// 和 SPT 的 AcceptedInDialogue 一样：任何对话行里有 AcceptQuest 指向它。
    bool AcceptedInDialogue(MongoId questId)
    {
        acceptedInDialogue ??= (templates.Dialogue?.Elements ?? [])
            .SelectMany(e => e?.Lines ?? [])
            .SelectMany(l => l?.Actions ?? [])
            .Where(a => a?.Type == "AcceptQuest" && a.QuestId.HasValue)
            .Select(a => a!.QuestId!.Value)
            .ToHashSet();
        return acceptedInDialogue.Contains(questId);
    }
}

/// 挂在 QuestHelper.GetClientQuests(MongoId sessionId) 前面。⚠️ 参数名必须和原方法一致（Harmony 按名字对）。
public static class ChapterRailPatch
{
    public static MethodBase Target() =>
        typeof(QuestHelper).GetMethod(nameof(QuestHelper.GetClientQuests), BindingFlags.Instance | BindingFlags.Public, [typeof(MongoId)])
        ?? throw new MissingMethodException(nameof(QuestHelper), nameof(QuestHelper.GetClientQuests));

    public static void Prefix(MongoId sessionId)
    {
        // Before 自己会记异常；这里再兜一层，不能让任务列表本身失败
        try { NativeStoryFixes.Current?.Before(sessionId); }
        catch { }
    }
}

/// 挂在 MainStoryChapterHelper.HasOpenTask 前面：内容包自己的章节走到清单最后一步才算结束（最后一步被分线关掉了也算结束）。
/// ⚠️ SPT 会自动结束「没有开放任务、也没有后续要来」的章节，而「后续要来」只认前置已完成或在进行中；
/// 两条互斥任务都停在「可接」等玩家选时，后面的任务看起来全都不会来，章节会被当场判成完成。
/// 原版章节不碰，SPT 这条规则是给它们的（清单里有玩家永远拿不到的任务）。
public static class OwnChapterEndPatch
{
    public static MethodBase Target() =>
        typeof(MainStoryChapterHelper).GetMethod(nameof(MainStoryChapterHelper.HasOpenTask), BindingFlags.Instance | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(MainStoryChapterHelper), nameof(MainStoryChapterHelper.HasOpenTask));

    public static bool Prefix(MainStoryChapterHelper __instance, PmcData profile, MongoId chapterId, ref bool __result)
    {
        try
        {
            var fixes = NativeStoryFixes.Current;
            if (fixes?.IsOwnChapter(chapterId) != true) return true;
            var tasks = __instance.ChapterTasks(chapterId);
            __result = !__instance.FinalStepDone(profile, tasks) && !fixes.FinalStepClosed(__instance, profile, tasks);
            return false;
        }
        catch { return true; }
    }
}

/// 挂在 StoryProgressHelper.ResolveStorylineStatus 前面：「隐藏 ＋ 对话里接取 ＋ 不在章节里」的任务回 AvailableForStart，跳过原方法里的自动开始。其余任务原样走 SPT。
public static class KeepAvailablePatch
{
    public static MethodBase Target() =>
        typeof(StoryProgressHelper).GetMethod("ResolveStorylineStatus", BindingFlags.Instance | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(StoryProgressHelper), "ResolveStorylineStatus");

    public static bool Prefix(Quest quest, ref QuestStatusEnum? __result)
    {
        try
        {
            if (NativeStoryFixes.Current?.KeepAvailable(quest) != true) return true;
            __result = QuestStatusEnum.AvailableForStart;
            return false;
        }
        catch { return true; }
    }
}
