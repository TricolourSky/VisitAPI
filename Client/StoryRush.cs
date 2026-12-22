using System;
using System.Collections.Generic;
using EFT;
using UnityEngine;
using UnityEngine.AI;
using static VisitAPI.Client.Shared;   // Alive：兵 / 玩家活着没

namespace VisitAPI.Client;

/// 事件刷兵里 `attack: true` 的兵（StorySpawns 激活时登记，RaidWatcher 推）：没在打时每秒发一次 GoToPoint 冲向玩家，远了冲刺、近了端枪走，走路时喂原生开门；
/// 正被压制、或 5 秒内亲眼看见过 35 米内的敌人，就交给兵自己的 AI 打，不打了再接着压。屋里没有导航网格的区域由 ZoneNavPatch 先补好。
/// ⚠️ 冲的时候要把兵的大脑从 AICoreController 的运行名单里摘掉（Detach），在打 / 玩家死了 / 出图再装回去；
/// 不摘的话原生的「追击」层每帧都把我们的走路目标清掉。视觉、记忆、走路、开门在 BotOwner.UpdateManual 里，摘了大脑照样跑。
/// ⚠️ 不要在警戒区边上就交还原生：原生接手后不往屋里走，会带着一组绕出去又回到门口。
static class StoryRush
{
    internal sealed class Rusher
    {
        public BotOwner Bot;
        public bool Paused, Engaged, Sprinting, SprintAsked;
        public float NextPath, SprintAskedAt = -10f;
        /// 冲的时候从 AICoreController 摘下来的大脑；null = 没摘
        public AICoreAgentBase Agent;
        public AICoreController Controller;
    }

    /// 一次事件刷出来的一组兵
    internal sealed class Batch
    {
        public Player Target;
        /// 警戒区：只用来记「有兵进区域了」那一条日志，可以是 null
        public GameObject Area;
        public bool NoPathLogged, EnteredLogged, EngagedLogged;
        public float Since, NextProgress;
        /// 拴绳（米，0 = 不拴）：离玩家这么远时不算「在打」，接着往玩家那里压，免得被半路的敌人引走
        public float Leash;
        public readonly List<Rusher> Bots = new();
    }

    const float PathEvery = 1f;
    /// 路不通时多久再试一次（见 Path）
    const float PathRetry = 5f;
    /// 5 秒内亲眼看见过、35 米内的敌人算「在打」
    const float FightSeen = 5f;
    const float FightRange = 35f;
    /// 冲刺开关的滞回：离玩家 15 米以上开始冲，9 米以内收
    const float SprintOn = 15f, SprintOff = 9f;
    const float ProgressEvery = 10f;
    /// 一只兵都没登记上（激活回调没来）的一组，这么多秒后丢掉
    const float EmptyGrace = 30f;

    static readonly List<Batch> batches = new();
    static bool driveWarned, doorWarned, brainWarned;

    /// 开始激活之前调（StorySpawns）。area 是警戒区（只用来记日志），可以是 null；leash = 拴绳米数（0 = 不拴）
    public static Batch NewBatch(Player target, GameObject area, float leash = 0f)
    {
        var b = new Batch { Target = target, Area = area, Since = Time.unscaledTime, Leash = leash };
        b.NextProgress = b.Since + ProgressEvery;
        batches.Add(b);
        return b;
    }

    /// 兵激活时调（StorySpawns 的激活回调）
    public static void Add(Batch b, BotOwner bot)
    {
        if (b == null || bot == null) return;
        // 这一组已经被丢掉了（30 秒没登记上兵）才激活的那只也带上，免得它照原生站着不冲
        if (!batches.Contains(b)) batches.Add(b);
        if (b.Bots.Count == 0)
            Plugin.L.LogInfo($"VisitAPI: story attacker activated at {Where(bot)}, {Meters(bot, b.Target)} from the player, rushing them.");
        b.Bots.Add(new Rusher { Bot = bot });
    }

