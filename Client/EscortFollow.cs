using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.AI;
using static VisitAPI.Client.Shared;   // Alive：兵 / 玩家活着没

namespace VisitAPI.Client;

/// AI 队友（同伴）：摘下原生大脑，由插件每 0.1 秒带着走（沿脚印跟、站位 / 警戒、开门、卡住重算路、掉队传送、打针换弹）；EscortRaid 激活后交进来（Add）。
/// 打架由 EscortCombat 每帧瞄准开枪；只有躲雷、修枪、「冲」到跟前才把大脑装回去交给原生。命令（EscortCommands → Command）：跟随 / 原地待命 / 集合 / 冲；带路见 EscortLead.cs（同一个类的另一半）。
/// ⚠️ 不用原生跟随（BotFollower.SetToFollow）：原生大脑的 Pmc 层（优先级 60）只要记着一个敌人（哪怕 190 米外、从没看见）就找掩体，跟随层（优先级 2）轮不到，玩家一走就落后 15～40 米。
static partial class EscortFollow
{
    /// 玩家下的命令（语音轮盘，EscortCommands）
    public enum Order { Follow, Hold, Regroup, Push }

    sealed class Mate
    {
        public BotOwner Bot;
        public string Name;
        /// 阵型位次（到的先后）
        public int Slot;
        /// 已经把玩家设成原生队长
        public bool Bound;
        /// 跟着走时摘下来的大脑；null = 原生在管
        public AICoreAgentBase Agent;
        public AICoreController Controller;
        /// 交给原生在打 / 牵绳回收中；Why = 这一次交给原生的原因
        public bool Fighting, Returning;
        public string Why;
        /// Goal = 最后一次给的路的终点；RouteHeading = 给路线时玩家前进的方向（拐弯了就换路线）；HoldAt = 原地待命时守的点（下令那一刻站的地方；之后才入队的是入队那一刻）
        public Vector3 Goal, Anchor, LastPos, RouteHeading, HoldAt;
        /// Squeezed = 窄处（路线偏不出去），排成一列；Chasing = 接不上脚印，原生找路在追
        public bool Parked, PathOk = true, DoorBlocksRun, SprintWant, SprintAsked, Squeezed, Chasing;
        public int StuckTries;
        public float LastPathAt = -10f, MovedAt, FarSince, NextRescue, NextLook, DoorSince, SprintAskedAt = -10f;
        /// 从什么时候起算不出走到玩家那里的路（0 = 走得到），下一次算的时刻
        public float UnreachableSince, NextReach;
        /// 路线停在玩家跳下 / 翻上去的断口前（EscortTrail.Hop）；正在走的话走到什么时候为止
        public EscortTrail.Hop? Hop;
        /// HopNativeTried = 试过用原生动作跳 / 翻（EscortHop）；HopTried = 试过走下去 / 绕过去
        public bool HopTried, HopNativeTried;
        public float HopWalkUntil;
        /// 交给原生打的理由没了以后，打到这个时刻才收回来；枪从什么时候起一直是坏的（0 = 好的，见 JamFix）
        public float FightUntil, JamSince;
        public float NextCare, AidAt, StimAt, SurgeryAt, ReloadAt;
        /// 上一次改速度档的时刻；冲刺开 / 关的时刻
        public float PaceAt = -10f, SprintSince = -10f;
        /// 上一条路线说了「窄 / 不窄」和现在不一样（再来一条一样的才切）
        public bool SqueezeFlip;
        /// 带路的同伴：走到路线第几个点了、在不在等玩家（null = 普通跟随，见 EscortLead.cs）
        public LeadState Lead;
    }

    const float TickEvery = 0.1f;
    const float ProgressEvery = 10f;
    /// 边走边打时速度最多这么多档（不冲刺）；躲在掩体后 / 原地挨打时蹲到多低（1 = 站直）
    const float FightSpeed = 0.7f, CoverPose = 0.5f;
    /// 牵绳：离玩家这么远（米）先回来，回到这么近才算回来
    const float Leash = 45f, LeashDone = 20f;
    /// 背后的正方形（按到的先后）：左前排、右前排、左后排、右后排——左右偏 Side 米、沿脚印往后 Row 米；
    /// 窄处偏不出去就踩着脚印排成一列，往后 Column 米
    static readonly float[] Side = { -1.5f, 1.5f, -1.5f, 1.5f };
    static readonly float[] Row = { 3f, 3f, 6f, 6f };
    static readonly float[] Column = { 2.5f, 4.5f, 6.5f, 8.5f };
    /// 警戒的正方形四个角（以玩家为中心，x 右、y 前）：先占背后两个角，再占前面两个角
    static readonly Vector2[] Corners = { new(-2.5f, -2.5f), new(2.5f, -2.5f), new(-2.5f, 2.5f), new(2.5f, 2.5f) };
    /// 玩家站着不动这么多秒进警戒
    const float AlertAfter = 6f;
    /// 路线：顺着玩家前进的方向往前接 RouteAhead 米；剩不到 RouteLeft 米（冲刺时 RouteLeftSprint）、玩家拐了 RouteTurn 度、或 RouteEvery 秒没换才给新路线；
    /// 玩家拐弯换路线要离上一次 RouteMin 秒以上（换得越少越顺）
    const float RouteAhead = 6f, RouteLeft = 3f, RouteLeftSprint = 5f, RouteTurn = 35f, RouteEvery = 3f, RouteMin = 1f;
    /// 到位就停；停下以后目标挪出这么远（米）才重新走
    const float Arrive = 1.2f, Leave = 3f;
    /// 冲：多少秒后自动恢复跟随、只冲多少秒内亲眼看见过的敌人、冲到多近（米）交给原生打
    const float PushFor = 20f, PushSeen = 20f, PushClose = 12f;
    /// 冲：已经交给原生在打的，离目标这么远（米）才收回来（回差）
    const float PushOut = 25f;
    /// 「冲」到跟前交给原生打，理由没了以后再打这么多秒才收回来；躲雷 / 修枪完了再等这么多秒（免得来回切）；
    /// 枪坏了交给原生修，修这么久（秒）还没好就不等了（接着跟）
    const float FightLinger = 8f, DangerLinger = 2f, JamGiveUp = 30f;
    /// 集合：有人跑到玩家这么近（米），全队恢复跟随
    const float RegroupWithin = 3f;
    /// 冲刺的滞回（落在自己位置后面几米开 / 几米关）：玩家站着时 14 / 7；玩家在走时落后 8 米才冲、3 米内收；
    /// 玩家在冲刺时也跟着冲（超前自己位置不到 0.5 米就冲，超前 2 米才收）：兵全速走和玩家走路差不多快，玩家一跑不冲刺就一路被拉开
    const float SprintOn = 14f, SprintOff = 7f, WalkSprintOn = 8f, WalkSprintOff = 3f, RunSprintOn = -0.5f, RunSprintOff = -2f;
    /// 冲刺开 / 关都至少维持这么多秒（不然来回切，每次起冲刺原生还要先转身才迈步 = 一顿一顿）；超前自己位置比「收」再多这么多米（快撞上玩家了）就不等，马上收
    const float SprintHold = 1.5f, SprintOvershoot = 1.5f;
    /// 步速：玩家速度按近 1 秒平均；离自己位置 ±1 米内只跟玩家同速、不追不让；速度档最多 0.5 秒改一次、一次最多变 0.2、差不到 0.1 不改（改得勤会一顿一顿）
    const float OwnerSpeedSmooth = 1f, PaceDeadband = 1f, PaceEvery = 0.5f, PaceStep = 0.2f, PaceMin = 0.1f;
    /// 兵全速走（档 1、不冲刺）每秒多少米
    const float WalkFull = 3f;
    /// 走着却这么久（秒）没挪窝算卡住
    const float StuckAfter = 2.5f;
    /// 掉队兜底：离玩家 25 米外才管；60 米外追 10 秒追不上直接传送
    const float RescueFrom = 25f, LostFrom = 60f;
    /// StuckTries 的「掉队兜底接管」值：离玩家 25 米外的卡住只归 Rescue 管，不和 Stuck 两边每帧互相打架
    const int RescueStuck = 2;
    /// 整条路不通时多久（秒）再发一次：不通的路原生要费劲找最近处，几只一起每秒发会很卡
    const float NoPathRetry = 2f;
    /// 玩家站在 AI 走不到的地方（2 米内没有导航网格）时，往多远（米）找离他最近的导航网格点让队友去那里等
    const float NearestFrom = 30f;
    /// 25 米外连续这么久（秒）算不出走到玩家那里的路，就当卡住，能传就传
    const float UnreachAfter = 10f;
    /// 断口：走到断口前这么近（米）才过；往下 0.3～1.5 米先试着走下去；过去以后离落脚点这么近算过去了；玩家离落脚点这么近不挪（会叠在他身上）
    const float HopNear = 2f, HopStepMin = 0.3f, HopWalkDrop = 1.5f, HopDone = 1.2f, HopClear = 1.5f;
    /// 过断口时走路的速度档（0.7 档约 2.1 米/秒，按它给时间）
    const float HopSpeed = 0.7f;

    static readonly List<Mate> mates = new();
    static Player owner;
    static float nextTick, nextProgress;
    /// 玩家在不在走、走多快（0.25 秒看一眼，挪了 0.3 米以上算在走）；ownerSpeed = 近 1 秒的平均速度；ownerSprintAt = 最后一次看见他在冲刺
    static Vector3 ownerLast;
    static float ownerSampledAt, ownerMovedAt = -10f, ownerSpeed, ownerSprintAt = -10f;
    /// 阵型朝向：前进方向（走出 1.5 米才更新）；站着朝一个方向看稳 2 秒、和阵型差出 60° 以上才转过去
    static bool headingSet;
    static Vector3 headingAnchor, headingDir, facingDir;
    static float facingSince = -1f;
    /// 警戒：玩家从什么时候起站着不动（-1 = 在走）、进没进警戒、正方形以哪个方向为前（进警戒那一刻玩家看的方向）
    static float stillSince = -1f;
    static bool alert;
    static Vector3 alertForward = Vector3.forward;
    /// 当前命令；冲到什么时候为止
    static Order order;
    static float pushUntil;
    /// 玩家脚下贴到导航网格上的点（0.5 秒更新一次）；玩家站在 AI 走不到的地方时是离他最近的导航网格点（ownerOnMesh = false），找不到是 null
    static Vector3? ownerOrigin;
    static bool ownerOnMesh;
    static float ownerOriginAt;
    static readonly NavMeshPath reachPath = new();

