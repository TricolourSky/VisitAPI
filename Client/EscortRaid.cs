using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Communications;
using EFT.UI;
using Il2CppInterop.Runtime;
using SPTushonka.Common.Http;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Str：读包 JSON；IsTutorialMap：新手教程图；Alive：兵活着没

namespace VisitAPI.Client;

/// 进图会合（只在 PMC 局）：后台问服务端 /visitapi/escort/raid 有没有单，有就读图期间生成档案（要一分钟上下）、改代号、换外观（EscortLooks），等开打且玩家落地后在他身边取点逐只激活、交给 EscortFollow；
/// 到齐后右上角提示、服务端 /consume 清订单（本局和菜单档案的变量也清）。RaidWatcher 调 Begin / Tick / Clear；战局同伴（RaidCompanion）也借这里登记（Enlist / Join）。
/// 敌我归 EscortGuard（靠这里登记的档案 id、本人和组认人），到齐后每 5 秒请它对一次账。
/// 联机：AI 队友只在自己当房主时来；战局同伴可以跟着队友（Join 的 who），这一队一次只认一个主人（owner）。
static class EscortRaid
{
    enum Stage { Idle, Asking, Waiting, Building, Dressing, Placing, Activating, Arriving }

    /// 等刷兵器、生成档案的时限同剧情刷兵（StorySpawns）
    const float ReadyTimeout = 90f;
    const float BuildTimeout = 300f;
    /// 玩家身边一直取不到点（站在没有 AI 能走的地面）：这么多秒后记一条日志，接着等；每隔 PlaceEvery 秒试一次取点。
    const float PlaceWaitLog = 60f, PlaceEvery = 0.5f;
    /// 发出去的激活最多等多久（原生异步装模型、建大脑）
    const float ArriveTimeout = 20f;
    /// 取点半径（米）：6 米内凑不够站位就放宽到 10、16 米
    static readonly float[] Radii = { 6f, 10f, 16f };
    /// 到齐以后多久和别的组对一次敌我账（EscortGuard.Reconcile）
    const float ReconcileEvery = 5f;

    static Stage stage;
    static float deadline, started;
    static Player owner;
    static Task<string> ask, consume;
    static int count, left, sent;
    static string role, difficulty;
    static readonly List<string> names = new();
    /// 和同伴同一阵营的兵种（pack.json escort.allies，不分大小写）：同伴不和它们互打
    static readonly HashSet<string> allies = new(StringComparer.OrdinalIgnoreCase);
    static BotSpawner spawner;
    static Il2CppSystem.Threading.Tasks.Task<BotCreationData> build;
    static BotCreationData data;
    static BotZone zone;
    /// 这一局刷的同伴的档案 id（生成好就登记，EscortGuard 靠它认组）
    static readonly HashSet<string> ids = new();
    static readonly List<BotOwner> arrived = new();
    /// 到了的同伴本人、它们那一组（原生指针）：规则补丁每次判敌我都要查，比对指针比读档案 id 便宜
    static readonly HashSet<IntPtr> players = new(), groups = new();
    static float nextReconcile, nextPlace;
    static bool placeWaitLogged;
    /// 到齐以后记一条「它们把玩家当什么」：等原生把敌我名单填上（刚到那一刻三张表全空），最晚到齐后 15 秒
    static bool describe;
    static float describeBy;
    static Il2CppSystem.Action<BotOwner> onActivated;
    /// 开打（GameStatus.Started）的时刻，还没开打 = -1（日志用）；生成中下一次记进度的时刻
    static float raidStartedAt = -1f, nextProgress;
    /// 这一批是读图期间开工的；读图时那一批没成、已退回「开打后再生成」
    static bool early, retried;
    /// 这一局的地图（新手教程图要等起身动画放完才放人）
    static string location;

    /// 这一局有同伴（没有时 EscortGuard 直接放行原生）
    public static bool Active => ids.Count > 0;

    /// 同伴护着的那个玩家
    public static Player Owner => owner;

