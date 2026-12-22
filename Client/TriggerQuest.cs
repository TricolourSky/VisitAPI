using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using EFT.Quests;
using HarmonyLib;
using SPTushonka.Common.Http;
using UnityEngine;

namespace VisitAPI.Client;

/// 触发点的任务动作（`.dlg` 触发线 `-> accept / finish / fail 任务`），数据是编译器写在区域上的 `quest: { action, id, var?, handIn? }`；原生优先、不强改任务状态（各动作见 Accept / Finish / Fail / CheckLater）。
/// 战局里：`auto` 走进盒子就做；`enter N` / 没写坐标的开打 N 秒后做、不看人在哪；两样都没写的要对着按 F（RaidTriggers 放原生入口，PressPatch 截住 F、不开对话）。门每次都看，每个区域一局只做一次。
/// 藏身处由 RaidTriggers 判（菜单点了 / auto 走到 / enter N 到点），到这里只调 Act。
static class TriggerQuest
{
    /// 做完多久回头看一眼任务变成什么样（记日志；fail 还没失败就走后备）
    const float CheckAfter = 3f;

    /// 战局里放好的任务动作区（盒子只当量尺，见 RaidTriggers.MakeQuestActionPoint）
    static readonly List<(Zone Zone, GameObject Go)> Raid = new();
    /// 这一局（这次进藏身处）做过的区域 id
    static readonly HashSet<string> Done = new();
    /// 做完要回头看的
    static readonly List<(Zone Zone, Quest Quest, QuestController Qc, Il2CppSystem.Threading.Tasks.Task Task, float At)> Checks = new();

