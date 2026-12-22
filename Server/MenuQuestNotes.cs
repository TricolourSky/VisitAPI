using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Quests;

namespace VisitAPI.Server;

/// 菜单里接 / 交内容包任务时，「开始 / 完成」日记当场出现在剧情页。
/// 原版靠回包的 profileChanges.newQuestNotes 告诉客户端当场加日记，但 SPT 从不填这个字段，所以这类日记只能等撤离 / 开服时补（StoryState.Reconcile）。
/// 做法：挂在 QuestController.AcceptQuest / CompleteQuest 后面，按任务新状态补日记（StoryState.UnlockStatusNotes），补上的放进这次回包的 NewQuestNotes。
/// ⚠️ 局里交任务（/client/quest/complete → CompleteStoryQuest，内部也调 CompleteQuest）要跳过：那时放进回包的东西攒到撤离后下一次菜单操作才发，
/// 客户端撤离后已重新载入档案、早有这些日记，会收到重复的。用 StoryDepth 认这条路；认不出就干脆不挂交任务那处。
[Injectable]
public class MenuQuestNotes(ISptLogger<MenuQuestNotes> log)
{
    static MenuQuestNotes? Current;
    /// 正在 CompleteStoryQuest 里面（局里交任务）。它是同步方法，进出在同一线程，ThreadStatic 认得准
    [ThreadStatic] static int StoryDepth;
    bool patched;

    /// 开服时调一次
    public void Prepare()
    {
        Current = this;
        if (patched) return;
        var harmony = new HarmonyLib.Harmony("com.sora.visitapi.server.menunotes");
        var hooked = Hook(harmony, "接任务", "accepting a quest", AcceptTarget, postfix: nameof(AcceptPostfix));
        // 交任务那处要先认得出「局里交任务」那条路，认不出就不挂（不然局里交的日记会重复发给客户端）
        if (Hook(harmony, "局里交任务的标记", "the in-raid hand-in marker", StoryQuestCompletePatch.Target, prefix: nameof(StoryEnter), finalizer: nameof(StoryLeave)) == 1)
            hooked += Hook(harmony, "交任务", "handing in a quest", CompleteTarget, postfix: nameof(CompletePostfix));
        else log.Error("[VisitAPI] 认不出局里交任务那条路，菜单里交任务的日记不当场发（照旧等下一局结束补）"
            + " / Can't recognize the in-raid hand-in path, so notes for quests handed in from the menu aren't sent right away (they're added after the next raid, as before)");
        patched = hooked > 0;
    }

    /// 挂一处，挂完自己查一遍（不用 SPT 的 AbstractPatch，见 StoryState.HookPatches）。要挂的全挂上才回 1；what / whatEn = 日志里的挂点名，中英各一份
    int Hook(HarmonyLib.Harmony harmony, string what, string whatEn, Func<MethodBase> target, string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        try
        {
            var method = target();
            harmony.Patch(method, prefix: Patch(prefix), postfix: Patch(postfix), finalizer: Patch(finalizer));
            var info = HarmonyLib.Harmony.GetPatchInfo(method);
            var mine = (info?.Prefixes.Count(p => p.owner == harmony.Id) ?? 0)
                + (info?.Postfixes.Count(p => p.owner == harmony.Id) ?? 0)
                + (info?.Finalizers.Count(p => p.owner == harmony.Id) ?? 0);
            var wanted = new[] { prefix, postfix, finalizer }.Count(n => n != null);
            if (mine >= wanted) return 1;
            log.Error($"[VisitAPI] 日记当场显示：{what}那处挂完一查没挂上 / Notes shown right away: the hook for {whatEn} didn't stick");
        }
        catch (Exception e) { log.Error($"[VisitAPI] 日记当场显示：{what}那处挂不上 / Notes shown right away: couldn't hook {whatEn}: {e.Message}"); }
        return 0;
    }

    static HarmonyLib.HarmonyMethod? Patch(string? name) =>
        name == null ? null : new HarmonyLib.HarmonyMethod(typeof(MenuQuestNotes), name);

    static MethodBase AcceptTarget() =>
        typeof(QuestController).GetMethod(nameof(QuestController.AcceptQuest), BindingFlags.Instance | BindingFlags.Public,
            [typeof(PmcData), typeof(AcceptQuestRequestData), typeof(MongoId)])
        ?? throw new MissingMethodException(nameof(QuestController), nameof(QuestController.AcceptQuest));

    static MethodBase CompleteTarget() =>
        typeof(QuestController).GetMethod(nameof(QuestController.CompleteQuest), BindingFlags.Instance | BindingFlags.Public,
            [typeof(PmcData), typeof(CompleteQuestRequestData), typeof(MongoId)])
        ?? throw new MissingMethodException(nameof(QuestController), nameof(QuestController.CompleteQuest));

    // ⚠️ 参数名必须和原方法一致（Harmony 按名字对）
    public static void AcceptPostfix(PmcData pmcData, ItemEventRouterResponse __result) => Current?.Push(pmcData, __result, "接任务", "accepting a quest");

    public static void CompletePostfix(PmcData pmcData, ItemEventRouterResponse __result)
    {
        if (StoryDepth == 0) Current?.Push(pmcData, __result, "交任务", "handing in a quest");
    }

    public static void StoryEnter() => StoryDepth++;

    public static Exception? StoryLeave(Exception? __exception)
    {
        StoryDepth--;
        return __exception;
    }

    /// 补日记 + 放进这次回包。出错只记日志，不能让接 / 交任务本身失败
    void Push(PmcData? pmc, ItemEventRouterResponse? output, string what, string whatEn)
    {
        try
        {
            var added = StoryState.Current?.UnlockStatusNotes(pmc);
            if (added == null || added.Count == 0) return;
            // 回包里没有这份档案的改动表：下次载入档案才显示
            var change = ChangeFor(output, pmc?.Id);
            if (change == null) return;
            change.NewQuestNotes ??= new List<MongoId>();
            foreach (var id in added)
                if (!change.NewQuestNotes.Contains(id)) change.NewQuestNotes.Add(id);
        }
        catch (Exception e) { log.Error($"[VisitAPI] 菜单里{what}后补日记失败（任务照常），日记要等下一局结束才出现"
            + $" / Adding notes after {whatEn} in the menu failed (the quest itself went through); the notes show up after the next raid: {e.Message}"); }
    }

    /// 回包里这份档案的改动表（键是会话 id = PMC id；万一对不上、又只有一份，就用那一份）
    static ProfileChange? ChangeFor(ItemEventRouterResponse? output, MongoId? pmcId)
    {
        var changes = output?.ProfileChanges;
        if (changes == null || changes.Count == 0) return null;
        if (pmcId != null && changes.TryGetValue(pmcId.Value, out var change) && change != null) return change;
        return changes.Count == 1 ? changes.Values.First() : null;
    }
}
