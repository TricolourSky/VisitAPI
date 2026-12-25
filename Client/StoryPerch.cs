using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.AI;
using static VisitAPI.Client.Shared;   // Alive：兵活着没

namespace VisitAPI.Client;

/// 趴 / 蹲在固定点上守着的同伴。刷兵条目写 `at`（那块地方没有导航网格）+ `perch: { aim, range?, spare?, pose?, watch?, followVar? }`；带路终点的 `lead.end` 同一个写法。
/// 到了就摘大脑、传到 at、原生贴网格对它跳过（EscortHop.Hold）、每帧趴着瞄 aim；被打才由 EscortCombat 还手（射程 range，spare 里的兵种不打）；
/// 对话时不动（RaidNpcs 不叫 NpcTalk）；对话执行到条目 `join` 那一句后、对话关了就起身，交给 RaidCompanion.Adopt 跟到撤离。
static class StoryPerch
{
    /// 条目的 `perch`
    internal sealed class Spec
    {
        public Vector3 Aim;
        /// 写了 aim（没写的：带路终点就朝它走到时脸朝的方向瞄）
        public bool HasAim;
        public float Range = 400f;
        public readonly List<string> Spare = new();
        /// `followVar`：「这一局同伴跟上了没有」的档案变量 id（Flag）
        public string FollowVar;
        /// `pose: crouch`：蹲着守（不写 = 趴着）
        public bool Crouch;
        /// `watch: "<刷兵条目 id>"`：那条刷出来的人还在图上时，没在打就瞄着离它最近的那只（不开枪）；走光了瞄回 aim
        public string Watch;
    }

    sealed class Perched
    {
        public StorySpawns.Entry E;
        /// 守的写法（条目的 perch，或带路终点的 lead.end）
        public Spec S;
        /// 守的点（perch = 条目的 at，传上去；带路终点 = 它走到的地方，不传）、枪口对着的点
        public Vector3 At, AimAt;
        public BotOwner Bot;
        public Player Player;
        public string Name;
        /// 每帧要用的原生零件（兵活着时不变；摘大脑那一下取，同 EscortCombat 的 Cache）
        public BotMover Mover;
        public BotMemory Memory;
        public AimingManager Aimer;
        public MovementContext Moves;
        /// 摘下来的大脑（null = 还没摘到：刚激活那一下大脑还没起来）
        public AICoreAgentBase Agent;
        public AICoreController Ctrl;
        public bool Placed, Joining;
        /// 谁叫它跟上的（null = 本机玩家）
        public Player Asker;
        /// 趴上去时把 followVar 清零了（玩家档案还没好就下一帧再写）
        public bool Flagged;
        public int Puts;
        /// ErrorUntil：这一帧推的时候出错了，先歇到这个时刻（别每帧抛一次）
        public float ProvokedUntil, JoinSince = -1f, ErrorUntil;
        /// 没在打时顾枪（Rearm）：下一次看的时刻、下一次能试换弹的时刻
        public float CareAt, ReloadAt;
        /// watch：正瞄着的那个人（null = 瞄 aim）、下一次重挑的时刻
        public Player Watched;
        public float WatchNext;
    }

    /// 蹲着守时蹲到多低（1 = 站直）
    const float CrouchPose = 0.5f;
    /// 被弹开这么远（米）就放回去；最多放几次（别和原生拉锯）
    const float PutBack = 1f;
    const int MaxPuts = 20;
    /// 挨打以后多久（秒）内还手
    const float ProvokeWindow = 20f;
    /// 叫同伴跟上以后，等脚下补好地图最多多久（秒）
    const float PatchWait = 5f;

    static readonly List<Perched> perched = new();
    static readonly HashSet<string> joinLines = new(StringComparer.Ordinal);

    /// 这一局有「对话走到某句就叫同伴跟上」的条目（TalkSpawns 的台词钩子据此决定要不要读台词 id）
    internal static bool Listening => joinLines.Count > 0;

    /// 进战局（TalkSpawns.Begin）：这张图上趴着的条目里「叫同伴跟上」的那几句
    public static void Begin(string location)
    {
        foreach (var e in StorySpawns.PerchEntries(location))
            if (e.JoinLine != null) joinLines.Add(e.JoinLine);
    }