    /// 截 F 的补丁挂上了（没挂上的话按 F 的点退回「走进去就做」，见 RaidTriggers.IsPressPoint）
    internal static bool PressPatched { get; private set; }

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(PressPatch)); PressPatched = true; }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch TriggerQuest.PressPatch failed, raid quest actions without auto run when the player walks in: {e.GetBaseException().Message}"); }
    }

    /// 战局里放下一个走进去 / 到点就做的任务动作区（RaidTriggers.Create；门晚开、局中途补放的也走这里）。按 F 的不在这里
    public static void Register(Zone z, GameObject go) => Raid.Add((z, go));

    /// 这一局（这次进藏身处）做过了（藏身处菜单里就不再出）
    public static bool IsDone(Zone z) => z != null && Done.Contains(z.Id);

    /// 进图 / 出图 / 进出藏身处（RaidTriggers.Clear）
    public static void Clear()
    {
        Raid.Clear();
        Done.Clear();
        Checks.Clear();
    }

    /// RaidWatcher.TickRaid 每 0.25 秒调（战局 / 藏身处都跑）：战局里判走进 / 到点；两边都回头看做完的。先判到没到、到了再判门（门要扫档案）
    public static void Tick(GameWorld world)
    {
        CheckLater();
        var player = world?.MainPlayer;
        if (Raid.Count == 0 || player == null) return;
        foreach (var (z, go) in Raid)
        {
            if (Done.Contains(z.Id) || go == null) continue;
            var why = Due(z, go, player);
            if (why == null || (z.HasQuestGate && !RaidTriggers.GatesOpen(z, world))) continue;
            Act(z, why);
        }
    }

    /// 该做了吗：回原因（写日志用），还不该做回 null。`enter N` 只看开打后的秒数；走进去的要等触发区开始算数（RaidTriggers.ZonesLive）
    static string Due(Zone z, GameObject go, Player player)
    {
        if (z.EnterTimed)
            return RaidTriggers.SecondsInControl >= z.EnterSeconds ? $"{z.EnterSeconds:0.#}s {RaidTriggers.ClockText}" : null;
        if (!RaidTriggers.ZonesLive) return null;
        return RaidTriggers.Contains(go, player.Transform.position) ? "player walked in" : null;
    }

    /// 玩家对着按 F 的任务动作点按了 F（PressPatch）。门关着（直接瞄着点上方的小方块也按得到）/ 这局做过了就什么都不做
    static void Pressed(Zone z)
    {
        if (Done.Contains(z.Id)) return;
        GameWorld world = null;
        try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
        if (z.HasQuestGate && !RaidTriggers.GatesOpen(z, world))
        {
            Plugin.L.LogInfo($"VisitAPI: trigger quest {z.Id}: F pressed but its quest gate is closed, nothing done.");
            return;
        }
        Act(z, "player pressed F");
    }

    /// 按 F 要开的是我们的对话点、而它这一刻不该开（门关着 / once 用过了，PressPatch 用）；判不出来就照常开
    static bool Withheld(RaidDialogEntryPoint ep)
    {
        try { return RaidTriggers.DialogWithheld(ep); }
        catch { return false; }
    }

    /// 按 F 的是藏身处角色身上的点（HideoutCast 接走、开了她的对话，PressPatch 用）；判不出来当不是
    static bool HideoutPressed(RaidDialogEntryPoint ep)
    {
        try { return HideoutCast.Press(ep); }
        catch { return false; }
    }

    /// 做这条任务动作。任务控制器还没好就先不记「做过了」（下次再来）；做了就记下，这一局不再做。
    /// 藏身处的自动点会先在 TriggerAuto.Fired 记弹过再调这里，所以控制器没好时那条「will try again」对它不成立；任务动作做没做只看 IsDone。
    public static void Act(Zone z, string why)
    {
        GameWorld world = null;
        try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
        var qc = Resolve(world);
        if (qc == null) { WarnOnce(z, $"no live quest controller yet ({why}), will try again"); return; }
        Done.Add(z.Id);
        try
        {
            var quest = qc.Quests?.GetConditional(z.QuestId);
            if (quest == null) { Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id} ({why}): quest {z.QuestId} is not in the quest book, nothing done."); return; }
            Plugin.L.LogInfo($"VisitAPI: trigger quest {z.Id} ({why}): {z.QuestAction} {z.QuestId} (now {quest.QuestStatus}).");
            switch (z.QuestAction)
            {
                case "accept": Accept(qc, quest, z); break;
                case "finish": Finish(qc, quest, z, world); break;
                case "fail": Fail(quest, z, world, qc); break;
                default: Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: unknown action '{z.QuestAction}', nothing done."); break;
            }
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: {z.QuestAction} {z.QuestId} failed: {e.GetBaseException().Message}"); }
    }

    /// accept：任务「可接」才原生接（同 TimedTasks），别的状态只记日志
    static void Accept(QuestController qc, Quest quest, Zone z)
    {
        if (quest.QuestStatus != EQuestStatus.AvailableForStart) { Skip(z, quest, "it is not available for start"); return; }
        Later(z, quest, qc, qc.AcceptQuest(quest, false));
    }

    /// finish：交任务型只在「可交」时原生交（不硬交）；写变量型写完成变量（服务端 DialogueFinishPatcher 已把完成条件换成「变量 ≥ 1」），任务自己完成
    static void Finish(QuestController qc, Quest quest, Zone z, GameWorld world)
    {
        if (Over(quest.QuestStatus)) { Skip(z, quest, "it is already over"); return; }
        if (z.QuestHandIn || string.IsNullOrEmpty(z.QuestVar))
        {
            if (quest.QuestStatus != EQuestStatus.AvailableForFinish) { Skip(z, quest, "its objectives are not done yet, not handing it in"); return; }
            Later(z, quest, qc, qc.FinishQuest(quest, false));
            return;
        }
        SetVar(z, world);
        Later(z, quest, qc, null);
    }

    /// fail：写失败变量（服务端 QuestFailPatcher 已把「这个变量 ≥ 1」加进任务的失败条件），客户端原生判中、自己报失败；已经结束的任务不动
    static void Fail(Quest quest, Zone z, GameWorld world, QuestController qc)
    {
        if (Over(quest.QuestStatus)) { Skip(z, quest, "it is already over"); return; }
        if (string.IsNullOrEmpty(z.QuestVar)) { Skip(z, quest, "the zone carries no fail variable"); return; }
        SetVar(z, world);
        Later(z, quest, qc, null);
    }

    /// 写任务变量 = 1：本局 / 藏身处玩家档案 + 菜单档案各写一笔（原生任务条件读的就是档案变量，写了当场重判），
    /// 再让服务端存档（⚠️ 藏身处不撤离，不发的话重新登录变量就丢了）
    static void SetVar(Zone z, GameWorld world)
    {
        MongoID id = z.QuestVar;   // ⚠️ MongoID 要用字符串隐式转换
        foreach (var store in new[] { world?.MainPlayer?.Profile?.ProfileVariables, Shared.MenuVariables() })
        {
            try { store?.SetVariableValue(id, 1); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: could not write {z.QuestVar} locally: {e.GetBaseException().Message}"); }
        }
        var body = "{\"variable\":\"" + z.QuestVar + "\"}";
        Task.Run(() =>
        {
            try
            {
                // 服务端按白名单拒了（变量不在内容包 zones 里 / 没有档案）也要留日志，不然变量丢了查不出来
                var refused = TriggerOnce.Refusal(RequestHandler.PostJson("/visitapi/questvar", body));
                if (refused != null) Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: the server refused {z.QuestVar}: {refused}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: the server did not get {z.QuestVar}: {e.GetBaseException().Message}"); }
        });
    }

    /// 做完 CheckAfter 秒回头看：记任务现在什么状态（请求失败的带上原因）；fail 写了变量、任务还在进行中 =
    /// 原生没判失败条件里的变量，退回原生 FailConditionalAsync。还没开始的任务不走后备：变量留着，开始时原生自己判
    static void CheckLater()
    {
        for (var i = Checks.Count - 1; i >= 0; i--)
        {
            var c = Checks[i];
            if (Time.unscaledTime < c.At) continue;
            Checks.RemoveAt(i);
            try
            {
                var status = c.Quest.QuestStatus;
                var fault = c.Task != null && c.Task.IsFaulted ? c.Task.Exception?.GetBaseException()?.Message ?? "faulted" : null;
                Plugin.L.LogInfo($"VisitAPI: trigger quest {c.Zone.Id}: {c.Zone.QuestAction} {c.Zone.QuestId} -> now {status}"
                    + (fault != null ? $" (the request failed: {fault})" : "") + ".");
                if (c.Zone.QuestAction == "fail" && status is EQuestStatus.Started or EQuestStatus.AvailableForFinish) FailFallback(c.Zone, c.Quest, c.Qc);
            }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: trigger quest {c.Zone.Id}: checking the result failed: {e.GetBaseException().Message}"); }
        }
    }

    static void FailFallback(Zone z, Quest quest, QuestController qc)
    {
        Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: the fail variable did not fail {z.QuestId} within {CheckAfter:0} s, failing it with the native FailConditionalAsync.");
        qc.FailConditionalAsync(quest);
    }

    /// 战局 = 本机玩家那份（只在真正开打以后，撤离收尾时不做）；藏身处 = 大厅那份
    static QuestController Resolve(GameWorld world)
    {
        try
        {
            var hideout = (world?.LocationId ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0;
            if (hideout && TimedTasks.Lobby != null) return TimedTasks.Lobby;
            if (!Singleton<AbstractGame>.Instantiated || Singleton<AbstractGame>.Instance.Status != GameStatus.Started) return null;
            return world?.MainPlayer?.QuestController;
        }
        catch { return null; }
    }

    /// 已经结束的任务（成功 / 失败 / 过期）：哪个动作都不动它
    static bool Over(EQuestStatus s) =>
        s is EQuestStatus.Success or EQuestStatus.Fail or EQuestStatus.FailRestartable or EQuestStatus.MarkedAsFailed or EQuestStatus.Expired;

    static void Later(Zone z, Quest quest, QuestController qc, Il2CppSystem.Threading.Tasks.Task task) =>
        Checks.Add((z, quest, qc, task, Time.unscaledTime + CheckAfter));

    static void Skip(Zone z, Quest quest, string why) =>
        Plugin.L.LogInfo($"VisitAPI: trigger quest {z.Id}: {z.QuestAction} {z.QuestId} skipped, {why} (now {quest.QuestStatus}).");

    static void WarnOnce(Zone z, string message) => Shared.WarnOnce("TriggerQuest." + z.Id, $"trigger quest {z.Id}: {message}.");

    /// 按 F 原生执行的是入口的 _InteractionStates_b__9_0()（里面就是开对话）。
    /// 是我们按 F 的任务动作点（按指针认，RaidTriggers.PressZone）就不开对话、换成做任务动作；
    /// 是我们门关着 / once 用过了的对话点（RaidTriggers.DialogWithheld）也不开；是藏身处角色身上的点就交给 HideoutCast 开她的对话；别的入口原样放行
    [HarmonyPatch(typeof(RaidDialogEntryPoint), nameof(RaidDialogEntryPoint._InteractionStates_b__9_0))]
    static class PressPatch
    {
        static bool Prefix(RaidDialogEntryPoint __instance)
        {
            if (HideoutPressed(__instance)) return false;
            Zone z;
            try { z = RaidTriggers.PressZone(__instance); }
            catch { return true; }
            if (z == null) return !Withheld(__instance);
            try { Pressed(z); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: trigger quest {z.Id}: handling F failed: {e.GetBaseException().Message}"); }
            return false;
        }
    }
}