    public static bool IsEscortProfile(string id) => id != null && ids.Contains(id);

    public static bool IsEscortPlayer(IntPtr player) => player != IntPtr.Zero && players.Contains(player);

    public static bool IsEscortGroup(IntPtr group) => group != IntPtr.Zero && groups.Contains(group);

    /// 和同伴同一阵营：兵种在 escort.allies 里的照原生，不互打（没配 = 谁都不算）。
    public static bool SameFaction(WildSpawnType? other) => other.HasValue && allies.Contains(other.Value.ToString());

    /// 进战局时 RaidWatcher 调：PMC 局才问服务端订单。
    public static void Begin(GameWorld world)
    {
        Clear();
        if (Room.Joined || Room.Headless) return;
        owner = world?.MainPlayer;
        location = world?.LocationId ?? "";
        if (owner == null || owner.Side == EPlayerSide.Savage || location.IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0) return;
        ask = Task.Run(() => RequestHandler.GetJson("/visitapi/escort/raid"));
        stage = Stage.Asking;
    }

    /// 出战局时 RaidWatcher 调。清订单的回包不丢：Tick 不跑了也由 TickEverywhere 收尾。
    public static void Clear()
    {
        stage = Stage.Idle;
        owner = null;
        ask = null;
        build = null;
        data = null;
        spawner = null;
        zone = null;
        count = left = sent = 0;
        describe = placeWaitLogged = false;
        nextPlace = nextProgress = 0f;
        raidStartedAt = -1f;
        early = retried = false;
        names.Clear();
        allies.Clear();
        ids.Clear();
        arrived.Clear();
        players.Clear();
        groups.Clear();
        EscortFollow.Clear();
        EscortLooks.Clear();
    }

    /// RaidWatcher 在战局里每 0.25 秒调：推进刷人的阶段；到齐以后每 5 秒和别的组对一次敌我账。
    public static void Tick()
    {
        if (raidStartedAt < 0f && StorySpawns.ReadySpawner() != null) raidStartedAt = Time.unscaledTime;   // 记下开打那一刻
        try { Step(); }
        catch (Exception e) { Fail($"{stage} failed: {e.GetBaseException().Message}"); }
        if (arrived.Count == 0 || Time.unscaledTime < nextReconcile) return;
        nextReconcile = Time.unscaledTime + ReconcileEvery;
        EscortGuard.Reconcile(owner, arrived);
        if (!describe || !EscortGuard.Filled(arrived) && Time.unscaledTime < describeBy) return;
        describe = false;
        Plugin.L.LogInfo("VisitAPI: AI teammates: " + EscortGuard.Describe(arrived, owner));
    }

    static void Step()
    {
        switch (stage)
        {
            case Stage.Asking: StepAsking(); return;
            case Stage.Waiting: StepWaiting(); return;
            case Stage.Building: StepBuilding(); return;
            case Stage.Dressing: StepDressing(); return;
            case Stage.Placing: StepPlacing(); return;
            case Stage.Activating: StepActivating(); return;
            case Stage.Arriving: StepArriving(); return;
        }
    }

    /// RaidWatcher 不管在不在战局都调：清订单的回包到了就抄进本地档案（出局时回包还在路上也不丢）。
    public static void TickEverywhere()
    {
        if (consume != null && consume.IsCompleted) FinishConsume();
    }

    static void Fail(string why)
    {
        stage = Stage.Idle;
        Plugin.L.LogWarning($"VisitAPI: AI teammates not spawned: {why}; the order stays for the next raid.");
    }

    static void Warn(string key, string message) => Shared.WarnOnce("EscortRaid." + key, message);

    // ───────────────────────── 一步步推 ─────────────────────────

    static void StepAsking()
    {
        if (!ask.IsCompleted) return;
        var t = ask;
        ask = null;
        stage = Stage.Idle;
        if (!ReadOrder(t.Result)) return;
        Plugin.L.LogInfo($"VisitAPI: AI teammate order: {count} x {role} ({string.Join(", ", names)}), {EscortLooks.Count} with a custom look; waiting for the bot system.");
        deadline = Time.unscaledTime + ReadyTimeout;
        stage = Stage.Waiting;
    }