    /// 这一局有活着的队友在插件手里（EscortCommands 先看这个，没有就不管玩家说了什么）
    public static bool HasMates => mates.Count > 0;

    /// 队友激活时调（EscortRaid）：slot = 到的先后。原地待命时入队的守在入队那一刻站的地方
    public static void Add(BotOwner bot, Player player, int slot)
    {
        if (bot == null || player == null) return;
        owner = player;
        mates.Add(new Mate { Bot = bot, Name = bot.Profile?.Info?.Nickname ?? "?", Slot = slot, LastPos = bot.Position, HoldAt = bot.Position, MovedAt = Time.time });
        nextProgress = Time.time + ProgressEvery;
    }

    /// 出图 / 进新的一局 / 玩家倒了：摘下来的大脑装回去（出图时兵多半在销毁，装不回去也不要紧）。
    /// release = false：战局在收尾、兵正被原生销毁，不再碰兵（不收冲刺、不装大脑，见 RaidEnding）
    public static void Clear(bool release = true)
    {
        EscortCombat.Clear(release);   // 先收枪（松扳机、丢瞄准），再装大脑
        if (release) foreach (var m in mates) Release(m);
        mates.Clear();
        EscortTrail.Clear();
        EscortHop.Clear();
        owner = null;
        headingSet = false;
        facingSince = stillSince = -1f;
        alert = false;
        order = Order.Follow;
        ownerMovedAt = ownerSprintAt = -10f;
        ownerSampledAt = ownerSpeed = 0f;
        ownerOrigin = null;
        ownerOnMesh = false;
        ownerOriginAt = 0f;
    }

    /// 挂在 onBeforeRender 上的回调，留到进程结束（别让它被回收）
    static UnityEngine.Events.UnityAction keepFrame;

    /// 挂上了每帧「画面快画出来时」的回调（Hook）；挂上了 RaidWatcher.Update 就不再调 Tick
    public static bool Hooked { get; private set; }

    /// 插件加载时调：跟随挂在 Application.onBeforeRender（每帧画面快画出来时）推；挂不上才由 RaidWatcher.Update 推。
    /// ⚠️ 在 Update（每帧开头）里给路兵几乎次次刹一下，在 onBeforeRender 里给的不会
    public static void Hook()
    {
        try
        {
            keepFrame = DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction>(new Action(OnFrame));
            Application.add_onBeforeRender(keepFrame);
            Hooked = true;
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not hook the AI teammate follow into the render loop; using Update: " + e.GetBaseException().Message); }
    }

    static void OnFrame()
    {
        try { Tick(); }
        catch (Exception e) { Warn("frame", "AI teammate follow tick failed: " + e.GetBaseException().Message); }
    }

    /// 每帧调（onBeforeRender，挂不上时 RaidWatcher.Update）；这里 0.1 秒推一次。没有队友时直接返回
    public static void Tick()
    {
        EscortHop.Frame();   // 原生跳 / 翻要每帧推（往前走那一下是每帧的输入）
        EscortCombat.Frame(owner);   // 瞄准开枪要每帧推（瞄准进度每次只加一帧）
        StoryPerch.Frame();   // 排在 EscortCombat 后面：趴着的同伴在还手就不抢瞄准
        if (mates.Count == 0 || Time.time < nextTick) return;
        nextTick = Time.time + TickEvery;
        if (RaidEnding())
        {
            Plugin.L.LogInfo("VisitAPI: AI teammates: the raid is ending; leaving them to the game.");
            Clear(release: false);
            return;
        }
        mates.RemoveAll(m => !Alive(m.Bot));   // 死了的兵大脑由原生销毁，不用装回去
        if (mates.Count == 0) return;
        if (!Room.Here(owner))
        {
            if (EscortRaid.NextOwner()) { NewOwner(EscortRaid.Owner); return; }
            Plugin.L.LogInfo("VisitAPI: AI teammates: the player is down; they use their own AI from now on.");
            Clear();
            return;
        }
        SampleOwner();
        UpdateOrigin();
        var heading = Heading();
        var grounded = Grounded(owner);
        EscortTrail.Record(owner.Position, grounded);
        TrailNav.Track(owner);   // 玩家走到 AI 地图外，沿他的路现场补地图
        if (order == Order.Push && Time.time > pushUntil) SetOrder(Order.Follow, $"the push order is over after {PushFor:0} s");
        UpdateAlert();
        foreach (var m in mates) Step(m, heading);
        mates.RemoveAll(HandOff);   // 带路走到终点的交给 StoryPerch 就地蹲守（循环里不能删，放到这里）
        Progress();
    }

    /// 联机：换个人跟。上一个人的脚印、朝向、快慢全作废，从新的人现在站的地方重新算；原生的队长也要重认（Bind）
    static void NewOwner(Player next)
    {
        owner = next;
        EscortTrail.Clear();
        headingSet = alert = ownerOnMesh = false;
        facingSince = stillSince = -1f;
        ownerMovedAt = ownerSprintAt = -10f;
        ownerSampledAt = ownerSpeed = ownerOriginAt = 0f;
        ownerOrigin = null;
        order = Order.Follow;
        foreach (var m in mates)
        {
            m.Bound = m.Returning = false;
            m.Hop = null;
            m.LastPathAt = -10f;
            m.FarSince = m.UnreachableSince = 0f;
            if (m.Parked) Unpark(m);
        }
    }

    /// 战局在收尾（撤离 / 结束）：原生正在销毁兵，这时再推会读到空。游戏没了也算。读不到状态当没在收尾（出错由 Step 自己兜）
    static bool RaidEnding()
    {
        try { return !Singleton<AbstractGame>.Instantiated || Singleton<AbstractGame>.Instance.Status is GameStatus.Stopping or GameStatus.Stopped; }
        catch { return false; }
    }

    /// 推一只：认玩家当队长 → 躲雷 / 冲到跟前就交给原生 → 不然接管（EscortCombat 归插件打、顾自己、按命令走、跟随时挨打往玩家身边的掩体靠、掉队兜底）
    static void Step(Mate m, Vector3 heading)
    {
        try
        {
            Bind(m);
            Moved(m);
            var hop = NativeHop(m);   // 正在原生跳 / 翻，这一拍什么都不管（别半空中交给原生、别被传送）
            var native = !hop && ShouldFight(m);
            EscortCombat.Arm(m.Bot, m.Name, NoShoot(m, hop, native));
            if (hop) return;
            if (native) { Yield(m); return; }
            if (!TakeOver(m)) return;
            // 玩家正对着它按 F 说话：站住，看着玩家、放低枪由 NpcTalk 管；遇敌 NpcTalk 自己收尾，下一拍接着打
            if (NpcTalk.IsWith(m.Bot)) { Park(m); return; }
            SelfCare(m);
            if (InSurgery(m.Bot)) { Park(m); m.Bot.SetPose(0.6f); return; }   // 手术包要站定（蹲着做）
            if (m.Lead != null) { LeadStep(m); return; }   // 带路：沿路线走在前面，不听命令、不躲到玩家身边、不掉队传送
            if (Covering(m)) return;   // 跟随时挨打往玩家身边的掩体靠
            if (order == Order.Hold) { Hold(m); return; }
            if (order == Order.Regroup) Regroup(m);
            // 冲向目标时不兜底（Charge 有目标只冲、不 Rescue；没目标才回到跟随 + 兜底）
            else if (order == Order.Push && Push(m)) return;
            else Follow(m, heading);
            Rescue(m);
        }
        catch (Exception e) { Warn("step", $"AI teammate {m.Name} follow step failed, it may stop following: " + e.GetBaseException().Message); }
    }

    /// 跟随：路线停在断口前、人也走到了断口跟前就先过断口；不然玩家在走就跟着脚印走，站着就站位 / 警戒
    static void Follow(Mate m, Vector3 heading)
    {
        if (m.Hop.HasValue && Hopping(m)) return;
        if (OwnerMoving) Walk(m, heading);
        else Stand(m, heading);
    }

    // ───────────────────────── 命令 ─────────────────────────

    /// 玩家下令（EscortCommands）：返回听令的活着的队友数（0 = 没人，不提示）；原地待命每人记下这一刻站的地方，冲 20 秒后自动恢复跟随，正在带路的不听令
    public static int Command(Order o, string phrase)
    {
        var n = 0;
        foreach (var m in mates)
        {
            if (!Alive(m.Bot) || Leading(m)) continue;
            n++;
            m.HoldAt = m.Bot.Position;
            m.Returning = false;
            if (m.Parked) Unpark(m);
            m.LastPathAt = -10f;
        }
        if (n == 0) return 0;
        if (o == Order.Push) pushUntil = Time.time + PushFor;
        SetOrder(o, $"the player said {phrase}");
        return n;
    }

    /// 正在带路（还没带完）：只走路线，不听语音命令
    static bool Leading(Mate m) => m.Lead != null && !m.Lead.Finished;

    static void SetOrder(Order o, string why)
    {
        order = o;
        if (o != Order.Follow) alert = false;
        Plugin.L.LogInfo($"VisitAPI: AI teammates: order {o} ({why}).");
    }

    // ───────────────────────── 谁在管：插件带着走 / 原生打 ─────────────────────────

    /// 大脑激活以后把玩家设成原生的队长（这样交给原生打时它找掩体会挑玩家附近的）。
    /// ⚠️ 要等大脑激活：原生激活时会自己在组里找队长（BotFollower.TryFindBoss），在那之前设了会被盖掉
    static void Bind(Mate m)
    {
        if (m.Bound || m.Bot.Brain?.Agent == null) return;
        m.Bound = true;
        try { m.Bot.BotFollower?.SetToFollow(owner.AIData.AIBossPlayer, m.Slot, true); }
        catch (Exception e) { Warn("bind", "could not make the player the AI teammates' leader; in fights they keep to their own group leader: " + e.GetBaseException().Message); }
        SyncCore(m);
    }

    /// 把队友记的连通区（原生 StartCorePoint）换成它脚下这一块（AreaCore）；大脑激活时、交给原生之前、传送以后各调一次。
    /// ⚠️ 原生算路只在这一块里算，要求「必须有路」又算不出时会把兵传回这一块最近的点：记着一小块孤立的区，一交给原生打人就被弹走
    static void SyncCore(Mate m)
    {
        try
        {
            var bot = m.Bot;
            var here = AreaCore(bot.Position);
            var was = bot.StartCorePoint;
            if (here == null || was != null && was.Id == here.Id) return;
            bot._StartCorePoint_k__BackingField = here;
            if (was == null || was.ConnectionGroupId != here.ConnectionGroupId)
                Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name}: connection area {(was == null ? "none" : was.ConnectionGroupId.ToString())} -> {here.ConnectionGroupId} (core point #{here.Id}).");
        }
        catch (Exception e) { Warn("core", "could not update an AI teammate's connection area: " + e.GetBaseException().Message.Split('\n')[0]); }
    }

    /// 一个位置属于哪块连通区：离它最近的掩体点（原生 BotsController.CoversData，几米一个）记着的连通点（CorePointInGame）；取不到返回 null。
    /// ⚠️ 不能直接取最近的连通点（AICorePointHolder.GetClosest）：连通点几十米才一个，最近的常在墙那边的另一块，改过去后一交火就被原生弹走 20～48 米
    internal static AICorePoint AreaCore(Vector3 pos)
    {
        var covers = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance?.BotsController?.CoversData : null;
        return covers?.GetClosest(pos)?.CorePointInGame;
    }

    /// 该不该把大脑装回去交给原生（原因记进 m.Why）：只有躲雷、枪卡壳（JamFix）、「冲」到敌人 12 米内才交，看见敌人 / 挨打不交（插件边跟边打）；顺带牵绳（KeepClose，原地待命和带路的不牵）
    static bool ShouldFight(Mate m)
    {
        var bot = m.Bot;
        if (order == Order.Push && m.Lead == null && PushPoint(m, out var at)) return Linger(m, PushedIn(m, at), FightLinger);
        m.Why = Danger(bot) ? "grenade nearby" : JamFix(m) ? "weapon malfunction" : null;
        if (order != Order.Hold && m.Lead == null) KeepClose(m, bot.Memory?.IsUnderFire == true);
        return Linger(m, m.Why != null, DangerLinger);
    }

    /// 枪卡壳 / 坏了：交给原生修（原生只在 MalfunctionLayer 的修理节点里调 Malfunctions.Update，大脑摘着没人修）；修了 30 秒还没好就不等了。
    /// ⚠️ 看枪本身的故障状态（MalfunctionType），不看 HaveMalfunction（修好以后那个记号可能一直留着，交出去就收不回来）
    static bool JamFix(Mate m)
    {
        if (!Jammed(m.Bot)) { m.JamSince = 0f; return false; }
        if (m.JamSince <= 0f) m.JamSince = Time.time;
        return Time.time - m.JamSince < JamGiveUp;
    }

    static bool Jammed(BotOwner bot)
    {
        try { return bot.WeaponManager?.Malfunctions?.MalfunctionType() is Weapon.EMalfunctionState s && s != Weapon.EMalfunctionState.None; }
        catch { return false; }
    }

    /// 牵绳：离玩家 45 米外先回来（被压制除外），回到 20 米内才算回来。往回赶的路上开不开枪见 NoShoot
    static void KeepClose(Mate m, bool underFire)
    {
        var far = Far(m.Bot);
        if (m.Returning)
        {
            if (far < LeashDone) m.Returning = false;
            return;
        }
        if (far <= Leash || underFire) return;
        m.Returning = true;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name} is {far:0} m from the player; coming back.");
    }