    /// 出图时调：摘下来的大脑先装回去（兵这时多半已经在销毁，装不回去也不要紧）
    public static void Clear()
    {
        foreach (var b in batches) Release(b);
        batches.Clear();
        driveWarned = doorWarned = brainWarned = false;
    }

    /// 战局里每 0.25 秒推一次所有组
    public static void Tick()
    {
        for (var i = batches.Count - 1; i >= 0; i--)
            if (!Step(batches[i])) batches.RemoveAt(i);
    }

    /// 推一组；返回 false = 这组没用了（兵全死了 / 玩家死了 / 一直没登记上兵）
    static bool Step(Batch b)
    {
        b.Bots.RemoveAll(r => !Alive(r.Bot));   // 死了的兵大脑由原生销毁，不用装回去
        if (b.Bots.Count == 0) return Time.unscaledTime - b.Since < EmptyGrace;
        if (!Alive(b.Target)) { Release(b); return false; }
        Vector3 goal;
        try { goal = b.Target.Position; }
        catch { return true; }
        foreach (var r in b.Bots) Drive(b, r, goal);
        LogEntered(b);
        Progress(b, goal);
        return true;
    }

    // ───────────────────────── 冲 ─────────────────────────

    /// 冲一只：在打就让给原生（收冲刺、大脑装回去）；没在打：摘大脑、暂停巡逻、喂开门、每秒发路、按距离冲刺、调朝向
    static void Drive(Batch b, Rusher r, Vector3 goal)
    {
        try
        {
            var bot = r.Bot;
            if (Engaged(bot) && Leashed(b, r, bot))
            {
                if (!r.Engaged) { r.Engaged = true; Sprint(r, false); Attach(r); LogEngaged(b, bot); }
                return;
            }
            r.Engaged = false;
            Detach(r);
            if (!r.Paused) { r.Paused = true; bot.PatrollingData?.Pause(); }
            var (passing, doorBlocks) = Door(bot);
            if (!passing && Time.unscaledTime >= r.NextPath) r.NextPath = Time.unscaledTime + (Path(b, bot, goal) ? PathEvery : PathRetry);
            var d = Vector3.Distance(bot.Position, goal);
            var run = !doorBlocks && (r.Sprinting ? d > SprintOff : d > SprintOn);
            Sprint(r, run);
            Face(bot, run, goal);
        }
        catch (Exception e)
        {
            if (driveWarned) return;
            driveWarned = true;
            Plugin.L.LogWarning("VisitAPI: could not drive a story attacker toward the player: " + e.GetBaseException().Message);
        }
    }

    /// 让位给原生的条件：正被压制，或 5 秒内亲眼看见过 35 米内的敌人。读不出来当在打
    static bool Engaged(BotOwner bot)
    {
        try
        {
            var m = bot.Memory;
            if (m == null) return false;
            if (m.IsUnderFire) return true;
            var e = m.GoalEnemy;
            return e != null && (e.IsVisible || Time.time - e.PersonalLastSeenTime < FightSeen)
                && Vector3.Distance(bot.Position, e.CurrPosition) < FightRange;
        }
        catch { return true; }
    }

    /// 拴绳：没拴，或离玩家不到 leash 米，才许交给原生打；远了接着往玩家压。
    /// 带 10 米回差：已经在原生手里打的，离玩家 leash + 10 米外才收回来，免得在圈边上每 0.25 秒摘一次装一次
    static bool Leashed(Batch b, Rusher r, BotOwner bot)
    {
        if (b.Leash <= 0f) return true;
        try { return Vector3.Distance(bot.Position, b.Target.Position) <= b.Leash + (r.Engaged ? LeashSlack : 0f); }
        catch { return true; }
    }

    /// 拴绳的回差（米）
    const float LeashSlack = 10f;