    /// 刷兵器有了档案创建器就按兵种 / 难度一组生成 N 个档案（不等开打；放人要等开打，见 StepPlacing）。
    /// 读图时开工的那一批没生成出来的，退回等开打再生成一次（early / retried）。
    static void StepWaiting()
    {
        spawner = retried ? StorySpawns.ReadySpawner() : StorySpawns.CreatorSpawner();
        if (spawner == null)
        {
            // ⚠️ 没开打不算时间：FIKA 房主点了「启动战局」以后才有刷兵器，等人等多久都有可能
            if (!Room.Started()) { deadline = Time.unscaledTime + ReadyTimeout; return; }
            if (Time.unscaledTime > deadline) Fail($"the bot system was not ready after {ReadyTimeout:0} s");
            return;
        }
        WildSpawnType botRole;
        try { botRole = (WildSpawnType)Enum.Parse(typeof(WildSpawnType), role, true); }
        catch { Fail($"bot role '{role}' does not exist in this game"); return; }
        var dif = Enum.TryParse(difficulty, true, out BotDifficulty d) ? d : BotDifficulty.normal;
        var spawnParams = new BotSpawnParams { ShallBeGroup = new ShallBeGroupParams(true, false, count) };
        var profileData = new GetProfileDataParams(EPlayerSide.Savage, botRole, dif, 0f, spawnParams, true);
        build = BotCreationData.Create(profileData.Cast<IGetProfileData>(), spawner._botCreator, count, spawner.Cast<ITokenGetter>());
        started = Time.unscaledTime;
        deadline = started + BuildTimeout;
        early = raidStartedAt < 0f;
        stage = Stage.Building;
        Plugin.L.LogInfo($"VisitAPI: AI teammates: build started {SinceRaidStart()}.");
    }

    static void StepBuilding()
    {
        if (!build.IsCompleted)
        {
            if (Time.unscaledTime > deadline) Fail($"their profiles did not generate within {BuildTimeout:0} s");
            else LogProgress();
            return;
        }
        if (build.IsFaulted || build.IsCanceled || build.Result == null)
        {
            BuildFailed(build.IsFaulted ? build.Exception?.GetBaseException()?.Message ?? "faulted" : build.IsCanceled ? "cancelled" : "no result");
            return;
        }
        // ⚠️ 原生拿已取消的令牌生成时不抛、回一份空的：0 份也算没生成出来，不然 StepPlacing 一直等着取 0 个点
        if (build.Result.Count == 0) { BuildFailed("0 profiles came back"); return; }
        data = build.Result;
        Rename();
        Plugin.L.LogInfo($"VisitAPI: AI teammates: {data.Count} profile(s) ready after {Time.unscaledTime - started:0} s.");
        if (EscortLooks.Dress(data.Profiles)) stage = Stage.Dressing;
        else ToPlacing();
    }

    /// 换了外观的等新模型加载完（失败 / 超时 EscortLooks 自己换回原样）再取点放人。
    static void StepDressing()
    {
        if (EscortLooks.Ready()) ToPlacing();
    }

    /// 档案没生成出来。读图期间开工的（刷兵器那时也许没准备好）退回开打后再生成一次；开打后生成的还失败才放弃（订单留到下一局）。
    static void BuildFailed(string why)
    {
        if (!early || retried) { Fail("their profiles did not generate: " + why); return; }
        retried = true;
        Plugin.L.LogWarning($"VisitAPI: AI teammates: the build started while the map was loading did not finish ({why}); trying again once the raid has started.");
        deadline = Time.unscaledTime + ReadyTimeout;
        stage = Stage.Waiting;
    }