    /// 交给原生以后别马上收回来：交给原生的理由（冲到跟前、躲雷）没了以后再等 keep 秒，这期间又有理由就接着算。
    /// ⚠️ 来回切会让大脑每次摘 / 装，瞄准、开火都从头来（栓动枪最吃亏）
    static bool Linger(Mate m, bool fight, float keep)
    {
        if (fight) { m.FightUntil = Time.time + keep; return true; }
        if (!m.Fighting || Time.time >= m.FightUntil) return false;
        m.Why = "a moment longer";
        return true;
    }

    /// 这一拍归不归插件打（null = 归，EscortCombat 每帧替它瞄准开枪）；不归回原因（日志用）：跳翻中、交给原生了、大脑没摘、在说话、在手术、正往敌人冲（冲刺开不了枪）、45 米外往回赶（90 米内被压制才还手）
    static string NoShoot(Mate m, bool hop, bool native)
    {
        if (hop) return "crossing the player's jump";
        if (native) return "handed to its own AI: " + m.Why;
        if (m.Agent == null) return "its own AI is running";
        if (NpcTalk.IsWith(m.Bot)) return "talking with the player";
        if (InSurgery(m.Bot)) return "in surgery";
        if (order == Order.Push && m.Lead == null && PushPoint(m, out _)) return "charging";
        var hitBack = m.Bot.Memory?.IsUnderFire == true && Far(m.Bot) <= 2f * Leash;
        return m.Returning && !hitBack ? "coming back to the player" : null;
    }

    /// 附近有雷要躲（原生 AvoidDanger 层的判断，交给它去躲）
    static bool Danger(BotOwner bot)
    {
        try { return bot.BewareGrenade?.ShallRunAway() == true; }
        catch { return false; }
    }

