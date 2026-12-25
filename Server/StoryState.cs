using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 把玩家档案里内容包章节的剧情状态补齐到「原生正常流程会留下的样子」（只补不删）：撤离处理完（PostRaidPatch）和服务端启动时各过一遍。
/// 要补是因为新手教程的局跑在单独的教程档案上、撤离时 SPT 不合并：服务端只有局内交任务写进来的任务状态，完成条件、对话变量、日记都没有，剧情页把完成的目标画成失败。
/// 补：状态对应的日记、Success 任务和章节里「完成这个任务」的完成条件、对话完成变量（DialogueFinishPatcher）、已完成任务的条件进度值、二选一的隐藏任务。
[Injectable]
public class StoryState(ISptLogger<StoryState> log, TemplateTable templates, SaveServer saves, EventOutputHolder outputs, JsonUtil json)
{
    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取。
    internal static StoryState? Current;

    readonly HashSet<MongoId> ours = new();
    readonly List<MongoId> chapters = new();
    IReadOnlyDictionary<MongoId, MongoId> finishVars = new Dictionary<MongoId, MongoId>();
    /// 内容包对话写进档案的变量（分支旗子、对话完成变量、触发点 once / 接交失败、任务奖励变量、提示「弹过了」变量），来源见 Init 的 profileVariables
    readonly HashSet<MongoId> storyVars = new();
    /// 二选一任务 → 隐藏任务（QuestInjector.EitherOrs）。⚠️ 显式传进来，别靠注入拿 QuestInjector：注入到的可能是另一个实例，表是空的
    IReadOnlyDictionary<MongoId, QuestInjector.EitherOr> eitherOrs = new Dictionary<MongoId, QuestInjector.EitherOr>();
    bool patched;

    public void Init(IEnumerable<MongoId> injected, IEnumerable<MongoId> chapterIds,
                     IReadOnlyDictionary<MongoId, MongoId> dialogueFinishVars, IEnumerable<MongoId> profileVariables,
                     IReadOnlyDictionary<MongoId, QuestInjector.EitherOr> eitherOrQuests)
    {
        ours.Clear();
        ours.UnionWith(injected);
        chapters.Clear();
        chapters.AddRange(chapterIds);
        finishVars = dialogueFinishVars;
        storyVars.Clear();
        storyVars.UnionWith(profileVariables);
        eitherOrs = eitherOrQuests;
        Current = this;

        if (patched) return;
        HookPatches();
    }

    /// 挂三个补丁，各管各的，一个挂不上不影响另外两个；挂上过就不再挂（Init 再调也只挂一回）
    void HookPatches()
    {
        try
        {
            // ⚠️ 不用 SPT 的 AbstractPatch.Enable()：它一开头比对「调用方程序集」，对不上就静默 return、不报错；直接用 Harmony 挂，挂完马上自己查一遍。
            var harmony = new HarmonyLib.Harmony("com.sora.visitapi.server.story");
            // 三个挂点：① HandlePostRaidPmc 普通战局撤离合并完再补，卡住的章节任务也在这里交掉（StuckTasks）；② EndLocalRaidAsync 撤离总入口（⚠️ 新手教程撤离不调 ①：
            // 记完「Tutorial finished」就 return、档案一点不合并，只有这里补得上）；③ CompleteStoryQuest 撤掉重复发给客户端的自动开始任务、拦重复交的（StoryQuestCompletePatch）
            var hooked = 0;
            foreach (var (what, whatEn, target, patchClass, prefix, postfix) in new (string, string, Func<MethodBase>, Type, string?, string)[]
                     {
                         ("撤离后补剧情页 / 日志、交掉卡住的任务", "fill in the story page / log and hand in stuck quests after extraction", PostRaidPatch.Target, typeof(PostRaidPatch), nameof(PostRaidPatch.Prefix), nameof(PostRaidPatch.Postfix)),
                         ("新手教程撤离后补剧情页 / 日志", "fill in the story page / log after the tutorial extraction", PostRaidPatch.RaidEndTarget, typeof(PostRaidPatch), null, nameof(PostRaidPatch.RaidEndPostfix)),
                         ("主菜单不重复弹章节开始", "no repeated chapter-start popups in the main menu", StoryQuestCompletePatch.Target, typeof(StoryQuestCompletePatch), nameof(StoryQuestCompletePatch.Prefix), nameof(StoryQuestCompletePatch.Postfix))
                     })
                if (Shared.Hook(log, harmony, target, patchClass, prefix, postfix,
                        m => $"[VisitAPI] 补丁 {m.Name} 挂完一查没挂上，{what}不会生效 / The hook on {m.Name} didn't stick, so “{whatEn}” won't work",
                        e => $"[VisitAPI] 补丁挂不上，{what}不会生效 / Couldn't hook, so “{whatEn}” won't work: {e.Message}")) hooked++;
            patched = hooked > 0;
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 剧情补丁挂不上，撤离后剧情页会显示失败、日志会丢 / Couldn't hook the story patches; after raids the story page will show failures and the log will be lost: {e.Message}");
        }
    }

