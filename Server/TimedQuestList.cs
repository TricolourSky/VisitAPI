using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;

namespace VisitAPI.Server;

/// 拉任务表时管内容包的定时任务（可接前置带 availableAfter）：发之前把丢了的倒计时补回（Relock），发的时候把还在倒计时的也带上（AddCounting）；游戏自己倒计时、到点翻成可接，插件 TimedTasks 再替玩家接或等邀请。
/// ⚠️ SPT 只发已到点的 AvailableAfter；撤离合并用客户端的任务表盖掉服务端的，局里交前置时写下的倒计时会丢，丢了 SPT 当新解锁（只记日志不管 availableAfter，隐藏任务还直接开始）。原版任务照 SPT。
[Injectable]
public class TimedQuestList(ISptLogger<TimedQuestList> log, TemplateTable templates, SaveServer saves)
{
    static TimedQuestList? Current;
    bool patched;

    /// 任务进表之后调一次：挂补丁
    public void Apply()
    {
        Current = this;
        if (patched) return;
        patched = Shared.Hook(log, new HarmonyLib.Harmony("com.sora.visitapi.server.timedlist"), ListPatch.Target, typeof(ListPatch), nameof(ListPatch.Prefix), nameof(ListPatch.Postfix),
            _ => "[VisitAPI] 倒计时中的定时任务补发挂完一查没挂上，倒计时中途重新登录的话到点后任务不会出现（重开游戏能补上）"
                + " / The hook for resending counting-down timed quests didn't stick; if you log in again during a countdown, the quest won't appear when time is up (restarting the game brings it back)",
            e => "[VisitAPI] 倒计时中的定时任务补发挂不上，倒计时中途重新登录的话到点后任务不会出现（重开游戏能补上）"
                + " / Couldn't hook resending counting-down timed quests; if you log in again during a countdown, the quest won't appear when time is up (restarting the game brings it back): " + e.Message);
    }

    /// 发任务表之前：内容包定时任务前置都满足、档案里却没记录或还没开始（≤ 1）的，照 SPT AddTimeLockedQuestsToProfile 记回 AvailableAfter + 到点时间。出错只记日志
    internal void Relock(MongoId sessionId)
    {
        try
        {
            var pmc = Shared.FindProfile(saves, sessionId)?.CharacterData?.PmcData;
            if (pmc?.Quests == null) return;
            foreach (var id in QuestInjector.PackQuestIds)
            {
                var rec = pmc.Quests.FirstOrDefault(q => q != null && q.QId == id);
                if (rec != null && (int)rec.Status > 1) continue;
                if (!templates.Quests.TryGetValue(id, out var quest) || quest == null || DueAt(quest, pmc) is not { } due) continue;
                var timers = new Dictionary<QuestStatusEnum, double> { [QuestStatusEnum.AvailableAfter] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                if (rec == null)
                    pmc.Quests.Add(new QuestStatus { QId = id, StartTime = 0L, Status = QuestStatusEnum.AvailableAfter, StatusTimers = timers, AvailableAfter = due, CompletedConditions = new List<string>() });
                else { rec.Status = QuestStatusEnum.AvailableAfter; rec.StartTime = 0L; rec.StatusTimers = timers; rec.AvailableAfter = due; }
            }
        }
        catch (Exception e) { log.Error($"[VisitAPI] 补回定时任务的倒计时失败（这次任务表照 SPT 的算） / Restoring the countdown of timed quests failed (this time the quest list follows SPT's own): {e.Message}"); }
    }

    /// 可接前置全是「某任务处于某状态」、都满足、至少一条带 availableAfter：回到点时间（前置进入当前状态的时间 + availableAfter，取最晚）；别的回 null
    static long? DueAt(Quest quest, PmcData pmc)
    {
        var start = quest.Conditions?.AvailableForStart;
        if (start == null || start.Count == 0) return null;
        long? due = null;
        foreach (var c in start)
        {
            if (c == null || c.ConditionType != "Quest" || c.Target == null) return null;
            var targets = c.Target.IsList ? c.Target.List ?? new List<string>() : c.Target.Item is { } one ? new List<string> { one } : new List<string>();
            var pre = pmc.Quests!.FirstOrDefault(q => q != null && targets.Contains(q.QId.ToString()));
            if (pre == null || c.Status == null || !c.Status.Contains(pre.Status)) return null;
            if (!(c.AvailableAfter > 0)) continue;
            if (pre.StatusTimers == null || !pre.StatusTimers.TryGetValue(pre.Status, out var since)) return null;
            var at = (long)since + (long)c.AvailableAfter!.Value;
            if (due == null || at > due) due = at;
        }
        return due;
    }

    /// SPT 扣下的那几条（内容包任务、档案里 AvailableAfter、还没到点、表里还没有）补进任务表，状态照档案给 AvailableAfter。出错只记日志，不能让任务表本身失败
    internal void AddCounting(MongoId sessionId, List<Quest>? list)
    {
        try
        {
            var pmc = Shared.FindProfile(saves, sessionId)?.CharacterData?.PmcData;
            if (list == null || pmc?.Quests == null) return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var record in pmc.Quests)
            {
                if (record == null || record.Status != QuestStatusEnum.AvailableAfter || !(record.AvailableAfter > now)) continue;
                if (!QuestInjector.PackQuestIds.Contains(record.QId) || list.Any(q => q != null && q.Id == record.QId)) continue;
                if (!templates.Quests.TryGetValue(record.QId, out var quest) || quest == null) continue;
                quest.SptStatus = QuestStatusEnum.AvailableAfter;
                list.Add(quest);
            }
        }
        catch (Exception e) { log.Error($"[VisitAPI] 补发倒计时中的定时任务失败（这次任务表照 SPT 的发） / Resending counting-down timed quests failed (this time the quest list goes out as SPT has it): {e.Message}"); }
    }

    /// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，不走 SPT 的 AbstractPatch（见 StoryState.HookPatches）。
    public static class ListPatch
    {
        public static MethodBase Target() => ChapterRailPatch.Target();

        public static void Prefix(MongoId sessionId)
        {
            // Relock 自己会记异常；这里再兜一层，不能让任务表本身失败
            try { Current?.Relock(sessionId); }
            catch { }
        }

        public static void Postfix(MongoId sessionId, List<Quest> __result)
        {
            // AddCounting 自己会记异常；这里再兜一层
            try { Current?.AddCounting(sessionId, __result); }
            catch { }
        }
    }
}