    /// 生成中每 5 秒记一次原生在忙什么：档案在路上几份（ProfilesLoadingProcess）、装备包还在加载几个（BundlesLoading）。
    static void LogProgress()
    {
        if (Time.unscaledTime < nextProgress) return;
        nextProgress = Time.unscaledTime + 5f;
        try
        {
            var bundles = spawner?._botCreator?.TryCast<BotCreatorClient>()?.BundlesLoading;
            Plugin.L.LogInfo($"VisitAPI: AI teammates: still building after {Time.unscaledTime - started:0} s ({SinceRaidStart()}; "
                + $"profiles loading {BotCreationData.ProfilesLoadingProcess}, bundles loading {(bundles.HasValue ? bundles.Value.ToString() : "?")}).");
        }
        catch (Exception e) { Warn("progress", "could not read the AI teammate build progress: " + e.GetBaseException().Message); }
    }

    /// 日志用：「还在读图」/「开打后 N 秒」
    static string SinceRaidStart() =>
        raidStartedAt < 0f ? "while the map is still loading" : $"{Time.unscaledTime - raidStartedAt:0} s after the raid started";

    /// 可以取点放人了：开打了（StorySpawns.ReadySpawner 要 GameStatus.Started）、玩家脚落了地；新手教程图再等到玩家能动（RaidTriggers.InControl）。
    static bool Landed()
    {
        if (StorySpawns.ReadySpawner() == null) return false;
        // 玩家已经倒下（死后到原生停局还有几秒）：不放人、不用掉订单
        if (owner?.HealthController != null && !owner.HealthController.IsAlive) return false;
        if (owner?.MovementContext != null && !owner.MovementContext.IsGrounded) return false;
        return !IsTutorialMap(location) || RaidTriggers.InControl;
    }

    static void ToPlacing()
    {
        deadline = Time.unscaledTime + PlaceWaitLog;
        stage = Stage.Placing;
    }