    /// /client/quest/complete 处理完后调（StoryQuestCompletePatch）：
    /// 这次回复里已经告诉客户端「自动开始了」的任务，从待发的物品操作输出里撤掉，免得下一次物品操作再发一遍（否则主菜单会再弹章节开始）。
    internal void DropEchoedAutoStarts(MongoId sessionId, AutoStartQuestsResponse? response)
    {
        try
        {
            var started = response?.Templates?.Where(q => q != null).Select(q => q.Id).ToHashSet();
            if (started == null || started.Count == 0) return;

            var pmcId = saves.GetProfile(sessionId)?.CharacterData?.PmcData?.Id;
            if (pmcId == null) return;
            var output = outputs.GetOutput(sessionId);
            if (output?.ProfileChanges == null || !output.ProfileChanges.TryGetValue(pmcId.Value, out var change) || change == null) return;

            change.Quests?.RemoveAll(q => q != null && started.Contains(q.Id));
            change.QuestsStatus?.RemoveAll(s => s != null && started.Contains(s.QId));
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 撤重复的自动开始任务失败，主菜单可能再弹一次章节开始 / Removing repeated auto-started quests failed; the main menu may show the chapter start again: {e}");
        }
    }

    /// 服务端启动时把所有已有存档过一遍，有改动就存盘；一份档坏了只跳这一份
    public async Task ReconcileAllSaved()
    {
        var fixedProfiles = 0;
        foreach (var (id, profile) in saves.GetProfiles())
        {
            try
            {
                if (Reconcile(profile?.CharacterData?.PmcData) > 0) fixedProfiles++;
            }
            catch (Exception e)
            {
                log.Error($"[VisitAPI] 存档 {id} 开服补剧情状态失败，这一份跳过 / Filling in story state at startup failed for profile {id}; this one is skipped: {e}");
            }
        }
        if (fixedProfiles > 0) await saves.SaveAsync(CancellationToken.None);
    }

    /// 撤离处理完之后调（PostRaidPatch）：补日记 / 条件进度 / 完成记录 / 对话变量；出错只记日志（where / whereEn = 哪个挂点调的，中英各一份）
    internal void AfterRaid(PmcData? pmc, string where, string whereEn)
    {
        try
        {
            Reconcile(pmc);
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 撤离后补剧情状态失败（{where}） / Filling in story state after the raid failed ({whereEn}): {e}");
        }
    }

    /// 撤离总入口结束后调：按会话 id 找档案，先把局内对话写的变量带回来，再补。新手教程撤离只走得到这里。
    internal void AfterRaidEnd(MongoId sessionId, PmcData? postRaid)
    {
        var pmc = saves.GetProfile(sessionId)?.CharacterData?.PmcData;
        try { CarryOverVariables(pmc, postRaid); }
        catch (Exception e) { log.Error($"[VisitAPI] 撤离后带回对话变量失败 / Carrying dialogue variables back after the raid failed: {e}"); }
        AfterRaid(pmc, "撤离总入口", "raid end");
    }

    /// 把客户端发回的局内档案里内容包对话的变量抄进服务端档案。
    /// 新手教程撤离时 SPT 不合并档案（见 HookPatches），局内对话写的分支旗子会丢，后面依赖它的选项就显示不出来。
    /// 只抄内容包对话里出现过的变量，别的不碰；普通战局 SPT 自己会整个合并，这里抄一遍是同样的值。
    void CarryOverVariables(PmcData? pmc, PmcData? postRaid)
    {
        if (pmc == null || postRaid?.Variables == null || storyVars.Count == 0) return;
        pmc.Variables ??= new Dictionary<MongoId, int>();
        foreach (var id in storyVars)
        {
            if (!postRaid.Variables.TryGetValue(id, out var value)) continue;
            if (pmc.Variables.TryGetValue(id, out var have) && have == value) continue;
            pmc.Variables[id] = value;
        }
    }

