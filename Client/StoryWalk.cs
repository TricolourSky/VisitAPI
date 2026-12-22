using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.AI;
using static VisitAPI.Client.Shared;   // Alive：兵活着没

namespace VisitAPI.Client;

/// 一队兵沿录好的路线走、走完消失（刷兵条目写 `walk: { route, speed?, gap?, hide?, doneVar? }`，RaidWatcher 推）：刷出来后对玩家中立（NpcGuard.Latch）、摘大脑、暂停巡逻；
/// 一只隔 gap 秒出发，沿路线走（Mover.GoToByWay，站着、不冲刺、档位 speed、喂原生开门）；玩家打了这一组、或它挨打 / 被压制就装回大脑交给原生；
/// 走到头后等玩家看不见（最多 hide 秒，默认 30）再原生「离开地图」；都走完后记剧情事件 `<条目id>.gone`（StoryEvents，`auto.on` 据此再开口）。
/// ⚠️ 不摘大脑的话，原生巡逻 / 交火每帧抹掉路线。
static class StoryWalk
{
    /// 条目的 `walk`（路线点由服务端从包里 routes\ 抄进来）
    internal sealed class Spec
    {
        public string Route;
        public List<Vector3> Points = new();
        public float Speed = 0.7f, Gap = 2.5f, Hide = 30f;
        /// `doneVar`：「这一队走完了」的档案变量 id（走完记 1；剧本补救选项用，见 StoryEvents.SetVar）
        public string DoneVar;
    }

    /// Fighting = 被惹了、交回原生在打（不算「走完」，打死了 / 打了 3 分钟才算）
    internal enum State { Waiting, Walking, AtEnd, Fighting, Done }

    internal sealed class Walker
    {
        public BotOwner Bot;
        public string Name;
        public int Order, Index, Stucks;
        internal State State;
        public float StartAt, WalkSince, EndSince, LegAt, MovedAt, FightSince;
        public Vector3 LastPos;
        /// 摘下来的大脑（null = 还没摘到 / 已经装回去了）
        public AICoreAgentBase Agent;
        public AICoreController Ctrl;
        /// 怎么结束的（日志用）：left / died / fighting
        public string How;
    }

    /// 一次刷出来的一队（StorySpawns 放兵时建）
    internal sealed class Batch
    {
        public StorySpawns.Entry E;
        public int Expected;
        public float Since, FirstAt = -1f;
        public readonly List<Walker> Bots = new();
    }

    /// 一队一只都没来，这么久后也当「走完了」（免得剧情卡死）
    const float EmptyGrace = 90f;
    /// 走到离最后一个点这么近（米）算到头；卡住：这么多秒没挪半米；连着几次卡住就往前挪
    const float EndNear = 2.5f, StuckAfter = 4f;
    const int StuckJump = 3;
    /// 一只最多走多久（秒）就当走到头（兜底，免得卡在哪儿一直不散）；被惹了打多久（秒）就不再等它
    const float WalkGiveUp = 240f, FightCount = 180f;
    /// 玩家看不见：不在视线这么多度内（或者中间挡着）；这么远也算看不见
    const float SightAngle = 60f, SightFar = 300f;

    static readonly List<Batch> batches = new();
    static readonly NavMeshPath path = new();

    public static Batch NewBatch(StorySpawns.Entry e, int expected)
    {
        var b = new Batch { E = e, Expected = expected, Since = Time.unscaledTime };
        batches.Add(b);
        return b;
    }

