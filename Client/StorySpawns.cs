using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.AI;
using static VisitAPI.Client.Shared;   // Str / Num / Strings：读包 JSON；InHours：时段门；IsTutorialMap：新手教程图

namespace VisitAPI.Client;

/// 剧情刷兵：按包里 `spawns\*.json`（服务端 /visitapi/spawns 转发）在指定点刷一组兵。开局就刷的由 RaidWatcher 进图 Begin、每拍 Tick 推；
/// 事件 / 对话 / 门一开触发的由 StayZones / TalkSpawns / GateSpawns 点名（Fire）。一条 = 地图 + 圆心 / 半径（可加 minX / maxX / minZ / maxZ 硬边界）+ 兵种 + 数量 + 任务门 + 可选时段（战局内时钟，跨零点照写，如 21→6）。
/// 做法照原生 BotSpawner.DebugSpawnAnyway：GetProfileDataParams → BotCreationData.Create → AddPosition → ActivateBotFromPool。
/// ⚠️ 一次只能激活一只（按 AddPosition 的队列逐个取位置，只调一次只出一只）。
/// 联机（Room）：只有房主刷；一条的门 = 房间里谁的开着都算（Whose），给谁刷就在谁身边、冲着谁、跟着谁。
static partial class StorySpawns
{
    internal sealed class Entry
    {
        public string Map, Quest, Role, Difficulty = "normal";
        public readonly List<int> Statuses = new();
        public int Min = 1, Max = 1;
        public Vector3 At;
        public bool HasAt;
        public float Radius = 4f;
        public float? MinX, MaxX, MinZ, MaxZ;
        public float? HourFrom, HourTo;
        public string Id;
        /// 联机时两边认这一条用的名字：id，没写 id 的用它在表里的序号（Parse 填）
        public string Key;
        public bool OnEvent, Attack;
        public float DistMin = 25f, DistMax = 70f;
        /// `on: "talk"`：执行到这句台词就刷（服务端把 `talk: { script, node }` 换成节点第一句的 id，见 TalkSpawns）。任务门在执行到那句时判，生成档案时不判
        public string TalkLine;
        /// `as`：战局同伴的名字（服务端 companions\ 里的 name）：生成前领票、跟着玩家走、只对玩家友好（RaidCompanion）。
        /// 兵种写数字编号的（模组登记的自定义兵种）不领票，`as` 只当同伴的标签
        public string As;
        /// `creditKills`：同伴打死这些兵种算玩家打死的
        public readonly List<string> CreditKills = new();
        /// `unlessAlive`：这一局已经有活着的同兵种就不刷
        public bool UnlessAlive;
        /// `zones`：没写 at 时只在这几个原生刷兵区域（BotZone 名）里挑玩家看不见的刷兵点
        public readonly List<string> Zones = new();
        /// 刷出来原地驻守（默认）；`hold: false` 照原生自己巡逻
        public bool Hold = true;
        /// `near: "player"`：开局刷在玩家身边（等玩家落地，在他这时候的位置附近取点），不用写 at
        public bool NearPlayer;
        /// `done: [目标id…]`：门的任务（quest）里这些目标都打勾了才开（读现场进度，本局刚打勾的也算）
        public readonly List<string> Done = new();
        /// `undone: [目标id…]`：这些目标还没打勾门才开
        public readonly List<string> Undone = new();
        /// `perch`：趴在 at 那一点上（那里可以没有导航网格），见 StoryPerch
        public StoryPerch.Spec Perch;
        /// `join: { script, node }`（服务端换成那个节点第一句台词的 id）：对话执行到这句，趴着的同伴起身跟玩家走
        public string JoinLine;
        /// `keep`：这条不刷兵，是原版 BOSS 的保底规则（StoryKeep）
        public StoryKeep.Spec Keep;
        /// `lead`：同伴沿包里录好的路线带路，到终点蹲守（EscortFollow 带路那一段）。要写 `as`
        public EscortFollow.LeadSpec Lead;
        /// `walk`：这一队兵沿包里录好的路线走、走完等玩家看不见再离开地图（StoryWalk）
        public StoryWalk.Spec Walk;
        /// `on: "open"`：门（quest / statuses / done / undone / hours）一开就刷，一局一次（GateSpawns）
        public bool OnOpen;
        /// `leash`（米，配 `attack`）：冲向玩家的这一组离玩家这么远时不算「在打」，接着往玩家压
        public float Leash;
        /// `creditPlayer`：这批兵不管被谁打死都算玩家打死的（见 RaidCompanion.KillPatch）
        public bool CreditPlayer;
        /// `leave: { quest, statuses?, done?, undone? }`：这个门一开，这条刷出来、还活着的人当场离开地图（StoryLeave）
        public Entry Leave;
        /// `remaining: "击杀目标 id"`：只刷还差的那几只 = 人数上限（max）− 这个目标现在的进度（存档的任务计数器）
        public string Remaining;
        public override string ToString() => $"{Id ?? Role} ({Role} x{Min}-{Max} @ {Map}"
            + (HasAt ? $" ({At.x:0.#}, {At.y:0.#}, {At.z:0.#}))" : NearPlayer ? ", next to the player)" : ", spot picked at the event)");
    }

    /// Waiting（等原生刷兵系统）→ [Ticket（同伴：领票）] → Building（生成档案）⇄ [TopUp（原生少给了档案，补）] → [Ready（先生成好的，等点名）]
    /// → [Hidden（等突入点被挡住）] → [Settle（开局就刷的 unlessAlive：等原版 BOSS 先激活）] → [Landing（刷在玩家身边的：等玩家落地、取得到点）]
    /// → Activating → Done
    enum Stage { Waiting, Ticket, Building, TopUp, Ready, Hidden, Settle, Landing, Activating, Done }

    /// 开局就刷、写了 unlessAlive 的，开打满这么久才看有没有活着的同兵种（秒）
    const float SettleAfter = 60f;
    /// 同伴写的点周围取不到点时放宽到这么远（米）
    const float CompanionReach = 2.5f;
    /// 趴着的：在写的点多远内找能刷人的 AI 地面（米）
    const float PerchReach = 30f;

    sealed class Job
    {
        public Entry E;
        public Stage Stage;
        public float Deadline;
        public BotSpawner Spawner;
        /// 已经点名了（开局刷的一开始就是）；没点名的是计时一开始先生成档案的，生成完停在 Ready
        public bool Armed;
        /// 实际圆心（写了 at 就是 at；事件刷兵没写 at 时，点名那一刻挑出来）
        public Vector3 At;
        /// 事件中心 / 触发事件的玩家 / 计时区（只有事件刷兵有）
        public Vector3 Near;
        public Player Target;
        /// 这一条给谁刷（刷在谁身边、同伴跟着谁）：单人就是玩家，联机可能是队友
        public Player Who;
        public GameObject Area;
        public BotZone Zone;
        public int Core;
        public List<Vector3> Points;
        public Il2CppSystem.Threading.Tasks.Task<BotCreationData> Build;
        /// 同伴：生成前向服务端领的票
        public Task<string> Ticket;
        public BotCreationData Data;
        public Il2CppSystem.Action<BotOwner> Activated;
        /// attack 的兵这一组（放兵时建，激活回调往里登记）
        public StoryRush.Batch Rush;
        /// 沿路线走的这一队（放兵时建，激活回调往里登记）
        public StoryWalk.Batch Walk;
        public float Started;
        public int Left, Spawned;
        /// 刷在玩家身边的（Landing）：下一次试的时刻、从什么时候开始等、等久了记过一条没有
        public float NextTry, WaitSince;
        public bool WaitLogged;
        /// 开局就刷的 unlessAlive：这个时刻之前不看有没有活着的同兵种（Settle）
        public float SettleUntil;
        /// 同伴先造：从什么时候开始让着同伴（0 = 没让过）；这一条这一局真要生成档案吗（算一次就记下）
        public float HeldSince;
        public bool? Will;
        /// 补够人数：要了几只、兵种 / 难度（补的时候照样再要）、补过几回、补的那一份
        public int Want, TopUps;
        public WildSpawnType Role;
        public BotDifficulty Dif;
        public Il2CppSystem.Threading.Tasks.Task<BotCreationData> More;
    }

    /// 原生少给了档案最多再补几回（见 TopUp）
    const int MaxTopUps = 2;

    /// 同伴先造：别的条目最多等同伴这么久（秒；同伴卡住了别的也照样造）
    const float CompanionFirstMax = 120f;

    /// 开打以后等原生刷兵系统就绪最多多久（秒）
    const float ReadyTimeout = 90f;
    /// 兵的档案生成最多等多久（秒）。⚠️ 不能设小（比如 60 秒）：一份 BOSS 档案就 1 MB 多，开局时原生还在给各波次预加载兵，
    /// 我们的请求排在后面，加上解析，要一分多钟。
    const float BuildTimeout = 300f;
    /// 事件刷兵写死的突入点正在玩家眼里时，最多等它被挡住多久（秒）
    const float HiddenTimeout = 10f;