    /// 补齐一份档案，返回改了几处。
    public int Reconcile(PmcData? pmc)
    {
        if (pmc?.Quests == null || ours.Count == 0) return 0;
        pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
        pmc.Variables ??= new Dictionary<MongoId, int>();

        var changes = 0;
        var successIds = new HashSet<MongoId>();

        foreach (var qs in pmc.Quests) changes += ReconcileQuest(pmc, qs, successIds);

        changes += StartEitherOrHidden(pmc);
        changes += MarkChapterConditions(pmc, successIds);
        return changes;
    }

    /// 一条我们的任务：开始过 → 解锁 Started 日记；Success → 再补 Success 日记、完成记录、进度值、对话完成变量，并记进 successIds（章节那步要用）
    int ReconcileQuest(PmcData pmc, QuestStatus? qs, HashSet<MongoId> successIds)
    {
        if (qs == null || !ours.Contains(qs.QId)) return 0;
        if (!templates.Quests.TryGetValue(qs.QId, out var tpl)) return 0;

        var changes = 0;
        if (Begun(qs.Status)) changes += UnlockNote(pmc, tpl, "Started");
        if (qs.Status != QuestStatusEnum.Success) return changes;

        successIds.Add(qs.QId);
        changes += UnlockNote(pmc, tpl, "Success");
        changes += MarkDone(qs, TopLevelConditionIds(tpl));
        changes += FillProgress(pmc, qs.QId, tpl);

        if (finishVars.TryGetValue(qs.QId, out var variable)
            && (!pmc.Variables!.TryGetValue(variable, out var value) || value < 1))
        {
            pmc.Variables![variable] = 1;
            changes++;
        }
        return changes;
    }

    /// 章节自己的条件是「完成任务 X」—— 任务完成了，章节那条也得记成完成
    int MarkChapterConditions(PmcData pmc, HashSet<MongoId> successIds)
    {
        var changes = 0;
        foreach (var chapterId in chapters)
        {
            var chapterStatus = pmc.Quests!.FirstOrDefault(q => q != null && q.QId == chapterId);
            if (chapterStatus == null || !templates.Quests.TryGetValue(chapterId, out var chapter)) continue;

            var done = new List<string>();
            foreach (var c in chapter.Conditions?.AvailableForFinish ?? [])
            {
                if (c?.ConditionType != "Quest") continue;
                var target = Shared.FirstTarget(c);
                if (target != null && MongoId.IsValidMongoId(target) && successIds.Contains(new MongoId(target)))
                    done.Add(c.Id.ToString());
            }
            changes += MarkDone(chapterStatus, done);
        }
        return changes;
    }

    /// 二选一的隐藏任务（QuestInjector.MakeEitherOr）：主任务已在进行、隐藏任务却不在档案里 → 补成 Started。
    /// 管的是隐藏任务加进来之前就已开始主任务的老存档；隐藏任务没开始，它的 Fail 计数器就不计数，主目标永远不会勾。
    int StartEitherOrHidden(PmcData pmc)
    {
        var n = 0;
        foreach (var (taskId, eo) in eitherOrs)
        {
            var task = pmc.Quests!.FirstOrDefault(q => q != null && q.QId == taskId);
            if (task == null || task.Status is not (QuestStatusEnum.Started or QuestStatusEnum.AvailableForFinish)) continue;
            if (pmc.Quests!.Any(q => q != null && q.QId == eo.Hidden)) continue;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            QuestStatus? status;
            try
            {
                status = json.Deserialize<QuestStatus>(
                    $$"""{"qid":"{{eo.Hidden}}","startTime":{{now}},"status":2,"statusTimers":{"2":{{now}}},"completedConditions":[]}""");
            }
            catch (Exception e) { log.Error($"[VisitAPI] 二选一隐藏任务 {eo.Hidden} 的状态记录造不出来 / Couldn't build the status record of either-or hidden quest {eo.Hidden}: {e.Message}"); continue; }
            if (status == null) { log.Error($"[VisitAPI] 二选一隐藏任务 {eo.Hidden} 的状态记录造出来是空的 / The status record of either-or hidden quest {eo.Hidden} came out empty"); continue; }
            pmc.Quests!.Add(status);
            n++;
        }
        return n;
    }