    /// 这一只要离开地图了（StoryLeave 调）：收冲刺、大脑装回去、从这一组拿掉，免得它被拆掉以后这里还对它装大脑
    internal static void Forget(BotOwner bot)
    {
        if (bot == null) return;
        foreach (var b in batches)
        {
            var r = b.Bots.Find(x => x.Bot != null && x.Bot.Pointer == bot.Pointer);
            if (r == null) continue;
            try { Sprint(r, false); }
            catch { }
            Attach(r);
            b.Bots.Remove(r);
            return;
        }
    }

    /// 喂原生开门：附近有关着的门不冲刺；Mover 在 NearDoor 态（原生开门器带着走到门把手、开门、穿过去）不发新路
    static (bool passing, bool blocksRun) Door(BotOwner bot)
    {
        try
        {
            var opener = bot.DoorOpener;
            if (opener == null) return (false, false);
            var status = opener.UpdateDoorInteractionStatus();
            return (bot.Mover.CurrentState == EBotMoverState.NearDoor, status != DoorInteractionStatus.CanRun);
        }
        catch (Exception e)
        {
            if (!doorWarned)
            {
                doorWarned = true;
                Plugin.L.LogWarning("VisitAPI: door handling failed; story attackers will not open doors by themselves: " + e.GetBaseException().Message);
            }
            return (false, false);
        }
    }

    /// 往玩家那里发路，返回整条路通没通。不通就走到能走的最近处（两次 GoToPoint），每组第一次不通时写一条警告。
    /// ⚠️ 路不通时调用方要把下一次发路推到 PathRetry 秒后：原生找「最近处」很费劲，几只兵每秒各两次会把游戏拖得很卡。
    static bool Path(Batch b, BotOwner bot, Vector3 goal)
    {
        var status = bot.GoToPoint(goal, true, 1.5f);
        if (status == NavMeshPathStatus.PathComplete) return true;
        bot.GoToPoint(goal, true, 1.5f, false, false);
        if (!b.NoPathLogged)
        {
            b.NoPathLogged = true;
            Plugin.L.LogWarning($"VisitAPI: story attackers have no complete path to the player ({status}); they go as far as they can, retrying every {PathRetry:0} s.");
        }
        return false;
    }

    /// 冲刺开关：以 Mover 上的实际状态为准，对不上就再发，同样的请求 0.25 秒一次；走原生冲刺入口
    static void Sprint(Rusher r, bool on)
    {
        r.Sprinting = on;
        var bot = r.Bot;
        if (bot.Mover.Sprinting == on || on == r.SprintAsked && Time.time - r.SprintAskedAt < 0.25f) return;
        r.SprintAsked = on;
        r.SprintAskedAt = Time.time;
        bot.Sprint(on);
    }

    /// 站着；冲刺时脸朝前，走的时候端枪朝玩家胸口。Mover 只管路不管朝向和姿态
    static void Face(BotOwner bot, bool run, Vector3 goal)
    {
        bot.SetPose(1f);
        if (run) bot.Steering.LookToMovingDirection();
        else bot.Steering.LookToPoint(goal + Vector3.up * 1.4f);
    }

    /// 全组收冲刺、大脑装回去（玩家死了 / 出图）
    static void Release(Batch b)
    {
        foreach (var r in b.Bots)
        {
            try { Sprint(r, false); }
            catch { }
            Attach(r);
        }
    }

    /// 冲的时候把兵的大脑从 AICoreController 的运行名单（_listAgents）里直接拿掉，它自己的追击 / 巡逻就不会每帧抹掉我们的走路指令。
    /// ⚠️ 不能用 RemoveNodeController：它只是把大脑记进 _listToDel，控制器每帧按这张单从运行名单里删，
    /// 而这张单从来不清空，之后 AddNodeController 加回去下一帧又被删，大脑永远装不回去。
    static void Detach(Rusher r)
    {
        if (r.Agent != null) return;
        var agent = r.Bot.Brain?.Agent;
        var ctrl = agent?._aiCoreController;
        if (agent == null || ctrl == null) return;
        ctrl._listAgents.Remove(agent);
        r.Agent = agent;
        r.Controller = ctrl;
    }