    /// 交给原生：收冲刺、大脑装回去（每次交出去记一条原因）
    static void Yield(Mate m)
    {
        if (m.Agent == null) { m.Fighting = true; return; }   // 原生本来就在管（刚到、大脑还没摘过）
        SyncCore(m);   // 原生打的时候要在他脚下这块连通区里算路，不然算不出就把人弹走
        Release(m);
        m.Fighting = true;
        m.Parked = false;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name} hands over to its own AI ({m.Why}), {Far(m.Bot):0} m from the player.");
    }

    /// 接管：把大脑摘下来（大脑还没激活就等下一次，返回 false），起身、站直、收冲刺。
    /// ⚠️ 要清掉上一层留下的「在门边」记号 DoorOpener.NearDoor：只有原生走路节点会刷新它，留着的话原生每帧把速度压一半
    static bool TakeOver(Mate m)
    {
        if (m.Agent != null) return true;
        if (!Detach(m)) return false;
        if (m.Fighting) Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name} is back to following, {Far(m.Bot):0} m from the player.");
        m.Fighting = false;
        var bot = m.Bot;
        try
        {
            bot.Sprint(false);
            bot.BotLay?.GetUp(true);
            bot.SetPose(1f);
            if (bot.DoorOpener != null) bot.DoorOpener.NearDoor = false;
        }
        catch (Exception e) { Warn("takeover", "an AI teammate could not get ready to follow: " + e.GetBaseException().Message); }
        m.SprintWant = m.Parked = false;
        m.PathOk = true;
        m.LastPathAt = -10f;
        m.StuckTries = 0;
        m.FarSince = m.DoorSince = 0f;
        m.LastPos = bot.Position;
        m.MovedAt = Time.time;
        return true;
    }

    /// 摘大脑（同 StoryRush.Detach）：从 AICoreController 的运行名单里直接拿掉，它自己的层就不会每帧抹掉我们的走路指令。
    /// 视觉、记忆、走路、开门在 BotOwner.UpdateManual 里，摘了照样跑，所以「看见敌人」照样判得出来
    static bool Detach(Mate m)
    {
        var agent = m.Bot.Brain?.Agent;
        var ctrl = agent?._aiCoreController;
        if (agent == null || ctrl == null) return false;
        ctrl._listAgents.Remove(agent);
        m.Agent = agent;
        m.Controller = ctrl;
        return true;
    }

    /// 装回去：先从待删单里去掉，再加回运行名单。
    /// ⚠️ 不能用 RemoveNodeController / AddNodeController：待删单从不清空，装不回去（见 StoryRush）；已经在运行名单里的不再加，免得成了两份
    static void Attach(Mate m)
    {
        if (m.Agent == null) return;
        try
        {
            m.Controller._listToDel.Remove(m.Agent);
            if (!m.Controller._listAgents.Contains(m.Agent)) m.Controller._listAgents.Add(m.Agent);
        }
        catch (Exception e) { Warn("attach", "could not give an AI teammate its own AI back: " + e.GetBaseException().Message); }
        m.Agent = null;
        m.Controller = null;
    }

    /// 收冲刺、大脑装回去
    static void Release(Mate m)
    {
        try { Sprint(m, false); }
        catch { }
        Attach(m);
    }

    // ───────────────────────── 玩家在走：跟着脚印 ─────────────────────────

    /// 玩家在走：沿玩家的脚印走（EscortTrail.Route，正方形站位左右偏开，步速按 Distance 对齐自己那一排）；离脚印 4 米外交给 Chase 让原生找路追
    static void Walk(Mate m, Vector3 heading)
    {
        if (m.Parked) Unpark(m);
        if (PassingDoor(m)) return;
        var at = EscortTrail.Nearest(m.Bot.Position);
        if (at < 0) { Chase(m, heading); return; }
        m.Chasing = false;
        if (NeedRoute(m, heading)) GiveRoute(m, heading);
        if (Stuck(m, m.Goal)) return;
        var behind = Mathf.Min(EscortTrail.Along(at, owner.Position), Far(m.Bot) * 1.5f);
        Pace(m, behind - Distance(m), m.Goal);
    }

    /// 自己那一排沿脚印离玩家多远：正方形前排 3 米、后排 6 米；窄处、冲刺时（踩着脚印线跑）排成一列 2.5 / 4.5 / 6.5 / 8.5 米
    static float Distance(Mate m)
    {
        var i = Mathf.Clamp(m.Slot, 0, Row.Length - 1);
        return m.Squeezed || m.SprintWant ? Column[i] : Row[i];
    }

    /// 并排 / 排一列：连着两条路线都这么说才切，不然几秒一翻，人跟着左右摆、快慢变
    static void Squeeze(Mate m, bool squeezed)
    {
        if (squeezed == m.Squeezed) { m.SqueezeFlip = false; return; }
        if (!m.SqueezeFlip) { m.SqueezeFlip = true; return; }
        m.Squeezed = squeezed;
        m.SqueezeFlip = false;
    }

    /// 要不要给新路线（两次之间至少 0.5 秒）：原生那条路没了、3 秒没换、快走到头，或玩家拐弯 35° 以上（离上一次 1 秒以上）才换。
    /// ⚠️ 换得越少越顺：原生每换一次路兵就刹一下；「快走到头」压到 1 秒的话，冲刺时先跑到头、停一下再起步，约 1 秒顿一次
    static bool NeedRoute(Mate m, Vector3 heading)
    {
        var since = Time.time - m.LastPathAt;
        if (since < 0.5f) return false;
        if (!m.Bot.Mover.HasPathAndNoComplete || since > RouteEvery) return true;
        if (Flat(m.Goal - m.Bot.Position).magnitude < (m.SprintWant ? RouteLeftSprint : RouteLeft)) return true;
        return since >= RouteMin && Vector3.Angle(heading, m.RouteHeading) > RouteTurn;
    }

    /// 给新路线（原生 Mover.GoToByWay），给之前关掉「快到终点减速」（终点在玩家前面不该减速；这个开关只有 GoToPoint 会设）；接不上脚印就不给，由 Chase 接手。
    /// ⚠️ 冲刺时不往旁边偏、就踩着脚印线跑，也不改「并排 / 一列」：偏开的路线折来折去，冲刺转不过弯，一帧被原生拽回 0.1～0.7 米
    static void GiveRoute(Mate m, Vector3 heading)
    {
        m.LastPathAt = Time.time;
        m.RouteHeading = heading;
        var side = m.SprintWant ? 0f : Side[Mathf.Clamp(m.Slot, 0, Side.Length - 1)];
        var route = EscortTrail.Route(m.Bot.Position, Ahead(heading), side);
        if (route == null || route.Length == 0) return;
        SetHop(m, EscortTrail.LastHop);
        if (side != 0f) Squeeze(m, EscortTrail.LastSqueezed);
        m.Goal = route[route.Length - 1];
        var way = new Il2CppStructArray<Vector3>(route.Length);
        for (var i = 0; i < route.Length; i++) way[i] = route[i];
        try { m.Bot.Mover.ActualPathFinder._SlowAtTheEnd_k__BackingField = false; }
        catch (Exception e) { Warn("slow-end", "could not turn off slowing at the end of an AI teammate's route: " + e.GetBaseException().Message); }
        try
        {
            m.Bot.Mover.GoToByWay(way, 0.8f);
            m.PathOk = true;
        }
        catch (Exception e)
        {
            m.PathOk = false;
            Warn("route", $"AI teammate {m.Name} could not take its route along the player's footprints: " + e.GetBaseException().Message.Split('\n')[0]);
        }
    }

    /// 玩家前面 6 米（顺着他前进的方向，被挡就到挡住处）；玩家不在导航网格上就不往前接
    static Vector3? Ahead(Vector3 heading)
    {
        if (!NavMesh.SamplePosition(owner.Position, out var at, 1.5f, NavMesh.AllAreas)) return null;
        var to = at.position + heading * RouteAhead;
        return !TrailNav.Straight(at.position, to, out var stop) ? stop : OnMesh(to, 1.5f);
    }

    /// 接不上脚印：让原生找路去脚印上自己那一排的位置（脚印不够长就去玩家身后），目标挪了 1 米以上才重算；步速同 Pace
    static void Chase(Mate m, Vector3 heading)
    {
        m.Chasing = true;
        var target = OnMesh(EscortTrail.Back(owner.Position, Distance(m), out var p) ? p : owner.Position - heading * Distance(m), 2f);
        Repave(m, target, 1f, Arrive, null);
        if (Stuck(m, target)) return;
        Pace(m, Flat(target - m.Bot.Position).magnitude, target);
    }

    /// 玩家在走时的步速和冲刺（error = 落在自己位置后面多少米，负 = 超前）：冲刺见 WantSprint，速度档见 PaceTarget、经 Speed 慢慢调；打药换弹时 0.7、不冲，门前不冲。
    /// ⚠️ 冲刺时不给朝向：原生冲刺 + 有路时自己朝当前拐点，给了也被盖掉
    static void Pace(Mate m, float error, Vector3 target)
    {
        var bot = m.Bot;
        var busy = Busy(bot);
        StandUp(bot);
        Sprint(m, !busy && !m.DoorBlocksRun && WantSprint(m, error));
        if (!m.SprintWant) FaceWay(m, target);
        Speed(m, m.SprintWant ? 1f : busy ? 0.7f : PaceTarget(error), m.SprintWant || busy);
    }

    /// 想不想冲刺：玩家在冲刺（0.5 秒内冲过）→ 没超前自己位置 0.5 米就跟着冲、超前 2 米才收；玩家走路 → 落后 8 米才冲、3 米内收。
    /// ⚠️ 开 / 关都至少维持 1.5 秒（不然冲 0.3 秒就收、来回切）；只有快撞上玩家（超前 3.5 米）才不等、马上收
    static bool WantSprint(Mate m, float error)
    {
        var (on, off) = OwnerSprinting ? (RunSprintOn, RunSprintOff) : (WalkSprintOn, WalkSprintOff);
        if (m.SprintWant && error < off - SprintOvershoot) return false;
        var want = m.SprintWant ? error > off : error > on;
        return want != m.SprintWant && Time.time - m.SprintSince < SprintHold ? m.SprintWant : want;
    }

    /// 不冲刺时想要的速度档：玩家近 1 秒的平均速度 / 3.0 + 离自己位置 ±1 米以外的部分每米 0.25 档（落后加、超前减），夹在 0.3～1
    static float PaceTarget(float error)
    {
        var e = Mathf.Abs(error) <= PaceDeadband ? 0f : error - Mathf.Sign(error) * PaceDeadband;
        return Mathf.Clamp(ownerSpeed / WalkFull + 0.25f * e, 0.3f, 1f);
    }

    /// 给速度档：now = 冲刺 / 打药换弹 / 站位这种定了档的，马上给；跟着走的最多 0.5 秒改一次、一次最多变 0.2 档、差不到 0.1 不改；和原生 Mover.MoveSpeed 一样就不发，在打时最多 0.7 档。
    /// ⚠️ 别改成每拍都改：换路线后会一下掉到 0.3 再拉回，一顿一顿
    static void Speed(Mate m, float s, bool now)
    {
        if (EscortCombat.Engaged(m.Bot)) s = Mathf.Min(s, FightSpeed);
        var cur = m.Bot.Mover.MoveSpeed;
        if (!now)
        {
            if (Time.time - m.PaceAt < PaceEvery || Mathf.Abs(s - cur) < PaceMin) return;
            s = cur + Mathf.Clamp(s - cur, -PaceStep, PaceStep);
        }
        s = Mathf.Round(s * 20f) / 20f;
        if (Mathf.Abs(s - cur) < 0.01f) return;
        m.PaceAt = Time.time;
        m.Bot.SetTargetMoveSpeed(s);
    }

    // ───────────────────────── 玩家站着：站位、警戒 ─────────────────────────

    /// 玩家站着：站到背后的正方形上（Behind），看玩家看的方向；玩家站满 6 秒进警戒（Corner），每人朝自己那个角的外侧看。在打就让瞄准自己转身
    static void Stand(Mate m, Vector3 heading)
    {
        m.Chasing = false;
        var (spot, look) = alert ? Corner(m) : Behind(m, heading);
        if (!Approach(m, spot, true) || !m.Parked) return;
        StandUp(m.Bot);
        if (Time.time < m.NextLook || EscortCombat.Engaged(m.Bot)) return;
        m.NextLook = Time.time + 0.5f;
        m.Bot.Steering.LookToDirection(look);
    }

    /// 背后正方形的位子（玩家前进方向坐标：左右 1.5 米、往后 3 / 6 米）；从玩家脚下直线过去被挡，就沿脚印往回排成一列。看的方向 = 玩家看的方向
    static (Vector3 spot, Vector3 look) Behind(Mate m, Vector3 heading)
    {
        if (!ownerOnMesh || ownerOrigin == null) return WaitNear(m);
        var i = Mathf.Clamp(m.Slot, 0, Side.Length - 1);
        var origin = ownerOrigin.Value;
        var spot = origin + Vector3.Cross(Vector3.up, heading) * Side[i] - heading * Row[i];
        // 「直线走不走得过去」用 TrailNav.Straight：补出来的路上也跨得过块与块之间的缝
        if (!TrailNav.Straight(origin, spot))
        {
            var col = origin - heading * Column[i];
            spot = EscortTrail.Back(owner.Position, Column[i], out var p) ? p : !TrailNav.Straight(origin, col, out var stop) ? stop : col;
        }
        var look = Flat(owner.LookDirection);
        return (OnMesh(spot, 1.5f), look.sqrMagnitude > 0.01f ? look.normalized : heading);
    }

    /// 警戒：以玩家为中心的正方形四个角（进警戒那一刻玩家看的方向为前，左右前后各 2.5 米），先占背后两个角；被挡就停在挡住处。朝外看
    static (Vector3 spot, Vector3 look) Corner(Mate m)
    {
        if (!ownerOnMesh || ownerOrigin == null) return WaitNear(m);
        var c = Corners[Mathf.Clamp(m.Slot, 0, Corners.Length - 1)];
        var origin = ownerOrigin.Value;
        var spot = origin + Vector3.Cross(Vector3.up, alertForward) * c.x + alertForward * c.y;
        if (!TrailNav.Straight(origin, spot, out var stop)) spot = stop;
        var outward = Flat(spot - origin);
        return (OnMesh(spot, 1.5f), outward.sqrMagnitude > 0.01f ? outward.normalized : alertForward);
    }

    /// 往一个站定的位子走（站位、警戒、原地待命；返回 true = 站定了）：1.2 米内停（位子被别的队友占了 3 米内也算到），站定后位子挪出 3 米才再走；slow = 快到时减速
    static bool Approach(Mate m, Vector3 spot, bool slow)
    {
        var bot = m.Bot;
        if (!Finite(spot)) { Park(m); return true; }   // 只防万一：位子不是有限值就原地等，别朝无穷远空跑
        var d = Flat(spot - bot.Position).magnitude;
        if (m.Parked)
        {
            if (Flat(spot - m.Anchor).magnitude <= Leave) return true;
            Unpark(m);
        }
        if (d <= 3f && Crowded(m, spot, 1.2f) || d <= Arrive) { m.Goal = spot; Park(m); return true; }
        if (PassingDoor(m)) return false;
        Repath(m, spot, slow);
        if (Stuck(m, spot)) return true;
        var busy = Busy(bot);
        FaceWay(m, spot);
        StandUp(bot);
        Sprint(m, !busy && !m.DoorBlocksRun && (m.SprintWant ? d > SprintOff : d > SprintOn));
        Speed(m, m.SprintWant ? 1f : !busy && d > 6f ? 1f : 0.7f, true);
        return false;
    }

    static void Unpark(Mate m)
    {
        m.Parked = false;
        m.StuckTries = 0;
        m.LastPathAt = -10f;
        m.LastPos = m.Bot.Position;
        m.MovedAt = Time.time;
    }

    /// 玩家站满 6 秒进警戒（正方形以那一刻玩家看的方向为前），一走就退出；只在「跟随」命令下
    static void UpdateAlert()
    {
        if (OwnerMoving || order != Order.Follow) { stillSince = -1f; alert = false; return; }
        if (stillSince < 0f) stillSince = Time.time;
        if (alert || Time.time - stillSince < AlertAfter) return;
        alert = true;
        var look = Flat(owner.LookDirection);
        alertForward = look.sqrMagnitude > 0.01f ? look.normalized : headingDir;
        Plugin.L.LogInfo($"VisitAPI: AI teammates: the player has stood still for {AlertAfter:0} s; guarding the corners around the player.");
    }

    // ───────────────────────── 挨打：往玩家身边的掩体靠 ─────────────────────────

    /// 挨打找掩体（只在「跟随」命令下）：EscortCombat.Cover 挑好玩家身边的掩体点就边打边走过去、到了蹲下，挑不到就原地蹲下打；返回 false = 不用躲，照常跟随
    static bool Covering(Mate m)
    {
        var plan = EscortCombat.Cover(m.Bot, owner.Position, order == Order.Follow, out var spot);
        if (plan == EscortCombat.CoverPlan.None) return false;
        m.Chasing = false;
        if (plan == EscortCombat.CoverPlan.Here)
        {
            if (!m.Parked) m.Goal = m.Bot.Position;
            Park(m);
        }
        else
        {
            // 停着的地方不是这个掩体点（站位上 / 上一个点）：重新走过去，不然 Approach 把 3 米内都算「到了」，蹲在掩体旁边的空地上
            if (m.Parked && Flat(spot - m.Anchor).sqrMagnitude > 0.25f) Unpark(m);
            if (!Approach(m, spot, true) || !m.Parked) return true;
            // 停下了却离那个点还远（走不过去，被「卡住」那套停住）：那个点不要了
            if (ShortOf(m, spot)) { EscortCombat.CoverFailed(m.Bot, owner.Position); return true; }
        }
        Crouch(m.Bot);
        return true;
    }

    /// 停在离掩体点 2 米外（3 米内是被别的队友占着的不算）
    static bool ShortOf(Mate m, Vector3 spot)
    {
        var d = Flat(spot - m.Bot.Position).magnitude;
        return d > 2f && !(d <= 3f && Crowded(m, spot, 1.2f));
    }

    /// 蹲下（没蹲到那么低才叫原生 SetPose）
    static void Crouch(BotOwner bot)
    {
        if (bot.Mover.TargetPose > CoverPose + 0.05f) bot.SetPose(CoverPose);
    }

    // ───────────────────────── 命令的走法：原地待命 / 集合 / 冲 ─────────────────────────

    /// 原地待命：回到下令那一刻自己站的地方（1.2 米内停，挪出 3 米才再走），站着时朝听见声音的方向看（原生 LookData.SetLookPointByHearing，0.5 秒一次）
    static void Hold(Mate m)
    {
        m.Chasing = false;
        if (!Approach(m, m.HoldAt, true) || !m.Parked) return;
        StandUp(m.Bot);
        if (Time.time < m.NextLook || EscortCombat.Engaged(m.Bot)) return;   // 在打：瞄准自己转身
        m.NextLook = Time.time + 0.5f;
        try { m.Bot.LookData?.SetLookPointByHearing(); }
        catch (Exception e) { Warn("hear", "AI teammates on hold could not turn toward sounds: " + e.GetBaseException().Message); }
    }

    /// 集合：往玩家身边跑（步速同跟随：离 3 米越远越快，落后够多冲刺），第一个跑到玩家 3 米内全队恢复跟随
    static void Regroup(Mate m)
    {
        m.Chasing = false;
        if (m.Hop.HasValue && Hopping(m)) return;   // 沿脚印赶过来，停在断口前了
        if (m.Parked) Unpark(m);
        var d = Far(m.Bot);
        if (d <= RegroupWithin) { SetOrder(Order.Follow, $"{m.Name} reached the player"); return; }
        if (PassingDoor(m)) return;
        var target = OnMesh(owner.Position, 2f);
        Repave(m, target, 1f, RegroupWithin, false);
        if (Stuck(m, target)) return;
        Pace(m, d - RegroupWithin, target);
    }

    /// 冲：一路冲刺冲向 PushPoint（门前、打药换弹时不冲）、朝目标看，冲到 12 米内由 PushedIn 交给原生打；返回 false = 谁都没有目标，照常跟随
    static bool Push(Mate m)
    {
        if (!PushPoint(m, out var at)) return false;
        m.Chasing = false;
        if (m.Hop.HasValue && Hopping(m)) return true;   // 沿脚印冲过去，停在断口前了
        if (m.Parked) Unpark(m);
        if (PassingDoor(m)) return true;
        Repave(m, at, 4f, PushClose - 2f, false);
        if (Stuck(m, at)) return true;
        var bot = m.Bot;
        Sprint(m, !Busy(bot) && !m.DoorBlocksRun);
        Speed(m, 1f, true);
        FaceWay(m, at);
        StandUp(bot);
        return true;
    }

    /// 冲向哪：自己的敌人 20 秒内亲眼看见过就冲它；没有就借队友的，挑离自己最近的
    static bool PushPoint(Mate m, out Vector3 at)
    {
        if (SeenEnemy(m.Bot, out at)) return true;
        var best = float.MaxValue;
        foreach (var o in mates)
        {
            if (o == m || !Alive(o.Bot) || !SeenEnemy(o.Bot, out var p)) continue;
            var d = (p - m.Bot.Position).sqrMagnitude;
            if (d < best) { best = d; at = p; }
        }
        return best < float.MaxValue;
    }

    /// 兵的敌人 20 秒内亲眼看见过：看得见给它现在的位置，看不见给最后看见的位置（只冲看见过的，不冲从没见过的）
    static bool SeenEnemy(BotOwner bot, out Vector3 at)
    {
        at = default;
        try
        {
            var e = bot.Memory?.GoalEnemy;
            if (e == null || !e.IsVisible && Time.time - e.PersonalLastSeenTime > PushSeen) return false;
            at = e.IsVisible ? e.CurrPosition : e.EnemyLastPosition;
            return at.sqrMagnitude > 0.01f;
        }
        catch { return false; }
    }

    /// 冲的时候什么时候交给原生打：冲到目标 12 米内，或者附近有雷（被压制不停，冲到跟前再说）；不牵绳。
    /// 有回差：冲进 12 米交出去，已经在打的退到 25 米外才收回来，不然原生一挪就来回切
    static bool PushedIn(Mate m, Vector3 at)
    {
        m.Returning = false;
        var limit = m.Fighting ? PushOut : PushClose;
        m.Why = Flat(at - m.Bot.Position).magnitude <= limit ? "pushed in" : Danger(m.Bot) ? "grenade nearby" : null;
        return m.Why != null;
    }

    /// 走的时候朝哪看：朝原生 Mover 正走向的拐点；拐点太近（1 米内）或者在身后（和去目标点的方向相反），就朝目标点。在打的时候不给朝向（瞄准自己转身，给了就抢）。
    /// ⚠️ 不用原生的 Steering.LookToMovingDirection()：每次给新路，兵会往回「弹」几厘米，它让兵回头看一下，整个人刹停 0.2 秒再起步，走一步顿一下；朝向固定就不停
    static void FaceWay(Mate m, Vector3 target)
    {
        if (EscortCombat.Engaged(m.Bot)) return;
        var bot = m.Bot;
        var dir = Flat(target - bot.Position);
        try
        {
            var corner = Flat(bot.Mover.RealDestPoint - bot.Position);
            if (corner.sqrMagnitude > 1f && Vector3.Dot(corner, dir) > 0f) dir = corner;
        }
        catch { }
        if (dir.sqrMagnitude > 0.01f) bot.Steering.LookToDirection(dir.normalized);
    }

    /// 没站直才叫他站起来（不每次都调原生 SetPose）
    static void StandUp(BotOwner bot)
    {
        if (bot.Mover.TargetPose < 0.99f) bot.SetPose(1f);
    }

    /// 喂原生开门器（它只在走路节点里被喂，大脑摘下来就没人喂、门前干等）：附近有关着的门不冲刺；Mover 在 NearDoor 态时由开门器自己发路，不插手；最多当 6 秒「在走」
    static bool PassingDoor(Mate m)
    {
        if (!DoorStep(m)) { m.DoorSince = 0f; return false; }
        if (m.DoorSince <= 0f) m.DoorSince = Time.time;
        if (Time.time - m.DoorSince >= 6f) return false;
        m.MovedAt = Time.time;
        Sprint(m, false);
        return true;
    }

    /// 喂原生开门器一拍、记下门前能不能冲刺；返回 Mover 是不是在门前（NearDoor 态）。出错当没门
    static bool DoorStep(Mate m)
    {
        try
        {
            var opener = m.Bot.DoorOpener;
            var status = opener != null ? opener.UpdateDoorInteractionStatus() : DoorInteractionStatus.CanRun;
            m.DoorBlocksRun = status != DoorInteractionStatus.CanRun;
            return m.Bot.Mover.CurrentState == EBotMoverState.NearDoor;
        }
        catch (Exception e)
        {
            m.DoorBlocksRun = false;
            Warn("door", "door handling failed; AI teammates will not open doors by themselves: " + e.GetBaseException().Message);
            return false;
        }
    }

    /// 追 / 集合 / 冲时要不要重新发路：路没了 0.3 秒、或者目标挪了（距离² 超过 moveSq）1 秒以上；上一次整条路不通的，2 秒内不再发
    static void Repave(Mate m, Vector3 target, float moveSq, float arrive, bool? slow)
    {
        var since = Time.time - m.LastPathAt;
        var lost = !m.Bot.Mover.HasPathAndNoComplete;
        if ((m.PathOk || since > NoPathRetry) && (lost && since > 0.3f || since > 1f && (target - m.Goal).sqrMagnitude > moveSq)) Path(m, target, arrive, false, slow);
    }

    /// 往站定的位子走时要不要重新发路：目标挪了 2 米、路没了（走到头 / 被停掉）0.3 秒、或者 2 秒一次；上一次整条路不通的，2 秒内不再发
    static void Repath(Mate m, Vector3 target, bool slow)
    {
        var since = Time.time - m.LastPathAt;
        if (!m.PathOk && since < NoPathRetry) return;
        var mover = m.Bot.Mover;
        var lost = !mover.HasPathAndNoComplete && mover.CurrentState == EBotMoverState.Default;
        if (since > 2f || lost && since > 0.3f || since > 0.4f && (target - m.Goal).sqrMagnitude > 4f) Path(m, target, Arrive, false, slow);
    }

    /// 发路（原生 GoToPoint；slow 不写 = 玩家站着时减速、在走时不减）；原生算不出 / 报错、或两头在补出来的地图上（它只认原地图的连通点），改用 NavWay 当场算。
    /// ⚠️ mustHaveWay 一律 false：原生要求「必须有路」又算不出时，会把兵传回它那块连通区最近的点（见 SyncCore）
    static void Path(Mate m, Vector3 target, float arrive, bool force = false, bool? slow = null)
    {
        if (!Finite(target)) { m.PathOk = false; m.LastPathAt = Time.time; return; }
        m.Goal = target;
        m.LastPathAt = Time.time;
        var r = Mathf.Max(arrive - 0.4f, 0.5f);
        var s = slow ?? !OwnerMoving;
        m.PathOk = false;
        if (!TrailNav.OnPatch(m.Bot.Position) && !TrailNav.OnPatch(target))
        {
            try { m.PathOk = m.Bot.GoToPoint(target, s, r, false, false, true, false, force) == NavMeshPathStatus.PathComplete; }
            catch (Exception e) { Warn("path", $"the game's own path finding failed for AI teammate {m.Name}; using the navmesh instead: " + e.GetBaseException().Message.Split('\n')[0]); }
        }
        if (!m.PathOk) m.PathOk = NavWay(m, target, r, s);
        if (!m.PathOk) m.PathOk = Stitch(m, target, r, s);
    }

    /// 原生算不出路时，在导航网格上当场算一条交给 Mover.GoToByWay，整条不通就走到能走的最远处。返回整条通没通
    static bool NavWay(Mate m, Vector3 target, float reach, bool slow)
    {
        try
        {
            var path = new NavMeshPath();
            if (!NavMesh.CalculatePath(m.Bot.Position, target, NavMesh.AllAreas, path) || path.status == NavMeshPathStatus.PathInvalid) return false;
            return Go(m, TrailNav.CornersOf(path), reach, slow) && path.status == NavMeshPathStatus.PathComplete;
        }
        catch (Exception e)
        {
            Warn("navway", $"AI teammate {m.Name} could not take a navmesh path either: " + e.GetBaseException().Message.Split('\n')[0]);
            return false;
        }
    }

    /// 网格上整条算不通时拼一条：先经过补地图时找好的「门」拼（TrailNav.Way：原地图和补丁之间不连，只有同伴知道门在哪），
    /// 拼不出就沿玩家的脚印走（EscortTrail.Between，断口前停，记下断口由 Hopping 过）。都不行返回 false
    static bool Stitch(Mate m, Vector3 target, float reach, bool slow)
    {
        var way = TrailNav.Active ? TrailNav.Way(m.Bot.Position, target) : null;
        EscortTrail.Hop? hop = null;
        if (way == null)
        {
            way = EscortTrail.Between(m.Bot.Position, target);
            hop = EscortTrail.LastHop;
        }
        if (way == null || !Go(m, way, reach, slow)) return false;
        if (hop.HasValue) SetHop(m, hop);
        return true;
    }

    /// 照给的拐点走（原生 Mover.GoToByWay）；起点就在脚下的那个拐点丢掉（不让兵先往回走一步）。走不了（出错）返回 false
    static bool Go(Mate m, Vector3[] way, float reach, bool slow)
    {
        var skip = way.Length > 1 && Flat(way[0] - m.Bot.Position).sqrMagnitude < 0.09f ? 1 : 0;
        if (way.Length - skip < 1) return false;
        var arr = new Il2CppStructArray<Vector3>(way.Length - skip);
        for (var i = skip; i < way.Length; i++) arr[i - skip] = way[i];
        try
        {
            m.Bot.Mover.ActualPathFinder._SlowAtTheEnd_k__BackingField = slow;
            m.Bot.Mover.GoToByWay(arr, reach);
            return true;
        }
        catch (Exception e)
        {
            Warn("goway", $"AI teammate {m.Name} could not take a given route: " + e.GetBaseException().Message.Split('\n')[0]);
            return false;
        }
    }

    /// 走着却 2.5 秒没挪窝（被挡住原地踏步）：先强制重算一次路，再不动就停下、等目标挪开再走（返回 true）；离玩家 25 米外的卡住归 Rescue 管
    static bool Stuck(Mate m, Vector3 target)
    {
        if (Time.time - m.MovedAt <= StuckAfter || m.StuckTries == RescueStuck) return false;
        if (m.StuckTries == 0)
        {
            m.StuckTries = 1;
            m.MovedAt = Time.time;
            Path(m, target, Arrive, true);
            return false;
        }
        m.Goal = target;
        Park(m);
        return true;
    }

    static void Park(Mate m)
    {
        if (!m.Parked) { m.Parked = true; m.Anchor = m.Goal; }
        m.Bot.StopMove();
        Sprint(m, false);
    }

    /// 挪了半米以上就算在动（卡住的计时从这里重来）
    static void Moved(Mate m)
    {
        if ((m.Bot.Position - m.LastPos).sqrMagnitude <= 0.25f) return;
        m.LastPos = m.Bot.Position;
        m.MovedAt = Time.time;
        m.StuckTries = 0;
    }

    /// 冲刺开关：以 Mover 上的实际状态为准，对不上就再发，同样的请求 0.25 秒一次。
    /// ⚠️ 在打的时候不冲刺：原生 Sprint(true) 会丢掉瞄准目标，冲刺时也开不了枪
    static void Sprint(Mate m, bool on)
    {
        if (on && EscortCombat.Engaged(m.Bot)) on = false;
        if (on != m.SprintWant) m.SprintSince = Time.time;   // 开 / 关维持多久（WantSprint）
        m.SprintWant = on;
        var bot = m.Bot;
        if (bot.Mover.Sprinting == on || on == m.SprintAsked && Time.time - m.SprintAskedAt < 0.25f) return;
        m.SprintAsked = on;
        m.SprintAskedAt = Time.time;
        bot.Sprint(on);
    }

    // ───────────────────────── 小工具：贴网格、挤不挤 ─────────────────────────

    static Vector3 OnMesh(Vector3 p, float radius) => NavMesh.SamplePosition(p, out var h, radius, NavMesh.AllAreas) ? h.position : p;

    /// 别的队友里有没有人站在 p 附近（抢同一个位子就别再往里挤）
    static bool Crowded(Mate self, Vector3 p, float radius)
    {
        foreach (var m in mates)
        {
            if (m == self || !Alive(m.Bot)) continue;
            var d = Flat(m.Bot.Position - p);
            if (d.sqrMagnitude < radius * radius) return true;
        }
        return false;
    }

    // ───────────────────────── 玩家：步子、朝向、脚印 ─────────────────────────

    static void SampleOwner()
    {
        if (owner.IsSprintEnabled) ownerSprintAt = Time.time;
        if (Time.time < ownerSampledAt + 0.25f) return;
        var step = Flat(owner.Position - ownerLast);
        var dt = Time.time - ownerSampledAt;
        var vel = dt > 0.05f && dt < 1f ? step / dt : Vector3.zero;
        ownerSpeed = Mathf.Lerp(ownerSpeed, vel.magnitude, Mathf.Clamp01(dt / OwnerSpeedSmooth));   // 近 1 秒的平均
        if (step.sqrMagnitude > 0.09f) ownerMovedAt = Time.time;
        ownerLast = owner.Position;
        ownerSampledAt = Time.time;
    }

    static bool OwnerMoving => Time.time - ownerMovedAt < 0.6f;

    /// 玩家在冲刺（0.5 秒内冲过就算，他松一下冲刺键队友不跟着收）
    static bool OwnerSprinting => Time.time - ownerSprintAt < 0.5f;

    /// 玩家脚下贴到导航网格上（2 米内）；贴不上（站在 AI 走不到的地方）就取 30 米内离他最近的网格点，队友去那里等。0.5 秒更新一次（大半径取点不便宜）。
    /// ⚠️ 站位不能直接拿玩家脚下的点去算：不在网格上，算不出能走的位子，兵会朝走不到的地方空跑，「卡住了要传送」也判不准
    static void UpdateOrigin()
    {
        if (Time.time < ownerOriginAt) return;
        ownerOriginAt = Time.time + 0.5f;
        ownerOnMesh = NavMesh.SamplePosition(owner.Position, out var h, 2f, NavMesh.AllAreas);
        if (ownerOnMesh) ownerOrigin = h.position;
        else ownerOrigin = NavMesh.SamplePosition(owner.Position, out h, NearestFrom, NavMesh.AllAreas) ? h.position : null;
    }

    /// 玩家站在 AI 走不到的地方：去离他最近的导航网格点等着、看着玩家；那一点都没有就原地等
    static (Vector3 spot, Vector3 look) WaitNear(Mate m)
    {
        var spot = ownerOrigin ?? m.Bot.Position;
        var look = Flat(owner.Position - spot);
        return (spot, look.sqrMagnitude > 0.01f ? look.normalized : Flat(owner.LookDirection));
    }

    static bool Finite(Vector3 v) => !float.IsInfinity(v.x) && !float.IsNaN(v.x) && !float.IsInfinity(v.z) && !float.IsNaN(v.z);

    /// 阵型朝向 = 玩家的前进方向（走出 1.5 米才更新），不是视线方向：原地转视角时阵型不跟着绕圈。
    /// 站着时朝一个方向看稳 2 秒（偏差 30° 内）、和阵型朝向差出 60° 以上，阵型转到他身后；随便扫一眼不动
    static Vector3 Heading()
    {
        var pos = Flat(owner.Position);
        var look = Flat(owner.LookDirection);
        look = look.sqrMagnitude > 0.01f ? look.normalized : Vector3.forward;
        if (!headingSet) { headingSet = true; headingAnchor = pos; headingDir = look; }
        var d = pos - headingAnchor;
        if (d.sqrMagnitude > 2.25f)
        {
            headingAnchor = pos;
            headingDir = d.normalized;
            facingSince = -1f;
            return headingDir;
        }
        if (facingSince < 0f || Vector3.Angle(facingDir, look) > 30f) { facingDir = look; facingSince = Time.time; }
        if (Time.time - facingSince > 2f && Vector3.Angle(headingDir, facingDir) > 60f) headingDir = facingDir;
        return headingDir;
    }

    // ───────────────────────── 掉队兜底 ─────────────────────────

    /// 掉队兜底（离玩家 25 米外才管，这个距离上的卡住只归这里）：卡住先强制重算路；再卡、60 米外追 10 秒追不上、或 10 秒算不出走到玩家那里的路 → 玩家没看着那边时传送到他身后
    static void Rescue(Mate m)
    {
        var far = Far(m.Bot);
        if (far < RescueFrom)
        {
            m.FarSince = 0f;
            m.UnreachableSince = 0f;
            if (m.StuckTries == RescueStuck) m.StuckTries = 1;
            return;
        }
        if (m.FarSince <= 0f) m.FarSince = Time.time;
        if (m.Parked) { m.Parked = false; m.LastPathAt = -10f; m.StuckTries = RescueStuck; }   // 这么远了，停着的也得走
        var stuck = Time.time - m.MovedAt;
        var lost = far > LostFrom && Time.time - m.FarSince > 10f || Unreachable(m);
        if (stuck < 8f && !lost || Time.time < m.NextRescue) return;
        m.NextRescue = Time.time + 5f;
        if (stuck < 15f && !lost) { Path(m, owner.Position, 2f, true); return; }
        // ⚠️ 玩家正看着他就先不传，不让人在玩家眼前消失；正在打的也先不传（打完再说）
        if (EscortCombat.Engaged(m.Bot) || InSight(m.Bot) || !Teleport(m)) return;
        m.Hop = null;
        m.FarSince = 0f;
        m.UnreachableSince = 0f;
        m.MovedAt = Time.time;
        m.LastPos = m.Bot.Position;
        m.LastPathAt = -10f;
    }

    /// 走不到玩家那里：2 秒算一次脚下到玩家脚下的网格路，不是整条通就计时，连续 10 秒算走不到（玩家站在网格外时传送也找不到落点，等他回到能站的地面）
    static bool Unreachable(Mate m)
    {
        if (Time.time >= m.NextReach)
        {
            m.NextReach = Time.time + 2f;
            var ok = ownerOnMesh && ownerOrigin != null && Reachable(m.Bot.Position, ownerOrigin.Value);
            if (ok) m.UnreachableSince = 0f;
            else if (m.UnreachableSince <= 0f) m.UnreachableSince = Time.time;
        }
        return m.UnreachableSince > 0f && Time.time - m.UnreachableSince >= UnreachAfter;
    }

    /// 从 from 走得到玩家那里：网格上整条通；或者就在玩家的脚印旁边（脚印通到玩家脚下，断口由 Hopping 过）；或者经过补地图的门拼得出路
    static bool Reachable(Vector3 from, Vector3 to)
    {
        if (NavMesh.CalculatePath(from, to, NavMesh.AllAreas, reachPath) && reachPath.status == NavMeshPathStatus.PathComplete) return true;
        if (EscortTrail.Nearest(from) >= 0) return true;
        return TrailNav.Active && TrailNav.Way(from, to) != null;
    }

    /// 传到玩家身后 7～17 米、左右错开的导航网格点上；玩家正看着的方向（80° 内）和楼上楼下（高差 2.5 米以上）都不传
    static bool Teleport(Mate m)
    {
        var fwd = Flat(owner.LookDirection);
        if (fwd.sqrMagnitude < 0.01f) return false;
        fwd.Normalize();
        var right = Vector3.Cross(Vector3.up, fwd);
        var side = m.Slot % 2 == 0 ? -1f : 1f;
        for (var i = 0; i < 6; i++)
        {
            var p = owner.Position - fwd * (7f + 2f * i) + right * side * (2f + 0.7f * i);
            if (!NavMesh.SamplePosition(p, out var hit, 3f, NavMesh.AllAreas)) continue;
            if (Mathf.Abs(hit.position.y - owner.Position.y) > 2.5f) continue;
            if (Vector3.Angle(fwd, Flat(hit.position - owner.Position)) < 80f) continue;
            MoveTo(m, hit.position, $"was stuck {Far(m.Bot):0} m behind; moved it behind the player, out of sight");
            return true;
        }
        return false;
    }

    /// 传过去，再把原生 Mover 记的路点 / 贴网格点对齐到新位置（TrailNav.Put）。
    /// ⚠️ 不对齐的话它以为自己还在老地方
    static void MoveTo(Mate m, Vector3 at, string what)
    {
        var err = TrailNav.Put(m.Bot, at);
        if (err != null) Warn("relink", "could not resync an AI teammate's movement after moving it: " + err);
        SyncCore(m);
        Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name} {what}.");
    }

    /// 玩家看得见这只：在玩家视线 80° 以内、中间没有墙 / 地形挡着（判法同剧情刷兵 StorySpawns.Hidden）
    static bool InSight(BotOwner bot)
    {
        try { return Seen(bot.Position); }
        catch { return false; }
    }

    /// 玩家看得见地上这一点（站在那里的人的胸口）：在玩家视线 80° 以内、中间没有墙 / 地形挡着
    static bool Seen(Vector3 p)
    {
        var to = Flat(p - owner.Position);
        if (to.sqrMagnitude < 0.01f || Vector3.Angle(Flat(owner.LookDirection), to) > 80f) return false;
        return !Physics.Linecast(owner.Position + Vector3.up * 1.5f, p + Vector3.up * 1.4f, LayersMaskController.HighPolyWithTerrainMask);
    }

    // ───────────────────────── 断口 ─────────────────────────

    /// 路线停在了断口前：记下（同一个断口不重记，免得每次给路线都重新试走）；路线没断就忘掉
    static void SetHop(Mate m, EscortTrail.Hop? hop)
    {
        if (!hop.HasValue) { m.Hop = null; return; }
        if (m.Hop.HasValue && (m.Hop.Value.From - hop.Value.From).sqrMagnitude < 0.04f) return;
        m.Hop = hop;
        m.HopTried = m.HopNativeTried = false;
        m.HopWalkUntil = 0f;
    }

    /// 原生跳 / 翻（EscortHop）还在做就返回 true（这一拍别管它）；刚做完：成了就忘掉断口、重新找路，没成记一条、改走 Hopping 的走下去 / 绕过去 / 挪过去
    static bool NativeHop(Mate m)
    {
        switch (EscortHop.Take(m.Bot, out var what))
        {
            case EscortHop.State.Running:
                m.MovedAt = Time.time;
                return true;
            case EscortHop.State.Done:
                m.Hop = null;
                m.Parked = false;
                m.LastPathAt = -10f;
                m.LastPos = m.Bot.Position;
                SyncCore(m);
                Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name} {what}.");
                return false;
            case EscortHop.State.Failed:
                Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name}: could not cross the player's jump the game's own way ({what}); trying the old way.");
                return false;
            default:
                return false;
        }
    }

    /// 过断口（返回 true = 这一步归断口管）：走到跟前先用原生动作跳 / 翻（EscortHop），不行再走过去（WalkHop），都不行等玩家没看着它和落脚点时挪过去（翻 / 跳上去的高台补不上地图，只有这种地方才挪）；玩家回到这头或它已过去就忘掉断口
    static bool Hopping(Mate m)
    {
        var h = m.Hop.Value;
        var at = m.Bot.Position;
        if (Vector3.Distance(owner.Position, h.To) >= Vector3.Distance(owner.Position, h.From) || Near(at, h.To, HopDone, 0.6f)) { m.Hop = null; return false; }
        // 正在走下去 / 绕过去（绕路时会离开断口跟前，所以先看这个）：照常开门、站直、朝正走向的拐点看
        if (Time.time < m.HopWalkUntil)
        {
            if (!PassingDoor(m)) { StandUp(m.Bot); FaceCorner(m); }
            return true;
        }
        if (!Near(at, h.From, HopNear, 1.5f)) return false;
        if (EscortCombat.Engaged(m.Bot)) { Park(m); return true; }   // 在打就站在断口前接着打，打完再过（跳翻时开不了枪）
        if (!m.HopNativeTried)
        {
            m.HopNativeTried = true;
            Sprint(m, false);
            if (EscortHop.Start(m.Bot, h))
            {
                EscortCombat.Arm(m.Bot, m.Name, "crossing the player's jump");   // 当场收枪：瞄准转身会和跳翻抢朝向
                m.Parked = false;
                Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name}: the player's footprints break here ({h.Rise:+0.0;-0.0} m); crossing it the game's own way.");
                return true;
            }
        }
        if (!m.HopTried)
        {
            m.HopTried = true;
            if (WalkHop(m, h)) return true;
        }
        // 玩家正看着它 / 落脚点，或者玩家就站在落脚点上（挪过去会叠在他身上），先站着等
        if (InSight(m.Bot) || Seen(h.To) || Flat(owner.Position - h.To).sqrMagnitude < HopClear * HopClear)
        {
            Park(m);
            var look = Flat(owner.Position - at);
            if (look.sqrMagnitude > 0.01f) m.Bot.Steering.LookToDirection(look.normalized);
            return true;
        }
        MoveTo(m, h.To, $"crossed a {(h.Rise > 0f ? "climb" : "drop")} of {Mathf.Abs(h.Rise):0.0} m the player took ({Vector3.Distance(h.From, h.To):0.0} m), out of the player's sight");
        m.Hop = null;
        m.LastPathAt = -10f;
        return true;
    }

    /// 断口先试着走：往下 0.3～1.5 米的坎（StepDown）直接走下去，不然找网格上绕过去的路（不超过断口长的 4 倍 + 15 米，经门拼的也算）；走了就给「3 秒 + 路长 / 2.1 米每秒」，到时没过去再挪
    static bool WalkHop(Mate m, EscortTrail.Hop h)
    {
        Vector3[] way = null;
        if (StepDown(h)) way = new[] { h.From, h.To };
        else
        {
            var around = TrailNav.Way(m.Bot.Position, h.To);
            if (around != null && Length(around) <= 4f * Vector3.Distance(h.From, h.To) + 15f) way = around;
        }
        if (way == null) return false;
        m.Parked = false;
        if (!Go(m, way, 0.8f, false)) return false;
        Sprint(m, false);
        Speed(m, HopSpeed, true);
        m.Goal = h.To;
        m.HopWalkUntil = Time.time + 3f + Length(way) / (HopSpeed * WalkFull);
        Plugin.L.LogInfo($"VisitAPI: AI teammate {m.Name}: the player's footprints break here ({h.Rise:+0.0;-0.0} m); "
            + (way.Length == 2 ? "stepping down." : $"walking around ({Length(way):0} m)."));
        return true;
    }

    /// 断口是不是能直接走下去的坎（往下 0.3～1.5 米、水平 2 米内）：在七成处往下打，碰到的地面要在落脚点高度 0.4 米内（跳过沟、屋顶间空当的不算）
    static bool StepDown(EscortTrail.Hop h)
    {
        if (h.Rise > -HopStepMin || h.Rise < -HopWalkDrop || Flat(h.To - h.From).magnitude > 2f) return false;
        var mid = Vector3.Lerp(h.From, h.To, 0.7f);
        var top = new Vector3(mid.x, h.From.y + 0.5f, mid.z);
        if (!Physics.Raycast(top, Vector3.down, out var hit, HopWalkDrop + 1.5f, TrailNav.Solid, QueryTriggerInteraction.Ignore)) return false;
        return Mathf.Abs(hit.point.y - h.To.y) <= 0.4f;
    }

    static float Length(Vector3[] way)
    {
        var s = 0f;
        for (var i = 1; i < way.Length; i++) s += Vector3.Distance(way[i - 1], way[i]);
        return s;
    }

    static bool Near(Vector3 a, Vector3 b, float flat, float dy) => Flat(a - b).sqrMagnitude <= flat * flat && Mathf.Abs(a.y - b.y) <= dy;

    /// 朝原生 Mover 正走向的拐点看（绕路时拐点可能在落脚点的反方向，FaceWay 会让它倒着看）；在打的时候不看（瞄准自己转身）
    static void FaceCorner(Mate m)
    {
        if (EscortCombat.Engaged(m.Bot)) return;
        try
        {
            var c = Flat(m.Bot.Mover.RealDestPoint - m.Bot.Position);
            if (c.sqrMagnitude > 0.04f) m.Bot.Steering.LookToDirection(c.normalized);
        }
        catch { }
    }

    /// 玩家脚落着地（跳起来、掉下去的那几帧不记脚印）。读不出来当落着地
    static bool Grounded(Player p)
    {
        try { return p.MovementContext?.IsGrounded != false; }
        catch { return true; }
    }

    // ───────────────────────── 顾自己 ─────────────────────────

    /// 顾自己（摘了大脑原生不打药不换弹）：0.5 秒看一次，打针 → 包扎 → 断肢用手术包（站定、离玩家 25 米内）→ 周围安全了切回主武器 → 弹匣不到七成换弹；在打时只打针，正用药 / 换弹 / 扔雷时不插手
    static void SelfCare(Mate m)
    {
        if (Time.time < m.NextCare) return;
        m.NextCare = Time.time + 0.5f;
        BotMedecine med;
        BotWeaponManager wm;
        Player me;
        try
        {
            var bot = m.Bot;
            med = bot.Medecine;
            wm = bot.WeaponManager;
            me = bot.GetPlayer;
            if (med == null || wm == null || me == null) return;
            if (med.Using || wm.Reload == null || EscortCombat.Reloading(wm.Reload) || wm.Grenades?.ThrowindNow == true) return;
            if (me.HandsController != null && me.HandsController.IsInInteractionStrictCheck()) return;
        }
        catch (Exception e) { Warn("care", "AI teammates could not check whether they can heal or reload: " + e.GetBaseException().Message); return; }
        // 四步各自兜底：一步出错不连累后面几步，日志带步骤名
        if (Care("stim", () => Stim(m, med, me)) || EscortCombat.Engaged(m.Bot)) return;
        if (Care("aid", () => Aid(m, med)) || Care("surgery", () => Surgery(m, med))) return;
        // 主武器到手上以后，由下面这步补弹
        if (Care("main", () => EscortCombat.BackToMain(m.Bot))) return;
        Care("reload", () => { TopUp(wm, ref m.ReloadAt); return true; });
    }

    /// 顾自己的一步：出错只记一次（警告带步骤名），当这一步没做
    static bool Care(string step, Func<bool> act)
    {
        try { return act(); }
        catch (Exception e) { Warn("care-" + step, $"AI teammate self-care step '{step}' failed: " + e.GetBaseException().Message); return false; }
    }

    /// 重伤 / 濒死先打针
    static bool Stim(Mate m, BotMedecine med, Player me)
    {
        var status = me.HealthStatus;
        var stims = med.Stimulators;
        if (status != ETagStatus.BadlyInjured && status != ETagStatus.Dying || stims == null || !stims.HaveSmt) return false;
        if (Time.time < m.StimAt || Time.time - stims.LastEndUseTime <= 3f || !stims.CanUseNow()) return false;
        m.StimAt = Time.time + 3f;
        stims.TryApply();
        return true;
    }

    static bool Aid(Mate m, BotMedecine med)
    {
        var aid = med.FirstAid;
        if (aid == null || Time.time < m.AidAt || !aid.ShallStartUse()) return false;
        m.AidAt = Time.time + 5f;
        aid.TryApplyToCurrentPart();
        return true;
    }

    static bool Surgery(Mate m, BotMedecine med)
    {
        var kit = med.SurgicalKit;
        if (kit == null || Time.time < m.SurgeryAt || Far(m.Bot) >= RescueFrom || !kit.ShallStartUse()) return false;
        m.SurgeryAt = Time.time + 5f;
        m.Bot.StopMove();
        kit.ApplyToCurrentPart();
        return true;
    }

    /// 弹匣不到七成就补（原生结束射击、换弹匣或一发发压）；reloadAt = 下一次能试的时刻（试了等 3 秒）。趴着的同伴（StoryPerch）也用。
    /// ⚠️ 主武器里还有子弹时，补弹这一下不许它收枪：原生 TryReload 觉得还不该换（敌人看得见 / 刚见过 / 还剩一半）又记着敌人，就直接换成副武器，BackToMain 换回来又被收走；一发不剩才照原生
    internal static void TopUp(BotWeaponManager wm, ref float reloadAt)
    {
        if (Time.time < reloadAt || wm.IsMelee || !wm.IsReady) return;
        var r = wm.Reload;
        var sc = wm.ShootController;
        if (r == null || EscortCombat.Reloading(r) || sc == null || !sc.CanStartReload()) return;
        var jam = wm.Malfunctions;
        if (jam != null && jam.HaveMalfunction() && jam.MalfunctionType() != Weapon.EMalfunctionState.Misfire) return;
        var max = r.MaxBulletCount;
        if (max <= 0 || (float)r.BulletCount / max >= 0.7f) return;
        reloadAt = Time.time + 3f;
        var sel = wm.Selector;
        var keep = r.BulletCount > 0 && sel != null && sel.LastEquipmentSlot == sel._mainWeapon && sel._canChangeToSupportWeapons;
        if (keep) sel._canChangeToSupportWeapons = false;
        try { r.TryReload(); }
        finally { if (keep) sel._canChangeToSupportWeapons = true; }
    }

    static bool InSurgery(BotOwner bot) => bot.Medecine?.SurgicalKit?.Using == true;

    static bool Busy(BotOwner bot) => bot.Medecine?.Using == true || bot.WeaponManager?.Reload?.Reloading == true;

    // ───────────────────────── 小工具、日志 ─────────────────────────

    /// 每 10 秒一条：每只离玩家几米、在干什么（同伴不跟、乱跑时先看这条）；只在 Verbose 打开时记（正常玩一局几百行）
    static void Progress()
    {
        if (!Plugin.Verbose.Value || Time.time < nextProgress) return;
        nextProgress = Time.time + ProgressEvery;
        var parts = new List<string>();
        foreach (var m in mates)
        {
            var doing = m.Agent == null ? (m.Fighting ? $"own AI ({m.Why})" : "own AI")
                : m.Lead != null ? LeadDoing(m) : m.Returning ? "coming back" : order == Order.Hold ? (m.Parked ? "holding" : "going to hold") : order == Order.Regroup ? "regrouping"
                : order == Order.Push && PushPoint(m, out _) ? "pushing" : m.Parked ? (alert ? "guarding" : "in place") : m.Chasing ? "catching up"
                : m.Squeezed ? "following in a line" : "following";
            var fight = m.Agent != null ? EscortCombat.Doing(m.Bot) : null;   // 在打谁、在不在躲
            parts.Add($"{m.Name} {Far(m.Bot):0} m {doing}" + (fight != null ? $" ({fight})" : ""));
        }
        Plugin.L.LogInfo("VisitAPI: AI teammates: " + string.Join(", ", parts) + ".");
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);

    static float Far(BotOwner bot) => Flat(owner.Position - bot.Position).magnitude;

    static void Warn(string key, string message) => Shared.WarnOnce("EscortFollow." + key, message);
}