    /// 出图 / 进新的一局（TalkSpawns.Clear）：只清记号，兵由原生收拾
    public static void Clear()
    {
        perched.Clear();
        joinLines.Clear();
        EscortHop.ClearHeld();
    }

    /// 这只兵现在趴着（RaidNpcs 开对话时据此不叫 NpcTalk）
    internal static bool Has(BotOwner bot) => Find(bot) != null;

    /// 这个人现在趴着（TrailNav 弹走补丁上的外人时跳过它：它脚下的补丁就是给它补的）
    internal static bool Holds(Player pl)
    {
        if (pl == null || perched.Count == 0) return false;
        foreach (var p in perched)
            if (p.Player != null && p.Player.Pointer == pl.Pointer) return true;
        return false;
    }

    static Perched Find(BotOwner bot)
    {
        if (bot == null) return null;
        foreach (var p in perched)
            if (p.Bot.Pointer == bot.Pointer) return p;
        return null;
    }

    /// 到了（StorySpawns 的激活回调）：记下来，从下一帧起摘大脑、传上去、趴下（写了 pose: crouch 的蹲下）
    public static void Arrived(StorySpawns.Entry e, BotOwner bot)
    {
        if (bot == null || e?.Perch == null) return;
        var p = new Perched { E = e, S = e.Perch, At = e.At, Bot = bot, Player = bot.GetPlayer, Name = RaidNpcs.Name(bot) };
        p.AimAt = e.Perch.HasAim ? e.Perch.Aim : AimAhead(bot);
        perched.Add(p);
        EscortHop.Hold(bot);
        var at = bot.Position;
        Plugin.L.LogInfo($"VisitAPI: story spawn {e.Id}: {p.Name} arrived at ({at.x:0.#}, {at.y:0.#}, {at.z:0.#}); she goes up to her spot and {(p.S.Crouch ? "crouches" : "lies down")} there.");
    }

    /// 带路的同伴走到了路线终点（EscortFollow 交过来，它的大脑一直摘着）：就在它站的地方蹲 / 趴着守（不传送），
    /// 只还手、spare 里的兵种不打、没在打就瞄着 aim（没写就瞄它这时脸朝的方向）。之后同 Arrived：死了 / 出图收尾
    internal static void Take(StorySpawns.Entry e, Spec s, BotOwner bot, AICoreAgentBase agent, AICoreController ctrl)
    {
        if (bot == null || s == null || Find(bot) != null) return;   // 已经在守的不再接一次
        var p = new Perched { E = e, S = s, At = bot.Position, Bot = bot, Player = bot.GetPlayer, Name = RaidNpcs.Name(bot), Agent = agent, Ctrl = ctrl, Placed = true };
        p.AimAt = s.HasAim ? s.Aim : AimAhead(bot);
        Cache(p);
        perched.Add(p);
        EscortHop.Hold(bot);
        bot.StopMove();
        bot.Sprint(false);
        Pose(p);
        var at = p.At;
        Plugin.L.LogInfo($"VisitAPI: story spawn {e?.Id}: {p.Name} reached the end of her route at ({at.x:0.#}, {at.y:0.#}, {at.z:0.#}); "
            + $"she {(s.Crouch ? "crouches" : "lies down")} there and only fights back.");
    }

    /// 同伴要离开地图了（StoryLeave 调）：不再守，收手、不再跳过贴网格、起身、大脑装回去（之后原生「离开地图」）。不在守的不管
    internal static void Forget(BotOwner bot)
    {
        var p = Find(bot);
        if (p == null) return;
        perched.Remove(p);
        Release(p);
    }

    /// 没写 aim 时瞄哪：它脸朝的方向 50 米外（平着）
    static Vector3 AimAhead(BotOwner bot)
    {
        var pl = bot.GetPlayer;
        var look = pl != null ? pl.LookDirection : Vector3.forward;
        look.y = 0f;
        if (look.sqrMagnitude < 0.01f) look = Vector3.forward;
        return bot.Position + Vector3.up * 1.2f + look.normalized * 50f;
    }

