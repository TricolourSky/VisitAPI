using System;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// 战局 NPC 对话时的兵：摘大脑站住、看着玩家、枪放低；被压制或见到近处敌人就结束、装回大脑让原生接着打。由 RaidNpcs 驱动。
/// ⚠️ 只叫「停」停不住（巡逻层每帧接着走），必须把大脑从运行名单摘下来。
static class NpcTalk
{
    /// 对话框多久没出现就当没开成（开对话是排队打开界面，正常一两帧就到）
    const float OpenTimeout = 5f;
    /// 「亲眼见过」的窗口（秒）和距离（米）
    const float SeenWindow = 5f, SeenRange = 50f;
    /// 保险：对话框状态读不到时（当开着），最多站这么久就放开，不让兵一直摘着大脑
    const float MaxTalk = 600f;

    static BotOwner bot;
    static AICoreAgentBase agent;
    static AICoreController ctrl;
    static bool wasGoing, seenOpen;
    static float startedAt;

    public static bool Active => bot != null;

    /// 正在和这个兵说话（AI 队友 / 同伴说话时由 EscortFollow 让它站住）
    internal static bool IsWith(BotOwner b)
    {
        try { return bot != null && b != null && bot.Pointer == b.Pointer; }
        catch { return false; }
    }

    /// 按 F、原生开对话屏那一下（RaidNpcs.OpenPatch）
    public static void Begin(BotOwner b)
    {
        if (Active) End("another conversation started");
        if (b == null || b.IsDead) return;
        bot = b;
        startedAt = Time.unscaledTime;
        seenOpen = false;
        wasGoing = Going(b);
        Detach(b);
        try { b.StopMove(); b.Sprint(false); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC could not stop for the conversation: " + e.GetBaseException().Message); }
        Lower(b, true);
        Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(b)} stops to talk (own AI {(agent != null ? "paused" : "not paused")}, was patrolling: {wasGoing}).");
    }

    /// RaidNpcs 每帧调
    public static void Tick(Player me)
    {
        if (!Active) return;
        try
        {
            if (bot.IsDead || bot.BotState == EBotState.Disposed) { End("the NPC died or the raid is ending"); return; }
            if (Time.unscaledTime - startedAt > MaxTalk) { End("talked for too long"); return; }
            // 对话屏读不到当开着 —— 宁可多站一会儿，交火 / 走开照样会结束
            if (RaidCompanion.DialogOpen(true)) seenOpen = true;
            else if (seenOpen || Time.unscaledTime - startedAt > OpenTimeout) { End(seenOpen ? "dialogue closed" : "dialogue never opened"); return; }
            if (SawEnemy(bot, out var why)) { End(why); return; }
            if (me != null) bot.Steering.LookToPoint(Head(me));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: raid NPC conversation tick failed: " + e.GetBaseException().Message);
            End("error");
        }
    }

    /// 端枪、大脑装回去、原来在巡逻就接着走。出局（RaidNpcs.Clear）、剧情让他离开地图（StoryLeave）也调
    public static void End(string why)
    {
        var b = bot;
        bot = null;
        if (b == null) return;
        var alive = false;
        // 停局时原生已经 Dispose 的兵别再端枪 / 让它接着巡逻
        try { alive = !b.IsDead && b.BotState != EBotState.Disposed; } catch { }
        if (alive) { Lower(b, false); Attach(); }
        else { agent = null; ctrl = null; }   // 死了 / 拆掉的大脑由原生销毁，不装回去（装回去会整局每帧被 Update）
        if (alive && wasGoing) Resume(b);
        Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(b)} back to its own AI ({why}).");
    }

    /// 被压制、或 5 秒内亲眼见过 50 米内的敌人。读不出来当在打。准星出「按 F」前也看这个（交火时不出）
    internal static bool SawEnemy(BotOwner b, out string why)
    {
        why = null;
        try
        {
            if (b.Memory?.IsUnderFire == true) { why = "under fire"; return true; }
            var e = b.Memory?.GoalEnemy;
            if (e == null || !(e.IsVisible || Time.time - e.PersonalLastSeenTime < SeenWindow)) return false;
            if (Vector3.Distance(b.Position, e.CurrPosition) >= SeenRange) return false;
            why = "enemy in sight";
            return true;
        }
        catch { why = "could not read its memory"; return true; }
    }

    internal static Vector3 Head(Player p)
    {
        try { return p.PlayerBones.Head.position; }
        catch { return p.Position + Vector3.up * 1.5f; }
    }

    // ───────────────────────── 细节 ─────────────────────────

    static bool Going(BotOwner b)
    {
        try { return b.PatrollingData?.Status == PatrolStatus.go; }
        catch { return false; }
    }

    /// 摘大脑（做法同 EscortFollow.Detach）。已经不在运行名单里的（AI 队友正被 EscortFollow 带着走）不碰，结束时也不装
    static void Detach(BotOwner b)
    {
        agent = null;
        ctrl = null;
        try
        {
            var a = b.Brain?.Agent;
            var c = a?._aiCoreController;
            if (a == null || c == null || !c._listAgents.Contains(a)) return;
            // ⚠️ AI 队友 / 同伴的大脑归 EscortFollow 管。这里抢先摘了会让两边记着同一个大脑：对话一关这边装回去、那边还以为摘着，原生和插件整局抢着推它
            if (EscortRaid.IsEscortProfile(b.Profile?.Id)) return;
            c._listAgents.Remove(a);
            agent = a;
            ctrl = c;
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not pause its own AI: " + e.GetBaseException().Message); }
    }

    /// ⚠️ 装回去：先从待删单里去掉，再加回运行名单（不能用 AddNodeController / RemoveNodeController，待删单从不清空）
    static void Attach()
    {
        if (agent == null) return;
        try
        {
            ctrl._listToDel.Remove(agent);
            ctrl._listAgents.Add(agent);   // 运行名单是 HashSet，已经在里面也不会加第二份
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not give it its own AI back: " + e.GetBaseException().Message); }
        agent = null;
        ctrl = null;
    }

    /// 原生巡逻持枪姿势（枪口朝下）：对话时放低，结束端回来
    static void Lower(BotOwner b, bool down)
    {
        try { b.GetPlayer?.MovementContext?.SetPatrol(down); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not change how it holds its weapon: " + e.GetBaseException().Message); }
    }

    /// 接着往巡逻点走（停步把路清了，巡逻层不会自己再给）。⚠️ GoToPoint 的 mustHaveWay 必须 false，true 会把兵传走
    static void Resume(BotOwner b)
    {
        try
        {
            var point = b.PatrollingData?.PointControl?.PatrolPoint;
            if (point != null) b.GoToPoint(point.Position, true, -1f, false, false);
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not send it back on patrol: " + e.GetBaseException().Message); }
    }
}