    /// 装回去：先从 _listToDel 里去掉（以防别处记过），再加回 _listAgents
    static void Attach(Rusher r)
    {
        if (r.Agent == null) return;
        try
        {
            r.Controller._listToDel.Remove(r.Agent);
            r.Controller._listAgents.Add(r.Agent);
        }
        catch (Exception e)
        {
            if (!brainWarned)
            {
                brainWarned = true;
                Plugin.L.LogWarning("VisitAPI: could not give a story attacker its own AI back: " + e.GetBaseException().Message);
            }
        }
        r.Agent = null;
        r.Controller = null;
    }

    // ───────────────────────── 日志 ─────────────────────────

    /// 有兵进了警戒区：只记一条（不交还原生，见类头）
    static void LogEntered(Batch b)
    {
        if (b.EnteredLogged || b.Area == null) return;
        foreach (var r in b.Bots)
        {
            if (!Inside(b.Area, r.Bot)) continue;
            b.EnteredLogged = true;
            Plugin.L.LogInfo($"VisitAPI: story attackers entered the guard area {Time.unscaledTime - b.Since:0} s after spawning; still pushing toward the player.");
            return;
        }
    }

    /// 这组第一次有兵打起来：离玩家几米、是不是被压制、兵组是不是把玩家当敌人（开火、喊话不对时先看这条）
    static void LogEngaged(Batch b, BotOwner bot)
    {
        if (b.EngagedLogged) return;
        b.EngagedLogged = true;
        try
        {
            var g = bot.BotsGroup;
            Plugin.L.LogInfo($"VisitAPI: story attacker engaged {Time.unscaledTime - b.Since:0} s after spawning, {Meters(bot, b.Target)} from the player "
                + $"(under fire: {bot.Memory?.IsUnderFire}); enemy to its group: {g?.IsEnemy(b.Target)}, known to its group: {g?.Enemies?.ContainsKey(b.Target) == true}.");
        }
        catch { }
    }

    /// 每 10 秒一条：几只活着、最近的离玩家几米、几只在冲几只在打、第一只当前的 AI 层
    static void Progress(Batch b, Vector3 goal)
    {
        if (Time.unscaledTime < b.NextProgress) return;
        b.NextProgress = Time.unscaledTime + ProgressEvery;
        var best = float.MaxValue;
        var fighting = 0;
        foreach (var r in b.Bots)
        {
            if (r.Engaged) fighting++;
            try { best = Mathf.Min(best, Vector3.Distance(r.Bot.Position, goal)); }
            catch { }
        }
        Plugin.L.LogInfo($"VisitAPI: story attackers: {b.Bots.Count} alive, closest {best:0} m from the player, "
            + $"{b.Bots.Count - fighting} rushing / {fighting} fighting, first one's AI layer: {Layer(b.Bots[0].Bot)}.");
    }

    static bool Inside(GameObject area, BotOwner bot)
    {
        try { return area != null && RaidTriggers.Contains(area, bot.Position); }
        catch { return false; }
    }

    static string Layer(BotOwner bot)
    {
        try { return bot.Brain?.ActiveLayerName() ?? "?"; }
        catch { return "?"; }
    }

    static string Where(BotOwner bot)
    {
        try { return Fmt(bot.Position); }
        catch { return "?"; }
    }

    static string Meters(BotOwner bot, Player p)
    {
        try { return $"{Vector3.Distance(bot.Position, p.Position):0} m"; }
        catch { return "? m"; }
    }

    /// 坐标写进日志（一位小数）。StoryWalk 也用
    internal static string Fmt(Vector3 v) => $"({v.x:0.#}, {v.y:0.#}, {v.z:0.#})";
}