    /// 每帧（EscortFollow.Tick，排在 EscortCombat.Frame 后面：同伴在打就不抢瞄准）。出错的那只歇 1 秒再推
    public static void Frame()
    {
        if (perched.Count == 0) return;
        for (var i = perched.Count - 1; i >= 0; i--)
        {
            var p = perched[i];
            if (Time.time < p.ErrorUntil) continue;
            try { if (!Step(p)) perched.RemoveAt(i); }
            catch (Exception ex)
            {
                p.ErrorUntil = Time.time + 1f;
                Warn("step " + p.E.Id, $"story spawn {p.E.Id}: {p.Name} could not be kept at her spot: {ex.GetBaseException().Message}");
            }
        }
    }

    /// 推一只；返回 false = 不再管它（死了 / 起身跟玩家走了）
    static bool Step(Perched p)
    {
        if (!Alive(p.Bot)) { Drop(p, "she died or the raid is ending"); return false; }
        if (p.Agent == null && !Freeze(p)) return true;   // 刚激活那一下大脑还没起来，下一帧再摘
        if (!p.Flagged) p.Flagged = Flag(p, 0, "she lies on her spot, not with the player yet");
        Keep(p);
        if (p.Joining && TryJoin(p)) return false;
        Fight(p);
        if (!EscortCombat.Engaged(p.Bot)) { AimHome(p); Rearm(p); }
        return true;
    }

    /// 没在打：周围安全了换回主武器、弹匣不满换上（同跟着走时 EscortFollow 顾自己那两步）。0.5 秒看一次
    static void Rearm(Perched p)
    {
        if (Time.time < p.CareAt) return;
        p.CareAt = Time.time + 0.5f;
        if (EscortCombat.BackToMain(p.Bot)) return;
        var wm = p.Bot.WeaponManager;
        if (wm != null) EscortFollow.TopUp(wm, ref p.ReloadAt);
    }

    /// 摘大脑（做法同 RaidCompanion.Freeze）：它自己不走、不打；停步、收冲刺、趴下（蹲着守的蹲下）。顺手存下每帧要用的原生零件
    static bool Freeze(Perched p)
    {
        var a = p.Bot.Brain?.Agent;
        var c = a?._aiCoreController;
        if (a == null || c == null) return false;
        c._listAgents.Remove(a);
        p.Agent = a;
        p.Ctrl = c;
        Cache(p);
        p.Bot.StopMove();
        p.Bot.Sprint(false);
        Pose(p);
        return true;
    }

    /// 每帧要用的原生零件（兵活着时不变）
    static void Cache(Perched p)
    {
        p.Mover = p.Bot.Mover;
        p.Memory = p.Bot.Memory;
        p.Aimer = p.Bot.AimingManager;
        p.Moves = p.Player?.MovementContext;
    }

    /// 在点上（第一次传上去；被弹开 1 米以上再放回去，最多 20 次）、趴着 / 蹲着
    static void Keep(Perched p)
    {
        var off = Vector3.Distance(p.Bot.Position, p.At);
        if (!p.Placed || (off > PutBack && p.Puts < MaxPuts)) Put(p, off);
        Pose(p);
    }

    /// 趴着 / 蹲着（pose: crouch）：不在这个姿势才叫原生改（不每帧都调）
    static void Pose(Perched p)
    {
        if (!p.S.Crouch)
        {
            if (p.Moves != null && !p.Moves.IsInPronePose) p.Mover.DoProne(true);
            return;
        }
        if (p.Moves != null && p.Moves.IsInPronePose) p.Mover.DoProne(false);
        if (p.Mover.TargetPose > CrouchPose + 0.05f) p.Bot.SetPose(CrouchPose);
    }

    /// 传到 at（不贴回导航网格：那块高处本来就没有）。
    /// ⚠️ 原生 Mover 记的路点 / 贴网格点都要对齐到这里（同 TrailNav.Put，少了 SetPlayerToNavMesh），不然 Mover 以为同伴还在刷出来的那一点
    static void Put(Perched p, float off)
    {
        p.Bot.StopMove();
        p.Player.Teleport(p.At + Vector3.up * 0.1f, false);
        p.Mover.PositionOnWayInner = p.At;
        p.Mover._lastGoodCastPoint = p.At;
        p.Mover._prevSuccessLinkedFrom = p.At;
        p.Mover._prevLinkPos = p.At;
        p.Puts++;
        var aim = p.AimAt;
        if (p.Placed) Plugin.L.LogInfo($"VisitAPI: story spawn {p.E.Id}: {p.Name} was knocked {off:0.0} m off her spot; put back ({p.Puts}/{MaxPuts}).");
        else Plugin.L.LogInfo($"VisitAPI: story spawn {p.E.Id}: {p.Name} is on her spot, {(p.S.Crouch ? "crouching" : "lying down")} and aiming at ({aim.x:0.#}, {aim.y:0.#}, {aim.z:0.#}).");
        p.Placed = true;
    }