    static bool Begun(QuestStatusEnum s) =>
        s is QuestStatusEnum.Started or QuestStatusEnum.AvailableForFinish or QuestStatusEnum.Success
            or QuestStatusEnum.Fail or QuestStatusEnum.FailRestartable or QuestStatusEnum.MarkedAsFailed;

    /// 原生 AddQuestNote 加进来是 false（未读）
    static int UnlockNote(PmcData pmc, Quest tpl, string status) =>
        NoteFor(tpl, status) is { } id && pmc.QuestNotes!.TryAdd(id, false) ? 1 : 0;

    /// 任务 notes 是 { 状态 -> 日记id }，值在模型里是 object（可能是字符串也可能是 JsonElement）；状态键不分大小写，取第一个合法的日记 id。
    static MongoId? NoteFor(Quest tpl, string status)
    {
        if (tpl.Notes == null) return null;
        foreach (var (key, raw) in tpl.Notes)
        {
            var noteId = raw?.ToString();
            if (!key.Equals(status, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(noteId) || !MongoId.IsValidMongoId(noteId)) continue;
            // ⚠️ 别写成 `条件 ? null : new MongoId(…)`：MongoId 有「字符串 → id」的隐式转换，那个 null 会被转成「用空串造的 id」
            return new MongoId(noteId);
        }
        return null;
    }

    /// 只补「按状态解锁」的日记（开始过 → Started 那条，Success → Success 那条），返回这次新补进档案的日记 id。
    /// 菜单里接 / 交任务后调，补上的要随回包发给客户端（MenuQuestNotes）。
    internal List<MongoId> UnlockStatusNotes(PmcData? pmc)
    {
        var added = new List<MongoId>();
        if (pmc?.Quests == null || ours.Count == 0) return added;
        pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
        foreach (var qs in pmc.Quests)
        {
            if (qs == null || !ours.Contains(qs.QId) || !templates.Quests.TryGetValue(qs.QId, out var tpl)) continue;
            if (Begun(qs.Status) && NoteFor(tpl, "Started") is { } started && pmc.QuestNotes.TryAdd(started, false)) added.Add(started);
            if (qs.Status == QuestStatusEnum.Success && NoteFor(tpl, "Success") is { } success && pmc.QuestNotes.TryAdd(success, false)) added.Add(success);
        }
        return added;
    }

    /// 已完成任务的条件进度值补满。⚠️ 剧情页红绿的真正依据是它：客户端 MainQuest.IsConditionDone 看进度检查器的当前值，不看 completedConditions，
    /// 完成记录在、当前值是 0 的条件照样画成红色。
    /// CounterCreator 的进度在 TaskConditionCounters[条件id]，GlobalVariableValue 的进度就是档案里那个变量的值；新手教程撤离后这两样都是空的。
    /// ⚠️ 可选目标（isNecessary: false，含二选一的备选）不补（任务完成不代表它做了）；比较方式是 < / ≤ / ≠ 的也不补（补到目标值反而不成立）。
    static int FillProgress(PmcData pmc, MongoId questId, Quest tpl)
    {
        pmc.TaskConditionCounters ??= new Dictionary<MongoId, TaskConditionCounter>();
        var n = 0;
        foreach (var c in tpl.Conditions?.AvailableForFinish ?? [])
        {
            if (c == null || c.IsNecessary == false || !FillsUp(c.CompareMethod)) continue;
            var target = c.Value is { } v ? Convert.ToDouble(v) : 1d;
            if (target <= 0) target = 1;

            switch (c.ConditionType)
            {
                case "CounterCreator":
                    if (pmc.TaskConditionCounters.TryGetValue(c.Id, out var counter) && (counter?.Value ?? 0) >= target) break;
                    pmc.TaskConditionCounters[c.Id] = new TaskConditionCounter
                    {
                        Id = c.Id,
                        Type = "CounterCreator",
                        SourceId = questId,
                        Value = (int)Math.Ceiling(target)      // 模型里是 int?
                    };
                    n++;
                    break;

                case "GlobalVariableValue":
                    var name = Shared.FirstTarget(c);
                    if (string.IsNullOrEmpty(name) || !MongoId.IsValidMongoId(name)) break;
                    var key = new MongoId(name);
                    var want = (int)Math.Ceiling(target);
                    if (pmc.Variables!.TryGetValue(key, out var have) && have >= want) break;
                    pmc.Variables[key] = want;
                    n++;
                    break;
            }
        }
        return n;
    }

    /// 把值补到目标值就算完成的比较方式：没写（CounterCreator 不写）、≥、>、=
    static bool FillsUp(string? method) => string.IsNullOrEmpty(method) || method is ">=" or ">" or "==";

    /// 任务完成时要记进 completedConditions 的目标：必选的（可选目标做没做过不知道，不补）
    static List<string> TopLevelConditionIds(Quest tpl) =>
        (tpl.Conditions?.AvailableForFinish ?? [])
            .Where(c => c != null && c.IsNecessary != false)
            .Select(c => c.Id.ToString())
            .ToList();

    static int MarkDone(QuestStatus qs, IEnumerable<string> conditionIds)
    {
        qs.CompletedConditions ??= new List<string>();
        var n = 0;
        foreach (var id in conditionIds)
        {
            if (qs.CompletedConditions.Contains(id)) continue;
            qs.CompletedConditions.Add(id);
            n++;
        }
        return n;
    }
}

/// 挂在 LocationLifecycleService.HandlePostRaidPmc 后面：撤离合并做完，再把剧情状态补回去。新手教程撤离不会走到这里（见 StoryState.HookPatches）。
/// ⚠️ 参数名必须和原方法一致（Harmony 按名字对），原方法第二个参数叫 fullServerProfile。用 Harmony 直接挂，不走 SPT 的 AbstractPatch。
public static class PostRaidPatch
{
    public static MethodBase Target() =>
        typeof(LocationLifecycleService).GetMethod("HandlePostRaidPmc", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(nameof(LocationLifecycleService), "HandlePostRaidPmc");

    /// 合并之前：记下服务端已经收过「交任务」的内容包任务（合并会用客户端那份任务状态整个盖掉，盖回去的不能再发一遍奖励，见 StuckTasks.PutBack）
    public static void Prefix(SptProfile fullServerProfile, out HashSet<MongoId>? __state)
    {
        __state = null;
        try { __state = StuckTasks.Current?.Finished(fullServerProfile?.CharacterData?.PmcData); }
        catch { }
    }

    /// 合并之后：先把卡住的章节任务交掉，再补剧情状态（补的东西要按任务的新状态来）
    public static void Postfix(MongoId sessionId, SptProfile fullServerProfile, HashSet<MongoId>? __state)
    {
        // 两个 AfterRaid 自己会把异常记下来；这里再兜一层，补不上也不能把整个撤离流程弄崩
        try { StuckTasks.Current?.AfterRaid(sessionId, fullServerProfile, __state); }
        catch { }
        try { StoryState.Current?.AfterRaid(fullServerProfile?.CharacterData?.PmcData, "合并档案后", "after merging the profile"); }
        catch { }
    }

    /// 撤离总入口（新手教程撤离只走得到这里，见 StoryState.HookPatches）。
    public static MethodBase RaidEndTarget() =>
        typeof(LocationLifecycleService).GetMethod("EndLocalRaidAsync", BindingFlags.Instance | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(LocationLifecycleService), "EndLocalRaidAsync");

    /// 撤离总入口的后置：从客户端发回的局内档案（request.Results.Profile）带回对话变量，再补一遍。
    /// ⚠️ 异步方法的后置补丁在它第一次 await 或跑完时就执行：新手教程那段没有 await，这时已做完；普通战局的 HandlePostRaidPmc 也已合并过，和 Postfix 各补一遍（只补不删）。
    /// ⚠️ Scav 战局的 Results.Profile 是 Scav 档（SPT 自己也不把它的变量并进 PMC 档），不从它带变量。
    public static void RaidEndPostfix(MongoId sessionId, EndLocalRaidRequestData request)
    {
        try { StoryState.Current?.AfterRaidEnd(sessionId, IsPmcRaid(request) ? request?.Results?.Profile : null); }
        catch { }
    }

    /// 这一局是不是 PMC 局：照 SPT EndLocalRaidAsync 的判法，serverId 第二段含 pmc；认不出的当 PMC 局（照样带变量）
    static bool IsPmcRaid(EndLocalRaidRequestData? request)
    {
        var parts = request?.ServerId?.Split('.');
        return parts == null || parts.Length < 2 || parts[1].ToLowerInvariant().Contains("pmc");
    }
}