    /// 兵激活时（StorySpawns 的激活回调）：记下来、对玩家中立、订受伤事件；从下一拍起摘大脑、排队出发
    public static void Add(Batch b, BotOwner bot)
    {
        if (b == null || bot == null) return;
        if (!batches.Contains(b)) batches.Add(b);   // 这一队已经算完了才到的那只（等满 90 秒以后）也要带着走，不然它原地站着巡逻
        if (b.FirstAt < 0f) b.FirstAt = Time.unscaledTime;
        var w = new Walker { Bot = bot, Name = RaidNpcs.Name(bot), Order = b.Bots.Count, LastPos = bot.Position, MovedAt = Time.unscaledTime };
        w.StartAt = b.FirstAt + b.E.Walk.Gap * w.Order;
        b.Bots.Add(w);
        try
        {
            NpcGuard.Latch(bot.BotsGroup, bot);
            NpcGuard.Watch(bot.GetPlayer);
        }
        catch (Exception e) { Warn("neutral", $"story walk {b.E.Id}: could not make {w.Name} neutral to the player: {e.GetBaseException().Message}"); }
        if (w.Order == 0) Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id}: first one ({w.Name}) arrived at {StoryRush.Fmt(bot.Position)}; they walk route '{b.E.Walk.Route}' one by one.");
    }

    /// 这一只要离开地图了（StoryLeave 调）：不再带它走，大脑装回去、记成走完了（这一队照常算「走完」）
    internal static void Forget(BotOwner bot)
    {
        if (bot == null) return;
        foreach (var b in batches)
            foreach (var w in b.Bots)
            {
                if (w.Bot == null || w.Bot.Pointer != bot.Pointer || w.State == State.Done) continue;
                Attach(w);
                w.State = State.Done;
                w.How = "left the map (its 'leave' gate opened)";
                return;
            }
    }

    /// 出图：摘下来的大脑装回去（兵这时多半在销毁，装不回去也不要紧）
    public static void Clear()
    {
        foreach (var b in batches)
            foreach (var w in b.Bots) Attach(w);
        batches.Clear();
    }

    /// RaidWatcher 战局里 0.25 秒一次
    public static void Tick()
    {
        for (var i = batches.Count - 1; i >= 0; i--)
        {
            var b = batches[i];
            foreach (var w in b.Bots)
            {
                try { Drive(b, w); }
                catch (Exception e) { Warn("drive " + b.E.Id, $"story walk {b.E.Id}: could not drive {w.Name}: {e.GetBaseException().Message}"); }
            }
            if (Finished(b)) batches.RemoveAt(i);
        }
    }

    /// 这一队都走完了没有（都离开了 / 死了 / 交回原生了，或者一直没来）：是就记剧情事件「走完了」
    static bool Finished(Batch b)
    {
        var waitingForMore = b.Bots.Count < b.Expected && Time.unscaledTime - b.Since < EmptyGrace;
        if (waitingForMore || b.Bots.Exists(w => w.State != State.Done)) return false;
        if (b.Bots.Count == 0) Plugin.L.LogWarning($"VisitAPI: story walk {b.E.Id}: none of the {b.Expected} bot(s) arrived in {EmptyGrace:0} s; counting the walk as over.");
        var how = new List<string>();
        foreach (var w in b.Bots) how.Add($"{w.Name} {w.How}");
        Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id} is over ({(how.Count > 0 ? string.Join(", ", how) : "nobody came")}).");
        StoryEvents.SetVar(b.E.Walk.DoneVar, 1, $"{b.E.Id}: the walk is over");
        StoryEvents.Raise(b.E.Id + ".gone");
        return true;
    }

    /// 推一只：死了就结束；被惹了交回原生打（打死了 / 打满 3 分钟才算结束）；大脑没摘到就先摘；按状态走
    static void Drive(Batch b, Walker w)
    {
        if (w.State == State.Done) return;
        if (!Alive(w.Bot)) { End(b, w, w.State == State.Fighting ? "died fighting" : "died"); return; }
        if (w.State == State.Fighting)
        {
            if (Time.unscaledTime - w.FightSince > FightCount) End(b, w, $"still fighting after {FightCount:0} s, no longer waited for");
            return;
        }
        if (Provoked(w.Bot)) { Fight(b, w); return; }
        if (w.Agent == null && !Detach(w)) return;
        if (w.State == State.Waiting) Wait(b, w);
        else if (w.State == State.Walking) Walk(b, w);
        else AtEnd(b, w);
    }

    /// 被惹了：大脑装回去，原生自己打（之后不再带它走）
    static void Fight(Batch b, Walker w)
    {
        w.State = State.Fighting;
        w.FightSince = Time.unscaledTime;
        Attach(w);
        Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id}: {w.Name} was attacked; it fights on its own from now on.");
    }

    /// 被惹了：玩家打了这一组（NpcGuard 记的），或者它自己挨打 / 被压制
    static bool Provoked(BotOwner bot)
    {
        try { return NpcGuard.IsProvoked(bot) || bot.Memory?.IsUnderFire == true; }
        catch { return true; }
    }

    /// 结束一只（死了 / 离开地图了 / 打了太久）。离开地图的在 AtEnd 里装回大脑再走；打着的早就装回去了
    static void End(Batch b, Walker w, string how)
    {
        w.State = State.Done;
        w.How = how;
        if (how != "died") Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id}: {w.Name} {how}.");
    }

    /// 排队：站着朝路线起点看，到了自己出发的时刻就走
    static void Wait(Batch b, Walker w)
    {
        if (Time.unscaledTime < w.StartAt) { w.Bot.StopMove(); return; }
        w.Index = Nearest(b.E.Walk.Points, w.Bot.Position, 0, b.E.Walk.Points.Count - 1, out _);
        w.State = State.Walking;
        w.WalkSince = Time.unscaledTime;
        Give(b, w);
    }

    /// 在走：喂开门；找走到第几个点了（只往前）；到头了停下等玩家看不见；路没了 / 卡住就从走到的点重给（卡住 3 次、玩家看不见时往前挪 3 个点）。
    /// 到头 = 走到最后三个点、离最后一个点 2.5 米内；或在最后三个点上原生那条路走完了 / 卡住 3 次了（终点那一点可能贴不上网格，停在差一点的地方）；或走了 4 分钟还没到（兜底）
    static void Walk(Batch b, Walker w)
    {
        var pts = b.E.Walk.Points;
        var passing = Door(w.Bot);
        var i = Nearest(pts, w.Bot.Position, w.Index, Mathf.Min(w.Index + 15, pts.Count - 1), out var d);
        if (d < 6f && i > w.Index) { w.Index = i; w.Stucks = 0; }
        var lost = !w.Bot.Mover.HasPathAndNoComplete && Time.unscaledTime - w.LegAt > 1f;
        var nearEnd = w.Index >= pts.Count - 3;
        if (nearEnd && (lost || Flat(pts[pts.Count - 1] - w.Bot.Position).magnitude <= EndNear) || Time.unscaledTime - w.WalkSince > WalkGiveUp) { ToEnd(w); return; }
        if (Moved(w) || passing) return;
        if (!lost && Time.unscaledTime - w.MovedAt <= StuckAfter) return;
        w.MovedAt = Time.unscaledTime;
        if (!lost && ++w.Stucks >= StuckJump && (nearEnd ? ToEnd(w) : Jump(b, w))) return;
        Give(b, w);
    }

    /// 停下、开始等玩家看不见（AtEnd）。返回 true
    static bool ToEnd(Walker w)
    {
        w.Bot.StopMove();
        w.State = State.AtEnd;
        w.EndSince = Time.unscaledTime;
        return true;
    }

    /// 挪了半米以上：卡住计时重来
    static bool Moved(Walker w)
    {
        if ((w.Bot.Position - w.LastPos).sqrMagnitude <= 0.25f) return false;
        w.LastPos = w.Bot.Position;
        w.MovedAt = Time.unscaledTime;
        return true;
    }

    /// 走到头：等玩家看不见（最多 hide 秒）再离开地图
    static void AtEnd(Batch b, Walker w)
    {
        var waited = Time.unscaledTime - w.EndSince;
        if (!Hidden(w.Bot) && waited < b.E.Walk.Hide) return;
        Attach(w);
        try { w.Bot.LeaveData?.RemoveFromMap(); }
        catch (Exception e) { Warn("leave", $"story walk {b.E.Id}: {w.Name} could not leave the map: {e.GetBaseException().Message}"); }
        End(b, w, waited < b.E.Walk.Hide ? "left the map out of the player's sight" : $"left the map after {waited:0} s (the player kept watching)");
    }

    /// 给路：离路线点 3 米外先按导航网格算到那个点（拐点接在前面，GoToByWay 两点之间只走直线），再接上从那个点到终点的路线点；
    /// 站着、不冲刺、档位 speed、脸朝走的方向
    static void Give(Batch b, Walker w)
    {
        var pts = b.E.Walk.Points;
        var bot = w.Bot;
        var way = new List<Vector3>();
        var first = pts[w.Index];
        // ⚠️ 只在原地图上算：补出来的路只给同伴走，别的兵走上去会被 TrailNav 每秒弹回原地图
        if (Flat(first - bot.Position).magnitude > 3f && NavMesh.CalculatePath(bot.Position, first, TrailNav.NativeMask, path))
        {
            var c = path.corners;
            for (var k = 1; k < c.Length - 1; k++) way.Add(c[k]);
        }
        for (var k = w.Index; k < pts.Count; k++) way.Add(pts[k]);
        var arr = new Il2CppStructArray<Vector3>(way.Count);
        for (var k = 0; k < way.Count; k++) arr[k] = way[k];
        bot.SetPose(1f);
        bot.Sprint(false);
        bot.SetTargetMoveSpeed(b.E.Walk.Speed);
        bot.Mover.GoToByWay(arr, 1f);
        bot.Steering.LookToMovingDirection();
        w.LegAt = Time.unscaledTime;
        w.MovedAt = Time.unscaledTime;
        if (w.Order == 0 && w.Index == 0) Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id}: {w.Name} sets off ({way.Count} points to the end of the route).");
    }

    /// 卡住 3 次：玩家看不见它时往前挪到路线上 3～6 个点外第一个能站的点（看不见才作弊），重给路。返回 true = 挪了
    static bool Jump(Batch b, Walker w)
    {
        if (!Hidden(w.Bot)) return false;
        var pts = b.E.Walk.Points;
        for (var k = w.Index + 3; k <= Mathf.Min(w.Index + 6, pts.Count - 1); k++)
        {
            if (!NavMesh.SamplePosition(pts[k], out var hit, 1f, TrailNav.NativeMask)) continue;
            var err = TrailNav.Put(w.Bot, hit.position);
            if (err != null) Warn("jump", $"story walk {b.E.Id}: could not resync {w.Name} after moving it: {err}");
            Plugin.L.LogInfo($"VisitAPI: story walk {b.E.Id}: {w.Name} was stuck at route point {w.Index + 1}/{pts.Count}; moved it to point {k + 1}, out of the player's sight.");
            w.Index = k;
            w.Stucks = 0;
            Give(b, w);
            return true;
        }
        return false;
    }

    /// 喂原生开门（同 StoryRush.Door）：Mover 在 NearDoor 态时原生开门器自己带着走，返回 true（这时别重给路）
    static bool Door(BotOwner bot)
    {
        try
        {
            bot.DoorOpener?.UpdateDoorInteractionStatus();
            return bot.Mover.CurrentState == EBotMoverState.NearDoor;
        }
        catch (Exception e)
        {
            Warn("door", "story walk: door handling failed; walkers will not open doors by themselves: " + e.GetBaseException().Message);
            return false;
        }
    }

    /// 玩家看不见这只：玩家死了 / 不在；300 米外；不在玩家视线 60° 内；或者从玩家眼睛到它胸口中间有墙 / 地形挡着
    static bool Hidden(BotOwner bot)
    {
        try
        {
            var me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
            if (me == null || me.HealthController?.IsAlive != true) return true;
            var eye = me.Position + Vector3.up * 1.5f;
            var chest = bot.Position + Vector3.up * 1.4f;
            var to = chest - eye;
            if (to.magnitude > SightFar || Vector3.Angle(me.LookDirection, to) > SightAngle) return true;
            return Physics.Linecast(eye, chest, LayersMaskController.HighPolyWithTerrainMask);
        }
        catch { return true; }
    }

    /// 摘大脑（做法同 StoryRush.Detach）+ 暂停巡逻、停步、站直。大脑还没起来返回 false（下一拍再摘）
    static bool Detach(Walker w)
    {
        var agent = w.Bot.Brain?.Agent;
        var ctrl = agent?._aiCoreController;
        if (agent == null || ctrl == null) return false;
        ctrl._listAgents.Remove(agent);
        w.Agent = agent;
        w.Ctrl = ctrl;
        try
        {
            w.Bot.PatrollingData?.Pause();
            w.Bot.StopMove();
            w.Bot.Sprint(false);
            w.Bot.SetPose(1f);
        }
        catch (Exception e) { Warn("detach", $"story walk: could not hold {w.Name} still before walking: {e.GetBaseException().Message}"); }
        return true;
    }

    /// ⚠️ 装回去（同 StoryRush.Attach）：先从待删单里去掉，再加回运行名单
    static void Attach(Walker w)
    {
        if (w.Agent == null) return;
        try
        {
            w.Ctrl._listToDel.Remove(w.Agent);
            w.Ctrl._listAgents.Add(w.Agent);   // 运行名单是 HashSet，已经在里面也不会加第二份
        }
        catch (Exception e) { Warn("attach", $"story walk: could not give {w.Name} its own AI back: {e.GetBaseException().Message}"); }
        w.Agent = null;
        w.Ctrl = null;
    }

    /// 路线点 from～to（含）里离 p 最近的（平面距离，高差 4 米外的不要）；d = 多远
    static int Nearest(List<Vector3> pts, Vector3 p, int from, int to, out float d)
    {
        var best = from;
        d = float.MaxValue;
        for (var i = Math.Max(from, 0); i <= to && i < pts.Count; i++)
        {
            if (Math.Abs(pts[i].y - p.y) > 4f) continue;
            var dd = Flat(pts[i] - p).magnitude;
            if (dd < d) { d = dd; best = i; }
        }
        return best;
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);

    static void Warn(string key, string message) => Shared.WarnOnce("StoryWalk." + key, message);
}