    /// 挨打还手：20 秒内被打过就归 EscortCombat 打（同伴的射程、spare 不打），不然不归它打（看见敌人也不开枪）
    static void Fight(Perched p)
    {
        var mem = p.Memory;
        if (mem != null && mem.IsUnderFire)
        {
            if (Time.time >= p.ProvokedUntil) Plugin.L.LogInfo($"VisitAPI: story spawn {p.E.Id}: {p.Name} is under fire; she fights back from where she {(p.S.Crouch ? "crouches" : "lies")}.");
            p.ProvokedUntil = Time.time + ProvokeWindow;
        }
        EscortCombat.Perch(p.Bot, p.Name, p.S.Range, p.S.Spare);
        EscortCombat.Arm(p.Bot, p.Name, Time.time < p.ProvokedUntil ? null : "not under fire");
    }

    /// 没在打：瞄回 aim 那一点；写了 watch 的、那条刷出来的人在图上就瞄着最近的那只（原生瞄准每次只推一帧，要每帧推）
    static void AimHome(Perched p)
    {
        var aim = p.Aimer.CurrentAiming;
        if (aim == null) return;   // 刚激活还没拿上枪：下一帧再瞄
        aim.SetTarget(BotAimTarget.Enemy(WatchPoint(p) ?? p.AimAt, default(ELookObstacleType)));
        p.Aimer.NodeUpdate();
    }

    /// `watch`：那条刷兵刷出来、还活着、在图上的人里离同伴最近的那只，瞄他的胸口。只是瞄，开不开枪还是「只还手」那一套（Fight）。0.5 秒重挑一次；开始瞄 / 瞄回 aim 各记一条日志
    static Vector3? WatchPoint(Perched p)
    {
        var id = p.S.Watch;
        if (id == null) return null;
        if (Time.time >= p.WatchNext)
        {
            p.WatchNext = Time.time + 0.5f;
            var who = StorySpawns.NearestFrom(id, p.Bot.Position);
            if ((who == null) != (p.Watched == null))
                Plugin.L.LogInfo($"VisitAPI: story spawn {p.E?.Id}: {p.Name} " + (who != null ? $"watches '{id}' ({Vector3.Distance(who.Position, p.Bot.Position):0} m away)." : $"has no '{id}' left on the map; back to her aim point."));
            p.Watched = who;
        }
        if (p.Watched == null) return null;
        try { return p.Watched.Position + Vector3.up * 1.3f; }
        catch { p.Watched = null; return null; }   // 两次重挑之间离开了地图 / 被拆掉：这一帧瞄回 aim
    }

    // ───────────────────────── 叫同伴跟上 ─────────────────────────

    /// 这一句是哪只的「叫同伴跟上」（客机据此决定要不要报给房主，兵在房主那边）
    internal static bool Hears(string id) => id != null && joinLines.Contains(id);

    /// 对话执行到一句台词（TalkSpawns 的台词钩子；who = 队友说的，null = 本机玩家）：是哪只的「叫同伴跟上」那一句就记下（对话关了再起身）
    internal static void OnLine(string id, Player who)
    {
        if (!Hears(id)) return;
        foreach (var p in perched)
        {
            if (p.E.JoinLine != id || p.Joining) continue;
            p.Joining = true;
            p.Asker = who;
            p.JoinSince = -1f;
            Plugin.L.LogInfo($"VisitAPI: story spawn {p.E.Id}: the player asked {p.Name} to come along; she gets up when the dialogue closes.");
        }
    }