    /// 档案改成代号（和好友名单、队伍栏同一个名字），并登记档案 id。
    static void Rename()
    {
        var profiles = data.Profiles;
        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            if (p == null) continue;
            if (p.Info != null && i < names.Count) p.Info.Nickname = names[i];
            ids.Add(p.Id);
        }
    }

    /// 在玩家这时候的位置附近取点、选锚点、排进档案；取不到就半秒后再试，一直等到玩家走到能站人的地方（等满 PlaceWaitLog 秒记一条日志）。
    static void StepPlacing()
    {
        if (owner == null) { Fail("the player is gone"); return; }
        // 读图期间就生成好了也要等开打、玩家落地才取点（日志计时从落地起算）
        if (!Landed()) { deadline = Time.unscaledTime + PlaceWaitLog; return; }
        if (Time.unscaledTime < nextPlace) return;
        nextPlace = Time.unscaledTime + PlaceEvery;
        // ⚠️ 选锚点、激活都用开打以后这一局的刷兵器（读图时存下的那个可能不是这一局的）
        spawner = StorySpawns.ReadySpawner() ?? spawner;
        var at = owner.Position;
        var points = Around(at, data.Count);
        if (points.Count == 0)
        {
            TrailNav.EnsureAround(at);   // 玩家站在 AI 地图外：先在他脚边现场补一块地图
            if (Time.unscaledTime <= deadline || placeWaitLogged) return;
            placeWaitLogged = true;
            Plugin.L.LogInfo($"VisitAPI: AI teammates: no walkable spot within {Radii[Radii.Length - 1]:0} m of the player for {PlaceWaitLog:0} s; they come as soon as the player reaches walkable ground.");
            return;
        }
        if (points.Count < data.Count) Plugin.L.LogWarning($"VisitAPI: only {points.Count}/{data.Count} walkable spots near the player; spawning fewer AI teammates.");
        var (z, core) = StorySpawns.Anchor(spawner, at);
        if (z == null) { Fail("no bot zone on this map"); return; }
        zone = z;
        core = CoreAt(at, core);
        foreach (var p in points) data.AddPosition(p, core);
        left = Math.Min(points.Count, data.Count);
        stage = Stage.Activating;
    }

    /// 同伴出生时记的连通区（原生 StartCorePoint，原生算路全靠它）：取玩家脚下那块（EscortFollow.AreaCore）。
    /// ⚠️ 不能借最近那个原生刷兵点的：它可能在一小块孤立的连通区里，同伴一离开那块原生就算不出路、把人弹回去。
    static int CoreAt(Vector3 at, int fallback)
    {
        try { return EscortFollow.AreaCore(at)?.Id ?? fallback; }
        catch (Exception e) { Warn("core", "could not find the player's connection area; AI teammates use the nearest spawn point's: " + e.GetBaseException().Message); return fallback; }
    }

    static List<Vector3> Around(Vector3 at, int n)
    {
        var best = new List<Vector3>();
        foreach (var r in Radii)
        {
            var pts = StorySpawns.PointsAround(at, r, n);
            if (pts.Count > best.Count) best = pts;
            if (best.Count >= n) break;
        }
        return best;
    }

    /// 一次激活一只（剧情刷兵同款：整包调一次只出一只），位置按 AddPosition 的队列逐个取
    static void StepActivating()
    {
        onActivated ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BotOwner>>(new Action<BotOwner>(Activated));
        spawner.ActivateBotFromPool(zone, data, onActivated, spawner.GetCancelToken(), default(BotSpawnBossAndGroupParams));
        sent++;
        if (--left > 0) return;
        deadline = Time.unscaledTime + ArriveTimeout;
        stage = Stage.Arriving;
    }

    // ───────────────────────── 战局同伴（RaidCompanion）借这一套 ─────────────────────────

    /// 战局同伴的档案一生成好就登记（建组那一刻 EscortGuard 就认得出是自己人）。
    public static void Enlist(string profileId)
    {
        if (!string.IsNullOrEmpty(profileId)) ids.Add(profileId);
    }

    /// 战局同伴到了：和队友一样登记、暂停巡逻、敌我当场重算、交给 EscortFollow 跟着走（Activated），之后同样每 5 秒对账。没点队友也照样跑。
    /// who = 跟谁（null = 本机玩家）；房主这一局带着 AI 队友 / 已经有同伴了就都跟原来那个人
    public static void Join(BotOwner bot, Player who)
    {
        if (who != null && stage == Stage.Idle && !arrived.Exists(Alive)) owner = who;
        if (owner == null) return;
        if (Room.Crowded) Plugin.L.LogInfo($"VisitAPI: FIKA room: {bot?.Profile?.Info?.Nickname} goes with {owner.Profile?.Info?.Nickname}.");
        Activated(bot);
        nextReconcile = 0f;
        describe = true;
        describeBy = Time.unscaledTime + 15f;
    }

    /// 跟着的那个人倒下 / 撤离了（EscortFollow）：联机时换跟房间里还在做要她的那一步的人，返回 true；没有这样的人 = false（交还原生）
    internal static bool NextOwner()
    {
        if (!Room.Crowded) return false;
        var next = RaidCompanion.NextOwner(arrived, Comfort.Common.Singleton<GameWorld>.Instance);
        if (next == null) return false;
        owner = next;
        Plugin.L.LogInfo($"VisitAPI: AI teammates: the player they followed is out of the raid; they follow {next.Profile?.Info?.Nickname} now.");
        return true;
    }

    /// 激活回调：登记本人和组、暂停巡逻（大脑还没激活、跟随还没接手时不被巡逻路线拉走），敌我当场重算，交给 EscortFollow 跟着玩家走。
    static void Activated(BotOwner bot)
    {
        try
        {
            if (!IsEscortProfile(bot?.Profile?.Id)) return;
            arrived.Add(bot);
            if (bot.GetPlayer != null) players.Add(bot.GetPlayer.Pointer);
            if (bot.BotsGroup != null) groups.Add(bot.BotsGroup.Pointer);
            StorySpawns.Hold(bot);
            EscortGuard.Refresh(bot);
            EscortFollow.Add(bot, owner, arrived.Count - 1);
        }
        catch (Exception e) { Warn("activated", "an AI teammate arrived but could not be set up: " + e.GetBaseException().Message); }
    }

    /// 都到了（或者等够了）：右上角提示、清订单
    static void StepArriving()
    {
        if (arrived.Count < sent && Time.unscaledTime < deadline) return;
        if (arrived.Count == 0) { Fail($"{sent} were sent but none arrived within {ArriveTimeout:0} s"); return; }
        stage = Stage.Idle;
        if (arrived.Count < sent) Plugin.L.LogWarning($"VisitAPI: {sent} AI teammates were sent but only {arrived.Count} arrived.");
        var who = new List<string>();
        foreach (var b in arrived) who.Add(b?.Profile?.Info?.Nickname ?? "?");
        Plugin.L.LogInfo($"VisitAPI: AI teammates arrived: {string.Join(", ", who)} ({SinceRaidStart()}).");
        // 敌我等原生把名单填上再记：刚到这一帧三张表全空
        nextReconcile = 0f;
        describe = true;
        describeBy = Time.unscaledTime + 15f;
        Banner(who);
        consume = Task.Run(() => RequestHandler.PostJson("/visitapi/escort/consume", "{}"));
    }

    static void FinishConsume()
    {
        var t = consume;
        consume = null;
        try
        {
            var done = EscortParty.CopyVars(t.Result, owner?.Profile?.ProfileVariables, Shared.MenuVariables());
            Plugin.L.LogInfo($"VisitAPI: AI teammate order used up (local variables {done}).");
        }
        catch (Exception e) { Warn("consume", "could not clear the AI teammate order, they may come again next raid: " + e.GetBaseException().Message); }
    }

    // ───────────────────────── 提示、取数据 ─────────────────────────

    /// 右上角「X已就位：A、B」；称呼、句式、分隔符都在文案表里（服务端补）。
    static void Banner(List<string> who)
    {
        try
        {
            var text = string.Format(Text("visitapi/escort/arrived", "{0}已就位：{1}"), Text("visitapi/escort/label", "队友"),
                string.Join(Text("visitapi/escort/sep", "、"), who));
            NotificationManager.DisplayMessageNotification(text);
        }
        catch (Exception e) { Warn("banner", "could not show the AI teammate notice: " + e.GetBaseException().Message); }
    }

    /// 文案键翻成当前语言；文案表里没有（Localized 原样还回键）就用 fallback
    static string Text(string key, string fallback)
    {
        try
        {
            var s = key.Localized();
            return string.IsNullOrEmpty(s) || s == key ? fallback : s;
        }
        catch { return fallback; }
    }

    /// 读 /raid 回包 { count, names, role, difficulty, looks, allies }；有单（count 大于 0 且写了兵种）回 true。looks 交给 EscortLooks。
    static bool ReadOrder(string json)
    {
        if (string.IsNullOrEmpty(json)) return false;
        using var doc = JsonDocument.Parse(json);
        var d = doc.RootElement;
        if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("data", out var inner)) d = inner;
        if (d.ValueKind != JsonValueKind.Object) return false;
        count = d.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number ? Math.Clamp(c.GetInt32(), 0, 4) : 0;
        role = Str(d, "role");
        difficulty = Str(d, "difficulty") ?? "normal";
        names.Clear();
        if (d.TryGetProperty("names", out var ns) && ns.ValueKind == JsonValueKind.Array)
            foreach (var n in ns.EnumerateArray())
                if (n.ValueKind == JsonValueKind.String) names.Add(n.GetString());
        var list = new List<string>();
        Strings(d, "allies", list);
        allies.Clear();
        allies.UnionWith(list);
        EscortLooks.Read(d);
        if (count > 0 && string.IsNullOrEmpty(role)) { Warn("role", "the AI teammate order has no bot role (pack.json escort.role); nobody spawns."); return false; }
        return count > 0;
    }
}