    static readonly ServerTable<List<Entry>> table = new("/visitapi/spawns", "no story spawns", Parse, () => new List<Entry>());
    static readonly List<Job> jobs = new();
    /// 这一局已经先生成过档案的事件条目（每条只先生成一次）
    static readonly HashSet<Entry> warmed = new();
    static Il2CppSystem.Action<BotOwner> hold, free;
    /// 冲玩家的激活回调各带各的目标，转换后的委托在这里留到出局：激活是异步的，别让它先被回收
    static readonly List<Il2CppSystem.Action<BotOwner>> keep = new();
    /// 档案 id → 刷出它的条目 id（写了 id 的条目才记）。战局 NPC 互动按 `spawn 条目id` 认人（RaidNpcs）；档案一生成好就记，建组那一刻就认得出
    static readonly Dictionary<string, string> entryOf = new(StringComparer.Ordinal);
    /// 写了 `creditPlayer` 的条目刷出来的档案 id（被谁打死都算玩家的）
    static readonly HashSet<string> creditPlayer = new(StringComparer.Ordinal);
    /// 本机玩家这一局做到过的条目（门开过）：同伴打死的、变量、剧情里的击杀算不算他的看这个（Mine）
    static readonly HashSet<Entry> mine = new();
    /// 这一局真刷过的条目（联机：同一条、同一个角色不刷第二份）；有人要、但这一局定了不刷的（不在时段 / 同一个角色已经来了）
    static readonly HashSet<Entry> used = new(), refused = new();
    /// 客机：进图时门就开着的条目（第一次报门时记下，之后不变；null = 还没报过）
    static HashSet<Entry> atStart;

    /// 这个档案是写了 `creditPlayer` 的条目刷出来的（RaidCompanion.KillPatch 据此把凶手换成玩家）
    internal static bool CreditsPlayer(string profileId) => profileId != null && creditPlayer.Contains(profileId);

    internal static bool AnyCreditPlayer => creditPlayer.Count > 0;

    /// 这个档案是哪条剧情刷兵刷出来的（条目没写 id、不是剧情刷兵的给 null）
    internal static string EntryOf(string profileId) =>
        profileId != null && entryOf.TryGetValue(profileId, out var id) ? id : null;

    /// 刷出这个人的那一条，门上写的是哪条任务（不是剧情刷兵刷的 / 没写任务的给 null）
    internal static string QuestOf(string profileId, GameWorld world) => EntryOf(profileId) is { } id ? Find(world, id)?.Quest : null;

