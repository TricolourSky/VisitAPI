using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace VisitAPI.Server;

/// 任务完成时把商人锁回去：任务上写 visitapi.lockTraders: ["商人id", …]。
/// 原生奖励只有 TraderUnlock（TraderHelper.SetTraderUnlockedState(商人, true, …)），没有「锁」，这里调同一个函数传 false。
/// 挂在 QuestHelper.CompleteQuest 后面：大厅交（物品操作）、对话交（/client/quest/complete，大厅和战局里都是它）、撤离补跑（CompleteQuestsFinishedInRaid）、结局，都经过这里。
/// 撤离合并档案只抄好感，不会把锁冲掉。不补老存档。
[Injectable]
public class QuestTraderLock(ISptLogger<QuestTraderLock> log, TemplateTable templates, TradersTable traders, TraderHelper traderHelper)
{
    static QuestTraderLock? Current;

    /// 任务 → 它完成时要锁的商人
    readonly Dictionary<MongoId, List<MongoId>> locks = new();
    bool patched;

    /// 任务进表之后调：记下哪些任务完成要锁谁，有才挂补丁
    public void Prepare(IReadOnlyList<QuestInjector.InjectedFile> files)
    {
        Current = this;
        locks.Clear();
        foreach (var id in files.SelectMany(f => f.Quests))
        {
            var targets = Targets(id);
            if (targets.Count > 0) locks[id] = targets;
        }
        if (locks.Count == 0) return;
        Patch();
    }

    /// 任务 `visitapi.lockTraders` 里写的商人：只认 24 位 id、商人表里要有，写错的点名报出来
    List<MongoId> Targets(MongoId questId)
    {
        var result = new List<MongoId>();
        if (!templates.Quests.TryGetValue(questId, out var quest) || quest == null || Shared.Visit(quest) is not { } v) return result;
        if (!v.TryGetProperty("lockTraders", out var list)) return result;
        if (list.ValueKind != JsonValueKind.Array)
        {
            log.Warning($"[VisitAPI] 任务 {QuestLabel(questId)} 的 lockTraders 不是一组商人 id，没有生效 / The lockTraders of quest {QuestLabel(questId)} isn't a list of trader ids, so it does nothing");
            return result;
        }
        foreach (var item in list.EnumerateArray())
        {
            var id = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (id is not { Length: 24 } || !MongoId.IsValidMongoId(id))
                log.Warning($"[VisitAPI] 任务 {QuestLabel(questId)} 的 lockTraders 里「{item}」不是商人 id，跳过 / “{item}” in the lockTraders of quest {QuestLabel(questId)} isn't a trader id; skipped");
            else if (!traders.ContainsKey(new MongoId(id)))
                log.Warning($"[VisitAPI] 任务 {QuestLabel(questId)} 要锁的商人 {id} 不在商人表里（那个商人的模组没装？），跳过"
                    + $" / Trader {id}, which quest {QuestLabel(questId)} locks, isn't in the trader table (is that trader's mod installed?); skipped");
            else result.Add(new MongoId(id));
        }
        return result;
    }

    /// 任务真的到了 Success 才锁；已经锁着的不动。出错只记日志，不能让交任务本身失败。SPT 的函数没锁上（会话对不上档案）就直接改档案
    internal void AfterComplete(PmcData? pmc, MongoId questId, MongoId sessionId)
    {
        try
        {
            if (pmc?.TradersInfo == null || !locks.TryGetValue(questId, out var targets)) return;
            if (pmc.Quests?.Any(q => q != null && q.QId == questId && q.Status == QuestStatusEnum.Success) != true) return;
            foreach (var trader in targets)
            {
                if (!pmc.TradersInfo.TryGetValue(trader, out var info) || info is not { Unlocked: true }) continue;
                traderHelper.SetTraderUnlockedState(trader, false, sessionId);
                if (info.Unlocked != false)
                {
                    info.Unlocked = false;
                    log.Warning($"[VisitAPI] 商人 {TraderLabel(trader)} 用 SPT 的函数没锁上（会话 {sessionId} 对不上这份档案），已直接改档案"
                        + $" / SPT's function didn't lock trader {TraderLabel(trader)} (session {sessionId} doesn't match this profile), so the profile was changed directly");
                }
            }
        }
        catch (Exception e) { log.Error($"[VisitAPI] 任务 {questId} 完成后锁商人失败（任务照常完成） / Locking traders after quest {questId} finished failed (the quest finished as usual): {e.Message}"); }
    }

    string QuestLabel(MongoId id) => Shared.QuestName(templates, id) is { } name ? $"{id}（{name}）" : id.ToString();

    string TraderLabel(MongoId id) => Shared.TraderLabel(traders, id);

    void Patch()
    {
        if (patched) return;
        patched = Shared.Hook(log, new HarmonyLib.Harmony("com.sora.visitapi.server.traderlock"), LockPatch.Target, typeof(LockPatch), null, nameof(LockPatch.Postfix),
            _ => "[VisitAPI] 任务完成锁商人挂完一查没挂上，任务完成时商人不会锁回去 / The lock-traders-on-finish hook didn't stick, so traders won't be locked again when quests finish",
            e => "[VisitAPI] 任务完成锁商人挂不上，任务完成时商人不会锁回去 / Couldn't hook lock-traders-on-finish, so traders won't be locked again when quests finish: " + e.Message);
    }

    /// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，不走 SPT 的 AbstractPatch（见 StoryState.HookPatches）。
    public static class LockPatch
    {
        public static MethodBase Target() =>
            typeof(QuestHelper).GetMethod(nameof(QuestHelper.CompleteQuest), BindingFlags.Instance | BindingFlags.Public,
                [typeof(PmcData), typeof(CompleteQuestRequestData), typeof(MongoId)])
            ?? throw new MissingMethodException(nameof(QuestHelper), nameof(QuestHelper.CompleteQuest));

        public static void Postfix(PmcData pmcData, CompleteQuestRequestData request, MongoId sessionId)
        {
            // AfterComplete 自己会记异常；这里再兜一层，不能让交任务本身失败
            try { if (request != null) Current?.AfterComplete(pmcData, request.QuestId, sessionId); }
            catch { }
        }
    }
}