    /// 对话关了：先在它脚下补一块地图（补好或等满 5 秒），再放开、起身、交给同伴那一套。成了返回 true
    static bool TryJoin(Perched p)
    {
        if (Room.InDialog(p.Asker)) return false;
        if (p.JoinSince < 0f) p.JoinSince = Time.time;
        if (!Walkable(p.Bot.Position) && Time.time - p.JoinSince < PatchWait)
        {
            TrailNav.EnsureAround(p.Bot.Position);
            return false;
        }
        Release(p);
        RaidCompanion.Adopt(p.E, p.Bot, StorySpawns.Leader(p.E, Singleton<GameWorld>.Instance, p.Asker));
        Flag(p, 1, "she came along");
        return true;
    }

    /// 读条目 `perch.followVar`：「这一局同伴跟上了没有」的档案变量。剧本里「一起去」写 `ifvar 变量=0`、叫同伴跟上的节点写 `set 变量=1`。
    /// 撤离 / 阵亡时客户端的变量整个盖回服务端（同 StoryHints），所以同伴趴上去时清零，真起身跟上时再记 1（Esc 关掉对话没点到 `set` 那条选项的保险）。
    /// 写的是本局玩家档案（局内对话读写的就是这一份；联机时正在做这一步的人各写各的）。返回 false = 玩家档案还没好，下一帧再来
    static bool Flag(Perched p, int value, string why)
    {
        var e = p.E;
        var v = p.S?.FollowVar;
        if (string.IsNullOrEmpty(v)) return true;
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (!StorySpawns.Mine(e, world)) { StoryEvents.TellVar(e, v, value); return true; }
            var vars = world?.MainPlayer?.Profile?.ProfileVariables;
            if (vars == null) return false;
            StoryEvents.TellVar(e, v, value);
            MongoID id = v;   // 字符串隐式转换（同 StoryHints.MarkSeen）
            vars.SetVariableValue(id, value);
            Plugin.L.LogInfo($"VisitAPI: story spawn {e.Id}: variable {v} = {value} ({why}).");
        }
        catch (Exception ex) { Warn("flag " + e.Id, $"story spawn {e.Id}: could not set variable {v} to {value}: {ex.GetBaseException().Message}"); }
        return true;
    }

    static bool Walkable(Vector3 at) => NavMesh.SamplePosition(at, out _, 1f, NavMesh.AllAreas);

    /// 放开：收手、不再跳过贴网格、在脚下补好的地图上把原生 Mover 对齐（TrailNav.Put）、起身、装回大脑（EscortFollow 接手时要「大脑在跑」，它自己再摘）。
    /// ⚠️ 脚下没补成就不对齐：原生自己贴网格，可能把它传到下面去
    static void Release(Perched p)
    {
        EscortCombat.Unperch(p.Bot);
        EscortHop.Unhold(p.Bot);
        try
        {
            p.Aimer?.CurrentAiming?.LoseTarget();
            if (NavMesh.SamplePosition(p.Bot.Position, out var under, 1f, NavMesh.AllAreas) && TrailNav.Put(p.Bot, under.position) is { } err)
                Warn("relink", $"story spawn {p.E.Id}: {p.Name} could not be lined up with the patched ground under her: {err}");
            p.Mover.DoProne(false);
        }
        catch (Exception e) { Warn("release", $"story spawn {p.E.Id}: {p.Name} could not get up cleanly: {e.GetBaseException().Message}"); }
        if (p.Agent == null) return;
        try
        {
            p.Ctrl._listToDel.Remove(p.Agent);
            p.Ctrl._listAgents.Add(p.Agent);   // 运行名单是 HashSet，已经在里面也不会加第二份
        }
        catch (Exception e) { Warn("thaw", $"story spawn {p.E.Id}: {p.Name} could not get her own AI back: {e.GetBaseException().Message}"); }
        p.Agent = null;
        p.Ctrl = null;
    }

    /// 死了 / 停局：只清记号（打枪那份、跳过表），不碰兵（死了的大脑由原生销毁）
    static void Drop(Perched p, string why)
    {
        EscortCombat.Unperch(p.Bot);
        EscortHop.Unhold(p.Bot);
        Plugin.L.LogInfo($"VisitAPI: story spawn {p.E.Id}: stops keeping {p.Name} at her spot ({why}).");
    }

    // ───────────────────────── 小工具 ─────────────────────────

    static void Warn(string key, string message) => Shared.WarnOnce("StoryPerch." + key, message);
}