    /// 启动时在后台先取一次，省得第一次进战局时卡在等网络
    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} story spawn(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: story spawn prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 全部刷兵条目；还没取到时是空的（取法见 ServerTable）
    static List<Entry> All() => table.Get();

    /// 进战局：这张图上开局就刷的条目排进队列，之后由 Tick 一步步推。进别人房间的不刷（兵归房主）
    public static void Begin(GameWorld world)
    {
        jobs.Clear();
        warmed.Clear();
        entryOf.Clear();
        creditPlayer.Clear();
        finishedAt.Clear();
        ForgetRoom();
        var location = world?.LocationId;
        if (string.IsNullOrEmpty(location) || Room.Joined) return;
        List<Entry> all;
        try { all = All(); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: story spawns unavailable: " + e.GetBaseException().Message); return; }
        foreach (var e in all)
            if (!e.OnEvent && e.Keep == null && SameMap(e, location)) jobs.Add(NewJob(e, true));   // 保底条目归 StoryKeep
        if (jobs.Count > 0) Plugin.L.LogInfo($"VisitAPI: {jobs.Count} story spawn(s) queued on {location}.");
    }

    /// 先把这条事件刷兵的档案生成好，点名时直接放兵（档案大，等到点才生成会晚到）。每局每条只先生成一次。计时区一开始计时（StayZones）就调
    public static void Warm(GameWorld world, string id)
    {
        if (Room.Joined) return;
        var e = Find(world, id);
        if (e == null || !warmed.Add(e)) return;
        jobs.Add(NewJob(e, false));
        Plugin.L.LogInfo($"VisitAPI: event spawn {e}: building the bots ahead of the event.");
    }

    /// 点名刷一条（StayZones / GateSpawns / TalkSpawns 调）。先生成好的那份接着用（还没生成完就等它），没有就从头来。
    /// near = 事件中心，target = 触发事件的玩家，area = 计时区（可 null），who = 这一条给谁（同伴跟着谁；不写就是 target）。
    public static void Fire(GameWorld world, string id, Vector3 near, Player target, GameObject area, Player who = null)
    {
        if (Room.Joined) return;
        var e = Find(world, id);
        if (e == null) { Plugin.L.LogWarning($"VisitAPI: no spawn entry '{id}' for {world?.LocationId}; the event spawns nothing."); return; }
        var j = jobs.Find(x => x.E == e && !x.Armed);
        var ahead = j != null;
        if (!ahead) jobs.Add(j = NewJob(e, false));
        j.Near = near;
        j.Target = target;
        j.Who = who ?? target;
        j.Area = area;
        j.Armed = true;
        Plugin.L.LogInfo($"VisitAPI: event spawn {e} called" + (ahead ? $" (built ahead, now {j.Stage})." : "."));
        if (j.Stage == Stage.Ready) Release(j);
    }

    /// 按 id + 当前地图找条目；没有返回 null
    static Entry Find(GameWorld world, string id)
    {
        var location = world?.LocationId;
        try
        {
            foreach (var x in All())
                if (string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) && SameMap(x, location)) return x;
        }
        catch (Exception ex) { Plugin.L.LogWarning("VisitAPI: story spawns unavailable: " + ex.GetBaseException().Message); }
        return null;
    }

    public static void Clear()
    {
        jobs.Clear();
        warmed.Clear();
        keep.Clear();
        entryOf.Clear();
        creditPlayer.Clear();
        finishedAt.Clear();
        ForgetRoom();
        StoryRush.Clear();
        StoryWalk.Clear();
    }

    static void ForgetRoom()
    {
        mine.Clear();
        used.Clear();
        refused.Clear();
        atStart = null;
    }

    static bool SameMap(Entry e, string location) => string.Equals(e.Map, location, StringComparison.OrdinalIgnoreCase);

    static Job NewJob(Entry e, bool armed) =>
        new() { E = e, Armed = armed, Stage = Stage.Waiting, Deadline = Time.unscaledTime + ReadyTimeout };

    /// 战局里定时推所有刷兵活。
    public static void Tick(GameWorld world)
    {
        if (jobs.Count == 0) return;
        foreach (var j in jobs.ToArray())
        {
            try { Step(j, world); }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"VisitAPI: story spawn {j.E} failed: {e.GetBaseException().Message}");
                j.Stage = Stage.Done;
            }
            if (j.Stage == Stage.Done) finishedAt[j.E] = Time.unscaledTime;
        }
        jobs.RemoveAll(j => j.Stage == Stage.Done);
    }

    /// 每条最近一次刷兵活做完（放完 / 放弃）的时刻（GateSpawns 重刷前要等兵激活上场，见 SinceFinished）
    static readonly Dictionary<Entry, float> finishedAt = new();

    /// 这条最近一次刷兵活做完到现在多少秒（没做完过 = 很大）
    internal static float SinceFinished(Entry e) => finishedAt.TryGetValue(e, out var t) ? Time.unscaledTime - t : float.MaxValue;

    static void Step(Job j, GameWorld world)
    {
        switch (j.Stage)
        {
            case Stage.Waiting: StepWaiting(j, world); return;
            case Stage.Ticket: StepTicket(j); return;
            case Stage.Building: StepBuilding(j); return;
            case Stage.TopUp: StepTopUp(j); return;
            case Stage.Hidden: StepHidden(j); return;
            case Stage.Settle: if (Time.unscaledTime >= j.SettleUntil) Release(j); return;
            case Stage.Landing: StepLanding(j); return;
            case Stage.Activating: StepActivating(j); return;
        }
    }

    static void StepWaiting(Job j, GameWorld world)
    {
        var spawner = ReadySpawner();
        if (spawner == null)
        {
            // ⚠️ 没开打不算时间：FIKA 房主会停在「启动战局」等人，等多久都有可能
            if (!Room.Started()) { j.Deadline = Time.unscaledTime + ReadyTimeout; return; }
            if (Time.unscaledTime <= j.Deadline) return;
            Plugin.L.LogWarning($"VisitAPI: bot system not ready after {ReadyTimeout:0} s; story spawn {j.E} skipped.");
            j.Stage = Stage.Done;
            return;
        }
        if (j.SettleUntil <= 0f) j.SettleUntil = Time.unscaledTime + SettleAfter;   // 记下 Settle 的起点，在下面让着别人之前记，让多久都不顺延
        // ⚠️ 同伴一次只领一张票、生成完再领下一张：服务端一个会话只记一张票，两张前后脚会被后一张盖掉，先到的生成拿走票，另一个就不是同伴了
        if (RaidCompanion.Dressed(j.E) && jobs.Exists(x => x != j && RaidCompanion.Dressed(x.E) && x.Stage is Stage.Ticket or Stage.Building)) return;
        if (j.E.As == null && !(j.E.OnEvent && j.Armed) && CompanionFirst(j, world)) return;   // 同伴先造（点名要马上刷的事件条目不让）
        if (AwaitRoom(j.E, world)) return;   // 联机：队友还没报到齐
        j.Stage = Stage.Done;   // 下面任何一步不成就整条放弃；失败的条目由调用方（GateSpawns）决定是否重刷
        if (!Admit(j.E, ref j.Who, world, out var why)) { Plugin.L.LogInfo($"VisitAPI: story spawn {j.E} not used: {why}."); return; }
        j.Spawner = spawner;
        // 不是同伴、或者是模组登记的自定义兵种（不领票）：直接生成
        if (!RaidCompanion.Dressed(j.E)) { Prepare(j); return; }
        // ⚠️ 同伴写了 at 的先取点：取不到就不领票，否则那张票白挂在服务端，下一个同底子的兵会被换成同伴
        if (j.E.HasAt)
        {
            j.At = Floor(j.E);
            if (!Place(j, UnityEngine.Random.Range(j.E.Min, j.E.Max + 1))) return;
        }
        // 同伴：先领票，服务端认票才按同伴的样子生成；票 2 分钟有效，所以等刷兵器就绪、马上要生成了才领
        j.Ticket = RaidCompanion.Ticket(j.E.As);
        j.Deadline = Time.unscaledTime + 30f;
        j.Stage = Stage.Ticket;
    }


    /// 这一条这一局真要生成档案（和 Admit 的两道门一致：对话 / 门一开就刷的不判任务门；再判时段）
    static bool WillBuild(Entry e, GameWorld world) =>
        (e.TalkLine != null || e.OnOpen || Whose(e, world, out _, !e.OnEvent) != null) && HoursOk(e, world);

    /// 同伴先造：这一局还有同伴在等 / 领票 / 生成，这一条又真要生成，就先不造（同时造档案 / 加载模型会互相抢，同伴会慢很多）；
    /// 从开始让的那一刻起最多让 CompanionFirstMax 秒。门不开的照旧马上「not used」。返回 true = 先等
    static bool CompanionFirst(Job j, GameWorld world)
    {
        var c = jobs.Find(x => x != j && x.E.As != null && x.Stage is Stage.Waiting or Stage.Ticket or Stage.Building);
        if (c == null) return StopHolding(j, "no companion is being built any more");
        if (j.Will != true) j.Will = WillBuild(j.E, world);   // 联机时队友晚一点才报来，说了「不造」的下一拍要再问
        if (j.Will != true) return false;
        if (j.HeldSince <= 0f)
        {
            j.HeldSince = Time.unscaledTime;
            Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: waits for companion {c.E.As} to be built first.");
        }
        if (Time.unscaledTime - j.HeldSince < CompanionFirstMax) return true;
        return StopHolding(j, $"companion {c.E.As} is still not built after {CompanionFirstMax:0} s");
    }

    /// 不再让着同伴：让过的记一条（同伴造好了还是让满了限时），返回 false
    static bool StopHolding(Job j, string why)
    {
        if (j.HeldSince > 0f) Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: stops waiting after {Time.unscaledTime - j.HeldSince:0} s ({why}).");
        return false;
    }

    /// 同伴领票：回包到了就开始生成；没领到也照样生成（RaidCompanion.Built 会认出不是同伴、记警告）
    static void StepTicket(Job j)
    {
        if (!j.Ticket.IsCompleted && Time.unscaledTime <= j.Deadline) return;
        RaidCompanion.TicketDone(j.E, j.Ticket);
        j.Ticket = null;
        j.Stage = Stage.Done;
        Prepare(j);
    }

    /// 定兵种（解析不动就整条放弃，不拿别的兵种顶包）→ 写了 at 的先取点、选锚点 → 开始生成档案。任何一步不成就整条放弃（Stage 保持 Done）。
    /// 没写 at 的事件刷兵要到点名那一刻才挑圆心（看玩家当时在哪），这里先按人数生成档案，取点留给 Deploy。
    static void Prepare(Job j)
    {
        WildSpawnType role;
        try { role = (WildSpawnType)Enum.Parse(typeof(WildSpawnType), j.E.Role, true); }
        catch { Plugin.L.LogWarning($"VisitAPI: bot role '{j.E.Role}' does not exist in this game; story spawn skipped."); return; }
        BotDifficulty dif;
        try { dif = (BotDifficulty)Enum.Parse(typeof(BotDifficulty), j.E.Difficulty, true); }
        catch { dif = BotDifficulty.normal; }

        var count = UnityEngine.Random.Range(j.E.Min, j.E.Max + 1);
        if (j.E.Remaining != null) count = RemainingCount(j.E, count);
        if (j.E.HasAt)
        {
            // 同伴在领票之前已经取过点（StepWaiting），这里接着用；趴着的就用写的那一点（到了再传上去）
            if (j.Points == null)
            {
                j.At = j.E.As != null && j.E.Perch == null ? Floor(j.E) : j.E.At;
                if (!Place(j, count)) return;
            }
            count = j.Points.Count;
        }
        j.Want = count;
        j.Role = role;
        j.Dif = dif;
        j.Build = BotCreationData.Create(Params(role, dif, count), j.Spawner._botCreator, count, j.Spawner.Cast<ITokenGetter>());
        j.Started = Time.unscaledTime;
        j.Deadline = j.Started + BuildTimeout;
        j.Stage = Stage.Building;
        Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: building {count} bot profile(s)" + (j.Zone != null ? $" (anchor {j.Zone.NameZone})." : "."));
    }

    /// 生成档案的参数（Savage 阵营、这个兵种 / 难度、count 只编成一组；Prepare 和 TopUp 共用）
    static IGetProfileData Params(WildSpawnType role, BotDifficulty dif, int count)
    {
        var spawnParams = new BotSpawnParams { ShallBeGroup = new ShallBeGroupParams(true, false, count) };
        return new GetProfileDataParams(EPlayerSide.Savage, role, dif, 0f, spawnParams, true).Cast<IGetProfileData>();
    }

    /// `remaining`：只刷还差的那几只（LeftOf），至少 1 只、不超过本来要刷的数。联机时按这一局还用得着这一条的人里还差得最多的算
    static int RemainingCount(Entry e, int count)
    {
        var need = !Room.Crowded || !Room.Headless && Could(e, Singleton<GameWorld>.Instance) ? LeftOf(e) : 0;
        if (Room.Crowded) need = Math.Max(need, Room.MostLeft(e.Key));
        var left = Math.Clamp(need, 1, count);
        if (left < count) Plugin.L.LogInfo($"VisitAPI: story spawn {e}: {e.Max - need} of objective {e.Remaining} already done, spawning {left} instead of {count}.");
        return left;
    }

    /// 本机玩家的 `remaining` 目标还差几只：人数上限 − 现在的进度（档案的任务计数器 Profile.TaskConditionCounters，按目标 id 查；本局打掉的原生当场加上）。
    /// 读不到 / 还没有计数器 = 一只都没打
    static int LeftOf(Entry e)
    {
        try
        {
            var counters = MainPlayer()?.Profile?.TaskConditionCounters;
            MongoID id = e.Remaining;
            return counters == null || !counters.ContainsKey(id) ? e.Max : Math.Max(0, e.Max - counters[id].Value);
        }
        catch (Exception ex)
        {
            WarnOnce("spawn-remaining-" + e.Key, $"story spawn {e}: could not read the progress of objective {e.Remaining}, taking it as not started: {ex.GetBaseException().Message}");
            return e.Max;
        }
    }

    /// 在 j.At 周围取点、选锚点；不成返回 false（警告已写）
    static bool Place(Job j, int want)
    {
        if (j.E.Perch != null) return PlacePerch(j);
        var points = Points(j.E, j.At, want, j.E.As != null);
        // 圈里凑不够就把圈放大到两倍、三倍再找（边界、同一层楼、点距的规矩不变；同伴有自己的放宽办法，见下面）
        for (var k = 2; points.Count < want && j.E.As == null && k <= 3; k++)
        {
            var more = Points(Wider(j.E, k), j.At, want, false);
            if (more.Count > points.Count) points = more;
        }
        // 同伴：作者站的那一小块可能没有导航网格，放宽到 CompanionReach 米找最近能站的
        if (points.Count == 0 && j.E.As != null && j.E.Radius < CompanionReach)
        {
            points = PointsAround(j.At, CompanionReach, want);
            if (points.Count > 0) Plugin.L.LogInfo($"VisitAPI: companion {j.E.As}: no walkable ground within {j.E.Radius} m of the spot; using one {Vector3.Distance(j.At, points[0]):0.0} m away.");
        }
        if (points.Count == 0) { Plugin.L.LogWarning($"VisitAPI: no walkable spot within r={j.E.Radius} of {j.At} (bounds applied); story spawn skipped."); return false; }
        if (points.Count < want) Plugin.L.LogWarning($"VisitAPI: only {points.Count}/{want} walkable spots around {j.At}; spawning fewer bots.");
        var (zone, core) = Anchor(j.Spawner, j.At);
        if (zone == null) { Plugin.L.LogWarning("VisitAPI: no bot zone on this map; story spawn skipped."); return false; }
        j.Points = points;
        j.Zone = zone;
        j.Core = j.E.As != null ? CompanionCore(points[0], core) : core;
        return true;
    }

    /// 同一个条目、圈放大 k 倍（边界照旧），凑够人数用
    static Entry Wider(Entry e, int k) => new() { Radius = e.Radius * k, MinX = e.MinX, MaxX = e.MaxX, MinZ = e.MinZ, MaxZ = e.MaxZ };

    /// 趴着的（at 那一点没有导航网格）：刷在离 at 最近的 AI 地面（PerchReach 米内），到了 StoryPerch 再传上去。一只
    static bool PlacePerch(Job j)
    {
        if (!NavMesh.SamplePosition(j.E.At, out var hit, PerchReach, TrailNav.NativeMask))
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {j.E}: no AI ground within {PerchReach:0} m of the spot to spawn on; skipped.");
            return false;
        }
        var (zone, core) = Anchor(j.Spawner, hit.position);
        if (zone == null) { Plugin.L.LogWarning("VisitAPI: no bot zone on this map; story spawn skipped."); return false; }
        j.Points = new List<Vector3> { hit.position };
        j.Zone = zone;
        j.Core = core;
        return true;
    }

    /// 同伴：F11 记的是镜头高度，「离那个点最近的导航网格」可能是头顶上的屋顶。⚠️ 从那个点往下打一条线找到脚下的地面，取点就在地面这一层
    /// （Points 的「同一层楼」以它为准）。打不到地面照原样
    static Vector3 Floor(Entry e)
    {
        try
        {
            if (Physics.Raycast(e.At + Vector3.up * 0.3f, Vector3.down, out var hit, 4f, LayersMaskController.HighPolyWithTerrainMask))
            {
                Plugin.L.LogInfo($"VisitAPI: companion {e.As}: F11 point ({e.At.x:0.##}, {e.At.y:0.##}, {e.At.z:0.##}) stands on the floor at y {hit.point.y:0.##}.");
                return hit.point;
            }
        }
        catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: companion {e.As}: could not find the floor under the F11 point: {ex.GetBaseException().Message}"); }
        return e.At;
    }

    /// ⚠️ 同伴的连通区取它脚下那块（同 EscortRaid.CoreAt）：最近的原生刷兵点可能在一小块孤立的连通区里，原生算路会把人弹回去
    static int CompanionCore(Vector3 at, int fallback)
    {
        try { return EscortFollow.AreaCore(at)?.Id ?? fallback; }
        catch { return fallback; }
    }

    static void StepBuilding(Job j)
    {
        if (!j.Build.IsCompleted)
        {
            if (Time.unscaledTime <= j.Deadline) return;
            Plugin.L.LogWarning($"VisitAPI: bot profiles for {j.E} did not generate within {BuildTimeout:0} s; story spawn skipped.");
            j.Stage = Stage.Done;
            return;
        }
        if (j.Build.IsFaulted || j.Build.Result == null)
        {
            Plugin.L.LogWarning($"VisitAPI: bot profiles for {j.E} did not generate"
                + (j.Build.IsFaulted ? ": " + j.Build.Exception?.GetBaseException()?.Message : "") + "; story spawn skipped.");
            j.Stage = Stage.Done;
            return;
        }
        j.Data = j.Build.Result;
        if (!RaidCompanion.Dressed(j.E) && j.Data.Count < j.Want && j.TopUps < MaxTopUps && Time.unscaledTime <= j.Deadline) { TopUp(j); return; }
        // 补完了还是 0 份（原生拿停掉的令牌生成时不抛、回一份空的；单只的同伴丢了那一份也是 0）：当没生成出来
        if (j.Data.Count == 0)
        {
            Plugin.L.LogWarning($"VisitAPI: bot profiles for {j.E} came back empty (0 of {j.Want}); story spawn skipped.");
            j.Stage = Stage.Done;
            return;
        }
        Tag(j);
        // 趴着的先不登记成同伴：它对玩家中立、按 F 能聊，对话里叫它跟上时才登记（StoryPerch → RaidCompanion.Adopt）
        if (j.E.As != null && j.E.Perch == null) RaidCompanion.Built(j.E, j.Data.Profiles);
        Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: {j.Data.Count} profile(s) ready after {Time.unscaledTime - j.Started:0} s"
            + (j.Armed ? "." : ", waiting for the event."));
        if (j.Armed) Release(j);
        else j.Stage = Stage.Ready;
    }

    /// 原生少给了档案就差几只再要几只（同兵种 / 难度），回来的并进这一批（AddProfiles），最多补 MaxTopUps 回；领票换装的同伴不补（一张票只换一个，再要会变成别人），不领票的照补。
    /// ⚠️ 原生会少给：1.3 客户端的「备份预载」把同一批档案放进档案池两次（BotProfileClient.LoadProfiles 加一次、回调 LoadedByBackup 又加一次），
    /// 同一份被抽中两次时 BotCreationData.Create 认出重号（日志 `generate profile with same id`）就丢掉后拿到的那只、也不补。
    static void TopUp(Job j)
    {
        var miss = j.Want - j.Data.Count;
        j.TopUps++;
        Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: the game gave {j.Data.Count} of {j.Want} bot profile(s); asking for {miss} more ({j.TopUps}/{MaxTopUps}).");
        j.More = BotCreationData.Create(Params(j.Role, j.Dif, miss), j.Spawner._botCreator, miss, j.Spawner.Cast<ITokenGetter>());
        j.Stage = Stage.TopUp;
    }

    /// 补的那一份回来了（或者到了生成的限时）：有档案就并进这一批，回到 Building 再看够不够（够了 / 补满次数照常往下走）
    static void StepTopUp(Job j)
    {
        if (!j.More.IsCompleted && Time.unscaledTime <= j.Deadline) return;
        try
        {
            var more = j.More.IsCompleted && !j.More.IsFaulted ? j.More.Result : null;
            if (more != null && more.Count > 0) j.Data.AddProfiles(more.Profiles);
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: story spawn {j.E}: could not add the extra bot profiles: {e.GetBaseException().Message}"); }
        j.More = null;
        j.Stage = Stage.Building;
    }

    /// 记下这批档案是哪条刷出来的（见 EntryOf）
    static void Tag(Job j)
    {
        if (string.IsNullOrEmpty(j.E.Id)) return;
        try
        {
            var profiles = j.Data.Profiles;
            for (var i = 0; i < profiles.Count; i++)
            {
                if (profiles[i] == null) continue;
                entryOf[profiles[i].Id] = j.E.Id;
                if (j.E.CreditPlayer) creditPlayer.Add(profiles[i].Id);
            }
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: story spawn {j.E}: could not note which entry the bots came from (raid NPCs by spawn id may not be recognised): {e.GetBaseException().Message}"); }
    }

    /// 档案好了、也点名了：写了 unlessAlive、这一局已经有活着的同兵种就不刷；
    /// 刷在玩家身边的（`near: player`）等玩家落地再取点；写死的突入点正在玩家眼里就先等它被挡住（最多 HiddenTimeout 秒），不然直接放兵
    static void Release(Job j)
    {
        // 开局就刷的 unlessAlive：原版 BOSS 开打后才陆续激活，等 SettleAfter 秒再看，免得赶在原版前面多刷一个
        if (j.E.UnlessAlive && !j.E.OnEvent && Time.unscaledTime < j.SettleUntil) { j.Stage = Stage.Settle; return; }
        if (j.E.UnlessAlive && AliveOf(j.E.Role, out var who))
        {
            j.Stage = Stage.Done;
            Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: this raid already has a living {j.E.Role} ({who}); not adding another.");
            return;
        }
        if (j.E.NearPlayer) { j.WaitSince = Time.unscaledTime; j.Stage = Stage.Landing; return; }
        if (j.E.HasAt && j.Target != null) { j.Deadline = Time.unscaledTime + HiddenTimeout; j.Stage = Stage.Hidden; return; }
        Deploy(j);
    }

    /// `near: "player"`：等玩家落地能动，在他这时候的位置附近取点（半径放宽到 10 / 16 米）；取不到就半秒后再试，一直等，等满 1 分钟记一条
    static void StepLanding(Job j)
    {
        if (Time.unscaledTime < j.NextTry) return;
        j.NextTry = Time.unscaledTime + 0.5f;
        // 联机：要刷给的那个人倒下 / 撤离了，换下一个也到了这一步的
        if (Room.Crowded && !Room.Here(j.Who)) j.Who = Whose(j.E, Singleton<GameWorld>.Instance, out _, !j.E.OnEvent) ?? j.Who;
        var me = j.Who ?? MainPlayer();
        if (!Landed(me)) return;
        var points = AroundPlayer(j.E, me.Position, j.Data.Count);
        if (points.Count == 0)
        {
            // 同伴：玩家站在 AI 地图外（出生在山坡上）时先在他脚边现场补一块地图，补好了下一次就取得到点（别的兵不补，补的路只给同伴走）
            if (j.E.As != null) TrailNav.EnsureAround(me.Position);
            if (j.WaitLogged || Time.unscaledTime - j.WaitSince < 60f) return;
            j.WaitLogged = true;
            Plugin.L.LogInfo($"VisitAPI: story spawn {j.E}: no walkable spot near the player for 60 s; it comes as soon as the player reaches walkable ground.");
            return;
        }
        j.At = me.Position;
        var (zone, core) = Anchor(j.Spawner, j.At);
        if (zone == null) { Plugin.L.LogWarning($"VisitAPI: no bot zone on this map; story spawn {j.E} skipped."); j.Stage = Stage.Done; return; }
        j.Points = points;
        j.Zone = zone;
        j.Core = j.E.As != null ? CompanionCore(points[0], core) : core;
        Launch(j);
    }

    static Player MainPlayer() => Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;

    /// 玩家活着、脚落了地；新手教程图还要等起身动画放完
    static bool Landed(Player me)
    {
        if (me?.HealthController?.IsAlive != true || me.MovementContext?.IsGrounded != true) return false;
        return !IsTutorialMap(Singleton<GameWorld>.Instance?.LocationId) || RaidTriggers.InControl;
    }

    /// 玩家身边取点：先按条目的半径，凑不够放宽到 10、16 米
    static List<Vector3> AroundPlayer(Entry e, Vector3 at, int n)
    {
        var best = new List<Vector3>();
        foreach (var r in new[] { e.Radius, 10f, 16f })
        {
            var pts = PointsAround(at, r, n, e.As != null);
            if (pts.Count > best.Count) best = pts;
            if (best.Count >= n) break;
        }
        return best;
    }

    /// 这一局有没有活着的这个兵种（AI）。`unlessAlive` 用（TalkSpawns 也用）
    internal static bool AliveOf(string role, out string who)
    {
        who = null;
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null) return false;
        foreach (var p in alive)
        {
            if (p == null || !p.IsAI || p.HealthController?.IsAlive != true) continue;
            var r = p.Profile?.Info?.Settings?.Role.ToString();
            if (!string.Equals(r, role, StringComparison.OrdinalIgnoreCase)) continue;
            who = p.Profile?.Info?.Nickname ?? r;
            return true;
        }
        return false;
    }

    static void StepHidden(Job j)
    {
        if (!HiddenFrom(j.Target, j.At) && Time.unscaledTime < j.Deadline) return;
        Deploy(j);
    }

    /// 放兵：没写 at 的这时挑圆心，事件刷兵离事件中心 distance 米、玩家看不见；写了 zones 的在那几个区域里挑。
    /// 开局就刷、没写 at 的没有「触发事件的玩家」，按主玩家这时候的位置和视线挑。位置排进档案，开始逐只激活
    static void Deploy(Job j)
    {
        j.Stage = Stage.Done;
        if (!j.E.HasAt)
        {
            var me = j.Target ?? j.Who ?? MainPlayer();
            var near = j.Target != null ? j.Near : me != null ? me.Position : j.Near;
            var picked = j.E.Zones.Count > 0 ? InZones(j.Spawner, j.E, near, me) : Outside(j.Spawner, near, j.E.DistMin, j.E.DistMax, me);
            // 写的区域名这张图上一个都对不上（换版本改了名之类）就照「从外面突入」挑，别让整条刷不出来、任务卡死
            if (picked == null && j.E.Zones.Count > 0)
            {
                picked = Outside(j.Spawner, near, j.E.DistMin, j.E.DistMax, me);
                if (picked != null) Plugin.L.LogWarning($"VisitAPI: story spawn {j.E}: none of the zones {string.Join(", ", j.E.Zones)} has a usable spawn point; using one {j.E.DistMin:0}-{j.E.DistMax:0} m from the player instead.");
            }
            if (picked == null)
            {
                Plugin.L.LogWarning($"VisitAPI: no spawn spot {j.E.DistMin:0}-{j.E.DistMax:0} m from {near} out of the player's sight"
                    + (j.E.Zones.Count > 0 ? $" in {string.Join(", ", j.E.Zones)}" : "") + $"; event spawn {j.E} skipped.");
                return;
            }
            j.At = picked.Value;
            if (!Place(j, j.Data.Count)) return;
        }
        Launch(j);
    }

    /// 位置排进档案，开始逐只激活（Deploy / StepLanding 共用）
    static void Launch(Job j)
    {
        foreach (var p in j.Points) j.Data.AddPosition(p, j.Core);
        j.Left = Math.Min(j.Points.Count, j.Data.Count);
        if (j.Left <= 0) { Plugin.L.LogWarning($"VisitAPI: story spawn {j.E}: nothing to place ({j.Data.Count} profile(s), {j.Points.Count} spot(s)); skipped."); j.Stage = Stage.Done; return; }
        if (Attacks(j)) j.Rush = StoryRush.NewBatch(j.Target, j.Area, j.E.Leash);
        if (j.E.Walk != null) j.Walk = StoryWalk.NewBatch(j.E, j.Left);
        j.Stage = Stage.Activating;
    }

    static void StepActivating(Job j)
    {
        // ⚠️ 一次只激活一只（整包调一次只出一只），位置按 AddPosition 的队列逐个取
        j.Spawner.ActivateBotFromPool(j.Zone, j.Data, Activated(j), j.Spawner.GetCancelToken(), default(BotSpawnBossAndGroupParams));
        j.Spawned++;
        if (--j.Left > 0) return;
        Plugin.L.LogInfo($"VisitAPI: story spawn: {j.Spawned} x {j.E.Role} near ({j.At.x:0.#}, {j.At.y:0.#}, {j.At.z:0.#}), " + Orders(j));
        j.Stage = Stage.Done;
    }

    static bool Attacks(Job j) => j.E.Attack && j.Target != null;

    static string Orders(Job j) =>
        j.E.Perch != null ? "going up to its spot to lie there." : j.E.Lead != null ? "leading the player along its route."
        : j.E.As != null ? "following the player." : j.E.Walk != null ? "walking its route."
        : Attacks(j) ? "sent at the player." : j.E.Hold ? "holding position." : "on its own patrol.";

    /// 激活回调：守卫原地驻守；带 attack 的登记进 StoryRush；同伴交给 RaidCompanion（跟着玩家走，写了 lead 的带路）；
    /// 趴着的交给 StoryPerch；沿路线走的交给 StoryWalk；`hold: false` 的不管，照原生巡逻。⚠️ 转换后的委托要留在 keep 里，激活是异步的，别让它先被回收
    static Il2CppSystem.Action<BotOwner> Activated(Job j)
    {
        if (j.Activated != null) return j.Activated;
        if (j.E.As != null || j.E.Perch != null || j.E.Walk != null || Attacks(j))
        {
            var e = j.E;
            var batch = j.Rush;
            var walk = j.Walk;
            var who = j.Who;
            j.Activated = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BotOwner>>(new Action<BotOwner>(b =>
            {
                if (e.Perch != null) StoryPerch.Arrived(e, b);
                else if (e.Lead != null) RaidCompanion.Lead(e, b, who);
                else if (e.As != null) RaidCompanion.Arrived(e, b, who);
                else if (walk != null) StoryWalk.Add(walk, b);
                else StoryRush.Add(batch, b);
            }));
            keep.Add(j.Activated);
        }
        else if (!j.E.Hold) j.Activated = free ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BotOwner>>(new Action<BotOwner>(_ => { }));
        else j.Activated = hold ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BotOwner>>(new Action<BotOwner>(Hold));
        return j.Activated;
    }

    /// 战局真正开打、刷兵器有了档案创建器才算就绪。AI 队友（EscortRaid）也用
    internal static BotSpawner ReadySpawner()
    {
        try
        {
            if (!Singleton<AbstractGame>.Instantiated) return null;
            var game = Singleton<AbstractGame>.Instance;
            if (game == null || game.Status != GameStatus.Started) return null;
            if (!Singleton<IBotGame>.Instantiated) return null;
            var spawner = Singleton<IBotGame>.Instance?.BotsController?.BotSpawner;
            return spawner?._botCreator != null ? spawner : null;
        }
        catch { return null; }
    }

    /// 刷兵器有了档案创建器就能开工生成档案，不等开打（读图时 BotsController.Init 之后 _botCreator 就有了）。AI 队友（EscortRaid）用它在读图时就生成；取点、放人照旧等 ReadySpawner（开打）。
    /// ⚠️ 同一次开游戏的第二局起，读图前半段 Singleton<IBotGame> 还是上一局的（原生要到这一局 BotsController.Init 才换），
    /// 它的刷兵器停局时已经 Stop()（_gameEnd、取消令牌都置上了），拿它生成只会回 0 份档案。停掉的不算就绪，等这一局的。
    internal static BotSpawner CreatorSpawner()
    {
        try
        {
            if (!Singleton<IBotGame>.Instantiated) return null;
            var spawner = Singleton<IBotGame>.Instance?.BotsController?.BotSpawner;
            if (spawner?._botCreator == null || Stopped(spawner)) return null;
            return spawner;
        }
        catch { return null; }
    }

    /// 上一局停掉的刷兵器（停局时原生 Stop()：_gameEnd = true、取消令牌取消）
    static bool Stopped(BotSpawner spawner)
    {
        if (spawner._gameEnd) return true;
        try { return spawner.GetCancelToken().IsCancellationRequested; }
        catch { return false; }
    }

    /// 守卫驻点：激活完成就暂停巡逻（原生 PatrollingData.Pause），不被巡逻路线拉走；交战反应仍归 AI 本体。AI 队友到了也先这样站着
    internal static void Hold(BotOwner bot)
    {
        try { bot?.PatrollingData?.Pause(); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not hold a guard at its post: " + e.GetBaseException().Message); }
    }

    /// 对话触发的条目（TalkSpawns 进图时挑）：这张图上写了 `talk` 的。
    internal static List<Entry> TalkEntries(string location) => Pick(location, e => e.TalkLine != null);

    /// 这一局开局就会刷这位同伴（这张图上开局刷的、带 as 的条目，任务门这时就开着）。
    /// 对话那条（TalkSpawns）这一局就不先生成：同一个人不会刷两个，白生成还多领一张票
    internal static bool CompanionAtStart(string name, GameWorld world)
    {
        try
        {
            var location = world?.LocationId;
            foreach (var e in All())
                if (!e.OnEvent && e.Perch == null && string.Equals(e.As, name, StringComparison.Ordinal) && SameMap(e, location) && Whose(e, world, out _, true) != null) return true;
        }
        catch (Exception ex) { Plugin.L.LogWarning("VisitAPI: story spawns unavailable: " + ex.GetBaseException().Message); }
        return false;
    }

    /// 进图时要不要先生成档案：任务门这一局还有可能开（门的任务还没做完，不在档案里 / 锁着 / 可接 / 进行中 / 可交都算）。做完 / 失败了的不白生成
    internal static bool Could(Entry e, GameWorld world)
    {
        if (string.IsNullOrEmpty(e.Quest)) return true;
        var quests = world?.MainPlayer?.Profile?.QuestsData;
        if (quests == null) return true;
        foreach (var q in quests)
            if (q != null && q.Id == e.Quest)
                return q.Status is not (EFT.Quests.EQuestStatus.Success or EFT.Quests.EQuestStatus.Fail or EFT.Quests.EQuestStatus.FailRestartable
                    or EFT.Quests.EQuestStatus.MarkedAsFailed or EFT.Quests.EQuestStatus.Expired);
        return true;
    }

    internal static bool QuestOk(Entry e, GameWorld world, out string why)
    {
        why = null;
        if (string.IsNullOrEmpty(e.Quest)) return true;
        var quests = world?.MainPlayer?.Profile?.QuestsData;
        if (quests == null) { why = "the profile is not readable"; return false; }
        foreach (var q in quests)
        {
            if (q == null || q.Id != e.Quest) continue;
            if (e.Statuses.Count == 0 || e.Statuses.Contains((int)q.Status)) return DoneOk(e, q, world, out why);
            why = $"quest {e.Quest} is {q.Status}";
            return false;
        }
        why = $"quest {e.Quest} is not on this profile yet";
        return false;
    }

    /// `done` / `undone`：门的任务里这些目标都打勾了 / 都还没打勾（读现场进度，本局刚打勾的也算）
    static bool DoneOk(Entry e, EFT.Quests.QuestStatusData q, GameWorld world, out string why)
    {
        why = null;
        foreach (var id in e.Done)
        {
            if (RaidTriggers.ConditionDone(q, world, id)) continue;
            why = $"objective {id} of quest {e.Quest} is not done yet";
            return false;
        }
        foreach (var id in e.Undone)
        {
            if (!RaidTriggers.ConditionDone(q, world, id)) continue;
            why = $"objective {id} of quest {e.Quest} is already done";
            return false;
        }
        return true;
    }

    /// 带路的 `lead.done`：门的任务（条目的 quest）里这些目标都打勾了没有（读现场进度，本局刚打勾的也算）。
    /// 一个都没写 = 不用等；任务不在档案里 / 档案读不到 = 没打勾
    internal static bool ObjectivesDone(Entry e, List<string> ids, GameWorld world) => Objectives(e.Quest, ids ?? NoIds, NoIds, world);

    static readonly List<string> NoIds = new();

    /// 任务 questId 里 done 的目标都打勾了、undone 的都还没打勾（读现场进度，本局刚打勾的也算）。两个都空 = 不用看；
    /// 没写任务 / 任务不在档案里 / 档案读不到 = 不成。带路的 lead.done、战局 NPC 的 done / undone 共用
    internal static bool Objectives(string questId, List<string> done, List<string> undone, GameWorld world)
    {
        if (done.Count == 0 && undone.Count == 0) return true;
        var quests = world?.MainPlayer?.Profile?.QuestsData;
        if (quests == null || string.IsNullOrEmpty(questId)) return false;
        foreach (var q in quests)
        {
            if (q == null || q.Id != questId) continue;
            foreach (var id in done)
                if (!RaidTriggers.ConditionDone(q, world, id)) return false;
            foreach (var id in undone)
                if (RaidTriggers.ConditionDone(q, world, id)) return false;
            return true;
        }
        return false;
    }

    /// 这张图上趴着的条目（StoryPerch 进图时挑出「叫同伴跟上」的那几句）
    internal static List<Entry> PerchEntries(string location) => Pick(location, e => e.Perch != null);

    /// 这张图上的 BOSS 保底条目（StoryKeep）
    internal static List<Entry> KeepEntries(string location) => Pick(location, e => e.Keep != null);

    static List<Entry> Pick(string location, Predicate<Entry> which)
    {
        var list = new List<Entry>();
        try
        {
            foreach (var e in All())
                if (which(e) && SameMap(e, location)) list.Add(e);
        }
        catch (Exception ex) { Plugin.L.LogWarning("VisitAPI: story spawns unavailable: " + ex.GetBaseException().Message); }
        return list;
    }

    /// 这张图上「门一开就刷」的条目（GateSpawns）
    internal static List<Entry> OpenEntries(string location) => Pick(location, e => e.OnOpen);

    /// 这条现在还有没做完的刷兵活（等刷兵器 / 生成档案 / 等点名 / 正在放）：GateSpawns 重刷前看，免得两份一起放出来
    internal static bool Pending(Entry e) => jobs.Exists(x => x.E == e && x.Stage != Stage.Done);

    /// 场上这条刷出来、还活着的有几只
    internal static int AliveFrom(string entryId)
    {
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null || entryId == null) return 0;
        var n = 0;
        foreach (var p in alive)
            if (p != null && p.IsAI && p.HealthController?.IsAlive == true && EntryOf(p.ProfileId) == entryId) n++;
        return n;
    }

    /// 场上这条刷出来、还活着的里离 from 最近的那个人（perch.watch 瞄着用）；一个都没有给 null
    internal static Player NearestFrom(string entryId, Vector3 from)
    {
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null || entryId == null) return null;
        Player best = null;
        var bestD = float.MaxValue;
        foreach (var p in alive)
        {
            if (p == null || !p.IsAI || p.HealthController?.IsAlive != true || EntryOf(p.ProfileId) != entryId) continue;
            var d = (p.Position - from).sqrMagnitude;
            if (d < bestD) { bestD = d; best = p; }
        }
        return best;
    }

    /// 这张图上写了 `leave` 的条目（StoryLeave）。没写 id / 门没写任务的不算（不然门永远开着，一刷出来就走）
    internal static List<Entry> LeaveEntries(string location) =>
        Pick(location, e => e.Leave != null && e.Id != null && !string.IsNullOrEmpty(e.Leave.Quest));

    /// 这条的时段门（判法见 Shared.InHours）。GateSpawns 也用
    internal static bool HoursOk(Entry e, GameWorld world) => InHours(e.HourFrom, e.HourTo, world);

    // ───────────────────────── 取点 ─────────────────────────

    /// 圆内取点：随机点 → 边界（锁门线）→ 导航网格吸附 → 吸附后再验边界 + 同一层楼 → 点距够远。
    /// ⚠️ 以圆心处的地面高度为基准，高差超 1.2 米的不要（吸附会把点拉到楼下）；楼梯间这类窄地方凑不够人数时再放宽一轮（±1.8 米 / 间距 0.7 米）。
    /// patches = 能不能取在现场补的地图上（只有同伴 / 队友能；别的兵取在补的路上就能顺着它走到玩家跟前）
    static List<Vector3> Points(Entry e, Vector3 at, int count, bool patches)
    {
        var pts = new List<Vector3>();
        var mask = patches ? NavMesh.AllAreas : TrailNav.NativeMask;
        var floorY = NavMesh.SamplePosition(at, out var centre, 3f, mask) ? centre.position.y : at.y;
        foreach (var (height, gap) in new[] { (1.2f, 1.2f), (1.8f, 0.7f) })
            for (var i = 0; i < 48 && pts.Count < count; i++)
            {
                var c = UnityEngine.Random.insideUnitCircle * e.Radius;
                var cand = at + new Vector3(c.x, 0f, c.y);
                if (!InBounds(e, cand)) continue;
                if (!NavMesh.SamplePosition(cand, out var hit, 2f, mask)) continue;
                var p = hit.position;
                if (!InBounds(e, p) || Mathf.Abs(p.y - floorY) > height || TooClose(pts, p, gap)) continue;
                pts.Add(p);
            }
        return pts;
    }

    /// 没有边界的圆内取点（同一层楼、点距的规矩同 Points）。AI 队友 / 同伴在玩家身边取点用；patches 见 Points
    internal static List<Vector3> PointsAround(Vector3 at, float radius, int count, bool patches = true) => Points(new Entry { Radius = radius }, at, count, patches);

    static bool InBounds(Entry e, Vector3 v) =>
        (!e.MinX.HasValue || v.x >= e.MinX.Value) && (!e.MaxX.HasValue || v.x <= e.MaxX.Value) &&
        (!e.MinZ.HasValue || v.z >= e.MinZ.Value) && (!e.MaxZ.HasValue || v.z <= e.MaxZ.Value);

    static bool TooClose(List<Vector3> pts, Vector3 p, float gap)
    {
        foreach (var q in pts) if ((q - p).sqrMagnitude < gap * gap) return true;
        return false;
    }

    /// 从 eye 到点 p（抬高 1.4 米，人站着的胸口）之间有墙 / 地形挡着。StoryKeep 挑看不见的补刷点也用
    internal static bool Hidden(Vector3 eye, Vector3 p) =>
        Physics.Linecast(eye, p + Vector3.up * 1.4f, LayersMaskController.HighPolyWithTerrainMask);

    /// 联机时别的真人离刷兵点这么远（米）就不管他看不看得见
    const float MateSight = 150f;

    /// 从 eye（要刷给的那个人）看不见点 p；联机时房间里别的真人 150 米内也都看不见
    static bool Unseen(Vector3 eye, Vector3 p)
    {
        if (!Hidden(eye, p)) return false;
        if (!Room.Crowded) return true;
        foreach (var o in Room.People(Singleton<GameWorld>.Instance))
        {
            var at = o.Position + Vector3.up * 1.5f;
            if ((p - at).sqrMagnitude < MateSight * MateSight && !Hidden(at, p)) return false;
        }
        return true;
    }

    /// 从玩家眼睛看不见点 p（包里的坐标是相机高度，先贴到地面）
    static bool HiddenFrom(Player target, Vector3 p)
    {
        if (target == null) return true;
        try
        {
            if (NavMesh.SamplePosition(p, out var floor, 3f, NavMesh.AllAreas)) p = floor.position;
            return Unseen(target.Position + Vector3.up * 1.5f, p);
        }
        catch { return true; }
    }

    /// 「从外面突入」的圆心：原生刷兵点里离 near 在 min～max 米之间、从玩家眼睛看不见的那些里挑最近的；
    /// 原生点都不合适就在同一圈距离里随机找导航网格点（同样要看不见）。都没有返回 null。
    static Vector3? Outside(BotSpawner spawner, Vector3 near, float min, float max, Player target)
    {
        var eye = (target != null ? target.Position : near) + Vector3.up * 1.5f;
        bool InRing(Vector3 p) { var d = new Vector3(p.x - near.x, 0f, p.z - near.z).magnitude; return d >= min && d <= max; }
        Vector3? best = null;
        var bestD = float.MaxValue;
        foreach (var (_, p, _) in SpawnPoints(spawner))
        {
            if (!InRing(p) || !Unseen(eye, p)) continue;
            var d = (p - near).sqrMagnitude;
            if (d < bestD) { bestD = d; best = p; }
        }
        if (best.HasValue) return best;
        for (var i = 0; i < 64; i++)
        {
            var c = UnityEngine.Random.insideUnitCircle.normalized * UnityEngine.Random.Range(min, max);
            if (!NavMesh.SamplePosition(near + new Vector3(c.x, 0f, c.y), out var hit, 6f, TrailNav.NativeMask)) continue;   // 不取在现场补的地图上
            if (InRing(hit.position) && Unseen(eye, hit.position)) return hit.position;
        }
        return null;
    }

    /// `zones` 的条目：只在这几个原生区域的刷兵点里挑，离玩家至少 distance.min 米、从玩家眼睛看不见的里随机挑一个（挑最近的会总是同一个点）；
    /// 都看得见就挑离玩家最远的那个。区域名对不上原生的一个都没有返回 null。
    static Vector3? InZones(BotSpawner spawner, Entry e, Vector3 near, Player target)
    {
        var eye = (target != null ? target.Position : near) + Vector3.up * 1.5f;
        var hidden = new List<Vector3>();
        Vector3? farthest = null;
        var farD = -1f;
        foreach (var (z, p, _) in SpawnPoints(spawner))
        {
            if (z?.NameZone == null || !e.Zones.Exists(n => string.Equals(n, z.NameZone, StringComparison.OrdinalIgnoreCase))) continue;
            var d = new Vector3(p.x - near.x, 0f, p.z - near.z).magnitude;
            if (d > farD) { farD = d; farthest = p; }
            if (d >= e.DistMin && Unseen(eye, p)) hidden.Add(p);
        }
        if (hidden.Count > 0) return hidden[UnityEngine.Random.Range(0, hidden.Count)];
        if (farthest != null) Plugin.L.LogInfo($"VisitAPI: story spawn {e}: every spawn point in {string.Join(", ", e.Zones)} is in the player's sight or too close; using the farthest ({farD:0} m).");
        return farthest;
    }

    /// 全部区域的全部原生刷兵点：(区域, 点位, CorePointId)。StoryKeep 挑玩家看不见的补刷点也用
    internal static IEnumerable<(BotZone zone, Vector3 pos, int core)> SpawnPoints(BotSpawner spawner)
    {
        var zones = spawner._allBotZones;
        if (zones == null) yield break;
        foreach (var z in zones)
        {
            var markers = z?.SpawnPointMarkers;
            if (markers == null) continue;
            foreach (var m in markers)
            {
                var sp = m?.SpawnPoint;
                if (sp != null) yield return (z, sp.Position, sp.CorePointId);
            }
        }
    }

    /// 选锚点：在全部区域的刷兵点里找离圆心最近的那一个，用它的区域 + CorePointId。AI 队友也用。
    /// ⚠️ 必须按刷兵点位找，不能按区域物体的 transform 找「最近区域」：很多区域的原点和实际范围不在一处，守卫会被锚到很远的区域、顺着巡逻路线走掉。
    internal static (BotZone zone, int core) Anchor(BotSpawner spawner, Vector3 at)
    {
        BotZone best = null;
        var core = 0;
        var bestD = float.MaxValue;
        foreach (var (z, p, c) in SpawnPoints(spawner))
        {
            var d = (p - at).sqrMagnitude;
            if (d < bestD) { bestD = d; best = z; core = c; }
        }
        return (best, core);
    }

    // ───────────────────────── 取数据 ─────────────────────────

    /// 读服务端回的全部刷兵条目：一条坏了只跳过这一条，整个读不动读到多少算多少
    static List<Entry> Parse(string json)
    {
        var list = new List<Entry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // SPT 把结果包在 {"data": …} 里
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in root.EnumerateArray())
            {
                try
                {
                    var e = Read(el);
                    if (e == null) continue;
                    e.Key = e.Id ?? "#" + list.Count;
                    list.Add(e);
                }
                catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: story spawn {ZoneSource.IdOf(el)} could not be read, skipped: {ex.GetBaseException().Message}"); }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: /visitapi/spawns could not be parsed: " + e.GetBaseException().Message); }
        return list;
    }

    /// 读一条 spawns JSON：map / quest / role / difficulty / min / max / radius / minX maxX minZ maxZ / statuses / hours{from,to} / at{x,y,z}，其余字段见 ReadEvent 及它往下的几个函数
    static Entry Read(JsonElement t)
    {
        if (t.ValueKind != JsonValueKind.Object) return null;
        var e = new Entry
        {
            Map = Str(t, "map"),
            Quest = Str(t, "quest"),
            Role = Str(t, "role"),
            Difficulty = Str(t, "difficulty") ?? "normal",
            Min = Int(t, "min") ?? 1,
            Radius = Num(t, "radius") ?? 4f,
            MinX = Num(t, "minX"), MaxX = Num(t, "maxX"),
            MinZ = Num(t, "minZ"), MaxZ = Num(t, "maxZ")
        };
        e.Max = Int(t, "max") ?? e.Min;
        if (t.TryGetProperty("statuses", out var st) && st.ValueKind == JsonValueKind.Array)
            foreach (var s in st.EnumerateArray())
                if (s.ValueKind == JsonValueKind.Number) e.Statuses.Add((int)Math.Round(s.GetDouble()));
        if (t.TryGetProperty("hours", out var h) && h.ValueKind == JsonValueKind.Object)
        {
            e.HourFrom = Num(h, "from");
            e.HourTo = Num(h, "to");
        }
        if (t.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Object)
        {
            e.At = Vec(Num(at, "x") ?? 0f, Num(at, "y") ?? 0f, Num(at, "z") ?? 0f);
            e.HasAt = true;
        }
        var onTalk = ReadEvent(t, e);
        ReadM26(t, e);
        return Valid(e, onTalk) ? e : null;
    }

    /// 读 id、on（"event" / "talk" / "open"）、attack、talk{line}、distance{min,max}。返回写的是不是 on: "talk"（Valid 查它有没有台词）
    static bool ReadEvent(JsonElement t, Entry e)
    {
        e.Id = Str(t, "id");
        var on = Str(t, "on");
        var onTalk = string.Equals(on, "talk", StringComparison.OrdinalIgnoreCase);
        e.OnOpen = string.Equals(on, "open", StringComparison.OrdinalIgnoreCase);   // 门一开就刷的开局不排队，归 GateSpawns
        e.OnEvent = onTalk || e.OnOpen || string.Equals(on, "event", StringComparison.OrdinalIgnoreCase);
        e.Attack = t.TryGetProperty("attack", out var a) && a.ValueKind == JsonValueKind.True;
        if (onTalk && t.TryGetProperty("talk", out var talk) && talk.ValueKind == JsonValueKind.Object)
            e.TalkLine = Str(talk, "line");
        ReadM20(t, e);
        if (!t.TryGetProperty("distance", out var d) || d.ValueKind != JsonValueKind.Object) return onTalk;
        e.DistMin = Num(d, "min") ?? e.DistMin;
        e.DistMax = Num(d, "max") ?? e.DistMax;
        return onTalk;
    }

    /// 读 as（同伴名）、creditKills、unlessAlive、zones、hold、near
    static void ReadM20(JsonElement t, Entry e)
    {
        e.As = Str(t, "as");
        e.UnlessAlive = t.TryGetProperty("unlessAlive", out var u) && u.ValueKind == JsonValueKind.True;
        e.Hold = !(t.TryGetProperty("hold", out var h) && h.ValueKind == JsonValueKind.False);
        e.NearPlayer = string.Equals(Str(t, "near"), "player", StringComparison.OrdinalIgnoreCase);
        Strings(t, "zones", e.Zones);
        Strings(t, "creditKills", e.CreditKills);
        ReadM23(t, e);
    }

    /// 读 done / undone（目标打勾了 / 没打勾门才开）、perch（趴在 at 那一点上）、join{line}（对话走到那句叫同伴跟上）、keep{refreshOnTalk}（原版 BOSS 保底）
    static void ReadM23(JsonElement t, Entry e)
    {
        Strings(t, "done", e.Done);
        Strings(t, "undone", e.Undone);
        if (t.TryGetProperty("join", out var join) && join.ValueKind == JsonValueKind.Object) e.JoinLine = Str(join, "line");
        if (t.TryGetProperty("perch", out var p) && p.ValueKind == JsonValueKind.Object) e.Perch = ReadPerch(p);
        if (t.TryGetProperty("keep", out var k) && k.ValueKind == JsonValueKind.Object)
        {
            e.Keep = new StoryKeep.Spec();
            Strings(k, "refreshOnTalk", e.Keep.RefreshOnTalk);
        }
    }

    /// 趴着 / 蹲着守一个点的写法（`perch`，带路终点 `lead.end` 也用）：aim{x,y,z}（枪口对着哪）、range（还手射程）、spare（这些兵种不打）、
    /// followVar（「这一局跟上了没有」的变量）、pose（`crouch` 蹲着；不写 = 趴着）、watch（那条刷兵刷出来的人在图上时瞄着离同伴最近的那只）
    static StoryPerch.Spec ReadPerch(JsonElement p)
    {
        var s = new StoryPerch.Spec { Range = Num(p, "range") ?? 400f };
        if (p.TryGetProperty("aim", out var aim) && aim.ValueKind == JsonValueKind.Object)
        {
            s.Aim = Vec(Num(aim, "x") ?? 0f, Num(aim, "y") ?? 0f, Num(aim, "z") ?? 0f);
            s.HasAim = true;
        }
        Strings(p, "spare", s.Spare);
        s.FollowVar = Str(p, "followVar");
        s.Crouch = string.Equals(Str(p, "pose"), "crouch", StringComparison.OrdinalIgnoreCase);
        s.Watch = Str(p, "watch");
        return s;
    }

    /// 读 lead 和 walk（服务端 SpawnRouter 已把 `route` 名字换成包里 routes\ 那条路线的点 `points`）：
    /// `lead: { route, points, done?, wait?, resume?, end?, meet?, range?, arrivedVar? }`：同伴带路（等 done 里的目标都打勾、对话关了才出发；玩家落后 wait 米停下等，跟到 resume 米内接着走；
    /// 到终点按 end 蹲 / 趴着守；meet = 还没会合、玩家不在身边就先走到玩家身边；range = 带路时只打这么近的，默认 40 米）。
    /// `walk: { route, points, speed?, gap?, hide?, doneVar? }`：这一队沿路线走（档位 speed、一只隔 gap 秒出发），走到头等玩家看不见（最多 hide 秒）再离开地图。
    static void ReadM26(JsonElement t, Entry e)
    {
        if (t.TryGetProperty("lead", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            e.Lead = new EscortFollow.LeadSpec
            {
                Route = Str(l, "route"), Points = Route(l), Wait = Num(l, "wait") ?? 15f, Resume = Num(l, "resume") ?? 8f, ArrivedVar = Str(l, "arrivedVar"),
                Meet = l.TryGetProperty("meet", out var meet) && meet.ValueKind == JsonValueKind.True, Range = Num(l, "range") ?? 40f
            };
            Strings(l, "done", e.Lead.Done);
            e.Lead.End = l.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.Object ? ReadPerch(end) : new StoryPerch.Spec { Crouch = true };
            ClampResume(e);
        }
        if (t.TryGetProperty("walk", out var w) && w.ValueKind == JsonValueKind.Object)
            e.Walk = new StoryWalk.Spec
            {
                Route = Str(w, "route"), Points = Route(w), Speed = Num(w, "speed") ?? 0.7f,
                Gap = Num(w, "gap") ?? 2.5f, Hide = Num(w, "hide") ?? 30f, DoneVar = Str(w, "doneVar")
            };
        ReadM26Stage2(t, e);
    }

    /// lead 的 resume 要比 wait 小（不然玩家落在两者之间时同伴每一拍都在「等 ↔ 走」之间来回翻）：写反了夹成 wait 的一半、点名报一次（表是服务端合好的，只报得出 id / 地图 / 路线）。
    /// ⚠️ 读包在后台线程：只用托管的算术
    static void ClampResume(Entry e)
    {
        var lead = e.Lead;
        if (lead.Resume < lead.Wait) return;
        var written = lead.Resume;
        lead.Resume = lead.Wait / 2f;
        WarnOnce("spawn-lead-resume-" + e.Id + "@" + e.Map, $"story spawn {e.Id ?? "(no id)"} on {e.Map} (route '{lead.Route}'): "
            + $"lead.resume {written:0.#} m must be less than lead.wait {lead.Wait:0.#} m; using {lead.Resume:0.#} m.");
    }

    /// 读 `leash`（米，冲向玩家时离玩家这么远不算在打）、`creditPlayer`（被谁打死都算玩家的）、`remaining`、
    /// `leave: { quest, statuses?, done?, undone? }`（这个门一开，这条刷出来的人离开地图；门的写法同条目自己的）
    static void ReadM26Stage2(JsonElement t, Entry e)
    {
        e.Leash = Num(t, "leash") ?? 0f;
        e.CreditPlayer = t.TryGetProperty("creditPlayer", out var c) && c.ValueKind == JsonValueKind.True;
        e.Remaining = Str(t, "remaining");
        if (!t.TryGetProperty("leave", out var l) || l.ValueKind != JsonValueKind.Object) return;
        e.Leave = new Entry { Quest = Str(l, "quest") };
        if (l.TryGetProperty("statuses", out var st) && st.ValueKind == JsonValueKind.Array)
            foreach (var s in st.EnumerateArray())
                if (s.ValueKind == JsonValueKind.Number) e.Leave.Statuses.Add((int)Math.Round(s.GetDouble()));
        Strings(l, "done", e.Leave.Done);
        Strings(l, "undone", e.Leave.Undone);
    }

    /// 路线的点（服务端写进来的 `points: [[x, y, z], …]`）；没有 / 写坏的点跳过
    static List<Vector3> Route(JsonElement o)
    {
        var list = new List<Vector3>();
        if (!o.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array) return list;
        foreach (var p in pts.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 3) continue;
            var c = new float[3];
            var ok = true;
            for (var i = 0; i < 3; i++)
            {
                var v = p[i];
                if (v.ValueKind != JsonValueKind.Number) { ok = false; break; }
                c[i] = (float)v.GetDouble();
            }
            if (ok) list.Add(Vec(c[0], c[1], c[2]));
        }
        return list;
    }

    /// 读包时（后台线程，Prefetch 的 Task.Run）造坐标：先建一个空的再填 x / y / z（这几个是普通字段）。RaidNpcs 的静态坐标也用它（那个类的静态字段第一次是在后台线程被碰到的）。
    /// ⚠️ 不用 new Vector3(x, y, z)：interop 里它的构造函数是调进游戏引擎的（il2cpp_runtime_invoke），后台线程不能碰引擎。
    internal static Vector3 Vec(float x, float y, float z)
    {
        var v = default(Vector3);
        v.x = x;
        v.y = y;
        v.z = z;
        return v;
    }

    static bool Valid(Entry e, bool onTalk)
    {
        if (string.IsNullOrEmpty(e.Map) || string.IsNullOrEmpty(e.Role))
        {
            Plugin.L.LogWarning("VisitAPI: a story spawn entry is missing map or role, skipped.");
            return false;
        }
        if (onTalk && (e.TalkLine == null || e.Id == null))
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {e} is `on: talk` but has no id or its dialogue node was not found on the server (see the server log), skipped.");
            return false;
        }
        if (e.OnOpen && e.Id == null)
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {e} is `on: open` but has no id, skipped.");
            return false;
        }
        if (e.Leave != null && (e.Id == null || string.IsNullOrEmpty(e.Leave.Quest)))
            Plugin.L.LogWarning($"VisitAPI: story spawn {e}: 'leave' needs the entry's id and a quest; they will not leave.");
        if (e.Perch != null && !e.HasAt)
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {e} has 'perch' but no 'at' (where she lies), skipped.");
            return false;
        }
        if (e.Perch != null && e.As != null && e.JoinLine == null)
            Plugin.L.LogWarning($"VisitAPI: story spawn {e}: 'join' is missing or its dialogue node was not found on the server (see the server log); she stays where she lies.");
        if (!ValidM26(e)) return false;
        // 开局就刷的条目没写 at 就不知道刷在哪；事件条目可以不写（从事件中心外围挑）；
        // `near: player`（刷在玩家身边）、`zones`（在那几个原生区域里挑玩家看不见的点）也不用写；保底条目（keep）不刷兵、不用写
        if (e.HasAt || e.OnEvent || e.NearPlayer || e.Zones.Count > 0 || e.Keep != null) return true;
        Plugin.L.LogWarning($"VisitAPI: story spawn {e} has no 'at', 'near' or 'zones' and is not an 'on: event' or 'keep' entry, skipped.");
        return false;
    }

    /// 带路的要写 `as`（它是同伴）、不能同时趴着；沿路线走的一队不能同时写 `as` / `perch`；带路 / 沿路线走的路线要有至少 2 个点（路线名写错时服务端日志会说找不到）
    static bool ValidM26(Entry e)
    {
        if (e.Lead != null && (e.As == null || e.Perch != null))
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {e} has 'lead' but no 'as' (or also 'perch'); a guide must be a companion that walks, skipped.");
            return false;
        }
        // 同时写了的：到了归同伴 / 趴点，沿路线那一队却照样建了，空等 90 秒后假报走完
        if (e.Walk != null && (e.As != null || e.Perch != null))
        {
            Plugin.L.LogWarning($"VisitAPI: story spawn {e} has 'walk' and also 'as' or 'perch'; a walking squad is neither a companion nor perched, skipped.");
            return false;
        }
        var points = e.Lead?.Points ?? e.Walk?.Points;
        if (points == null || points.Count >= 2) return true;
        var route = e.Lead?.Route ?? e.Walk?.Route;
        Plugin.L.LogWarning($"VisitAPI: story spawn {e}: its route '{route}' has {points.Count} point(s) (not found in the pack's routes\\ folder? see the server log), skipped.");
        return false;
    }

    /// 整数宽松读：写成 2.0 / 2e0 也认（四舍五入），`GetInt32` 遇小数会抛
    static int? Int(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (int)Math.Round(v.GetDouble()) : null;
}
