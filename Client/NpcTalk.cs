using System;
using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// 战局 NPC 对话时的兵：摘大脑站住、看着玩家、枪放低；被压制或见到近处敌人就结束、装回大脑让原生接着打。由 RaidNpcs 驱动。
/// ⚠️ 只叫「停」停不住（巡逻层每帧接着走），必须把大脑从运行名单摘下来。
/// 联机：兵都在房主这边，队友按 F 由他报来（Begin 的 who），他的对话屏关了才算说完；同一个兵可以有几个人同时在说，都说完了才放开。
static class NpcTalk
{
    /// 对话框多久没出现就当没开成（开对话是排队打开界面，正常一两帧就到）
    const float OpenTimeout = 5f;
    /// 「亲眼见过」的窗口（秒）和距离（米）
    const float SeenWindow = 5f, SeenRange = 50f;
    /// 保险：对话框状态读不到时（当开着），最多站这么久就放开，不让兵一直摘着大脑
    const float MaxTalk = 600f;

    /// 说话的一个人（Who = null 是本机玩家）：什么时候开始的、见过他的对话框开着没有
    sealed class Speaker
    {
        public Player Who;
        public float Since;
        public bool SeenOpen;
    }

    /// 一个正在说话的兵
    sealed class Talk
    {
        public BotOwner Bot;
        public AICoreAgentBase Agent;
        public AICoreController Ctrl;
        public bool WasGoing;
        public readonly List<Speaker> With = new();
    }

    static readonly List<Talk> talks = new();

    /// 本机玩家正在和战局 NPC 说话
    public static bool Active => talks.Count > 0 && talks.Exists(t => t.With.Exists(s => s.Who == null));

    static Talk Find(BotOwner b)
    {
        foreach (var t in talks) if (t.Bot.Pointer == b.Pointer) return t;
        return null;
    }

    /// 有人正在和这个兵说话（AI 队友 / 同伴说话时由 EscortFollow 让它站住）
    internal static bool IsWith(BotOwner b)
    {
        try { return talks.Count > 0 && b != null && Find(b) != null; }
        catch { return false; }
    }

    /// 按 F、原生开对话屏那一下（RaidNpcs.OpenPatch）；who = 队友按的（null = 本机玩家）
    public static void Begin(BotOwner b, Player who = null)
    {
        if (who == null) foreach (var old in talks.FindAll(t => t.With.Exists(s => s.Who == null))) End(old, "another conversation started");
        if (b == null || b.IsDead) return;
        var speaker = new Speaker { Who = who, Since = Time.unscaledTime };
        if (Find(b) is { } busy) { busy.With.Add(speaker); return; }
        var t = new Talk { Bot = b, WasGoing = Going(b) };
        t.With.Add(speaker);
        talks.Add(t);
        Detach(t);
        try { b.StopMove(); b.Sprint(false); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC could not stop for the conversation: " + e.GetBaseException().Message); }
        Lower(b, true);
        Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(b)} stops to talk (own AI {(t.Agent != null ? "paused" : "not paused")}, was patrolling: {t.WasGoing}).");
    }

    /// RaidNpcs 每帧调
    public static void Tick(Player me)
    {
        for (var i = talks.Count - 1; i >= 0; i--)
        {
            var t = talks[i];
            try
            {
                var why = Over(t);
                if (why != null) { End(t, why); continue; }
                var who = t.With[0].Who ?? me;
                if (who != null) t.Bot.Steering.LookToPoint(Head(who));
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("VisitAPI: raid NPC conversation tick failed: " + e.GetBaseException().Message);
                End(t, "error");
            }
        }
    }

    /// 这一段该结束了吗（回原因，还没有回 null）：兵没了、大家都说完了、见到敌人
    static string Over(Talk t)
    {
        if (t.Bot.IsDead || t.Bot.BotState == EBotState.Disposed) return "the NPC died or the raid is ending";
        string why = null;
        t.With.RemoveAll(s => { var done = Done(s); why = done ?? why; return done != null; });
        if (t.With.Count == 0) return why;
        return SawEnemy(t.Bot, out var enemy) ? enemy : null;
    }

    /// 这个人说完了吗（回原因，还在说回 null）
    static string Done(Speaker s)
    {
        if (Time.unscaledTime - s.Since > MaxTalk) return "talked for too long";
        // 对话屏读不到当开着 —— 宁可多站一会儿，交火 / 走开照样会结束
        if (s.Who == null ? RaidCompanion.DialogOpen(true) : Room.InDialog(s.Who)) { s.SeenOpen = true; return null; }
        if (s.Who != null && !Room.Here(s.Who)) return "that player is gone";
        return s.SeenOpen ? "dialogue closed" : Time.unscaledTime - s.Since > OpenTimeout ? "dialogue never opened" : null;
    }

    /// 全部结束（出局，RaidNpcs.Clear）
    public static void End(string why)
    {
        foreach (var t in talks.ToArray()) End(t, why);
    }

    /// 这个兵要离开地图了（StoryLeave）；没在说话的不管
    public static void End(BotOwner b, string why)
    {
        if (b != null && Find(b) is { } t) End(t, why);
    }

    /// 端枪、大脑装回去、原来在巡逻就接着走
    static void End(Talk t, string why)
    {
        if (!talks.Remove(t)) return;
        var b = t.Bot;
        var alive = false;
        // 停局时原生已经 Dispose 的兵别再端枪 / 让它接着巡逻
        try { alive = !b.IsDead && b.BotState != EBotState.Disposed; } catch { }
        if (alive) { Lower(b, false); Attach(t); }   // 死了 / 拆掉的大脑由原生销毁，不装回去（装回去会整局每帧被 Update）
        if (alive && t.WasGoing) Resume(b);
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
    static void Detach(Talk t)
    {
        try
        {
            var a = t.Bot.Brain?.Agent;
            var c = a?._aiCoreController;
            if (a == null || c == null || !c._listAgents.Contains(a)) return;
            // ⚠️ AI 队友 / 同伴的大脑归 EscortFollow 管。这里抢先摘了会让两边记着同一个大脑：对话一关这边装回去、那边还以为摘着，原生和插件整局抢着推它
            if (EscortRaid.IsEscortProfile(t.Bot.Profile?.Id)) return;
            c._listAgents.Remove(a);
            t.Agent = a;
            t.Ctrl = c;
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not pause its own AI: " + e.GetBaseException().Message); }
    }

    /// ⚠️ 装回去：先从待删单里去掉，再加回运行名单（不能用 AddNodeController / RemoveNodeController，待删单从不清空）
    static void Attach(Talk t)
    {
        if (t.Agent == null) return;
        try
        {
            t.Ctrl._listToDel.Remove(t.Agent);
            t.Ctrl._listAgents.Add(t.Agent);   // 运行名单是 HashSet，已经在里面也不会加第二份
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC: could not give it its own AI back: " + e.GetBaseException().Message); }
        t.Agent = null;
        t.Ctrl = null;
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
