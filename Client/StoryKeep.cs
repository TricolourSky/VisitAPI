using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using HarmonyLib;
using UnityEngine;

namespace VisitAPI.Client;

/// 剧情 BOSS 保底（RaidWatcher 进图 Begin、每拍 Tick）：刷兵条目写 `keep: { refreshOnTalk? }` + `role`（原版 BOSS 兵种名，这张图上要有它的原版波次）+ 任务门，门开着时保证场上有这个 BOSS 和保镖：
/// 开打满 60 秒还没有活着的（原版抽中了的最多等 180 秒）就照原版波次补一组；不算数地死了就在玩家看不见的原生刷兵点整组重刷（谁死算数见 Fallen，按 F 换新见 TalkRefresh）。
/// 做法全走原生：抄一份 BossSpawnWaves 的波次 → Init() → IgnoreMaxBots → PerfectPos = 玩家看不见的刷兵点 → BotSpawner.ActivateBotsByWave；活人用 LeaveData.RemoveFromMap()，尸体见 RemoveBody。
/// ⚠️ 波次必须 Init()：不 Init 保镖是 0 个、区域乱挑。
/// 联机：只有房主管；房间里谁的门开着都算，谁打死的都算玩家打死的，打死以后还有人没打到就再补一组。
static class StoryKeep
{
    /// 条目的 `keep`
    internal sealed class Spec
    {
        /// 玩家对这些刷兵条目（id）刷的人按 F 时，这一组少了人就整组换新
        public readonly List<string> RefreshOnTalk = new();
    }

    sealed class Member
    {
        public Player P;
        public string Name;
        public bool Boss, Dead;
        /// 死在玩家名下（玩家自己打的，或同伴打的被换成了玩家）
        public bool ByPlayer;
        /// 算数：死在玩家名下、而且死的时候开着的那段门不是「按 F 再补」的那种（任务算了这次击杀）
        public bool Counted;
        /// 什么时候死的
        public float DiedAt;
    }

    /// 开打多久（秒）以后才看「这一局有没有他」（原版 BOSS 开打后陆续激活）；原版这局抽中了却还没人出来，最多再等到这么久
    const float SettleAfter = 60f, NativeWait = 180f;
    const float TickEvery = 0.5f;
    /// 补完一组以后、新那组一个人都还没露面时，多久（秒）内不再补（老大几秒、保镖晚十几秒才出来）；一局最多补几次
    const float RestoreGrace = 90f;
    const int MaxRestores = 6;
    /// 刷兵点离玩家这么远（米）就算看不见
    const float FarEnough = 250f;
    /// 联机：算数地死了以后过这么久（秒）门还开着 = 房间里还有人没打到他
    const float StillNeeded = 20f;

    static readonly List<StorySpawns.Entry> entries = new();
    static readonly Dictionary<string, Member> members = new(StringComparer.Ordinal);
    static string bossRole, escortRole, talkedTo;
    static float readyAt = -1f, nextTick, lastRestore = -1000f;
    static int restores;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(KillPatch)); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch {nameof(StoryKeep)}.{nameof(KillPatch)} failed, a kept boss killed by the player may be brought back: {e.GetBaseException().Message}"); }
    }

    /// 进战局（RaidWatcher）：这张图上的保底条目里，门的任务这一局还有可能开的（剧情做完以后不再跑）
    public static void Begin(GameWorld world)
    {
        Clear();
        if (Room.Joined) return;
        foreach (var e in StorySpawns.KeepEntries(world?.LocationId))
            if (StorySpawns.Could(e, world)) entries.Add(e);
        if (entries.Count == 0) return;
        bossRole = entries[0].Role;
        // 一张图只保一种老大（按第一条的兵种）：别的兵种的条目门开着时保的也是这一种
        foreach (var e in entries)
            if (!Same(e.Role, bossRole))
                Plugin.L.LogWarning($"VisitAPI: keep-alive rule {e.Id ?? e.Role} on {world?.LocationId} is for {e.Role}, but only one boss per map can be kept ({bossRole}); {e.Role} will not be kept.");
        Plugin.L.LogInfo($"VisitAPI: {entries.Count} keep-alive rule(s) for {bossRole} on {world?.LocationId}.");
    }

    /// 联机：这一条自己用不着，队友这一局还用得着 → 加进来（一张图还是只保一种老大）
    internal static void Join(StorySpawns.Entry e)
    {
        if (entries.Contains(e) || bossRole != null && !Same(e.Role, bossRole)) return;
        entries.Add(e);
        bossRole ??= e.Role;
        Plugin.L.LogInfo($"VisitAPI: keep-alive rule {e.Id ?? e.Role} for {bossRole}: another player in the room may need it.");
    }

    public static void Clear()
    {
        entries.Clear();
        members.Clear();
        bossRole = escortRole = talkedTo = null;
        readyAt = -1f;
        nextTick = 0f;
        lastRestore = -1000f;
        restores = 0;
    }

    /// RaidWatcher 战局里 0.25 秒一次（这里限到 0.5 秒）
    public static void Tick(GameWorld world)
    {
        if (entries.Count == 0 || Time.unscaledTime < nextTick) return;
        nextTick = Time.unscaledTime + TickEvery;
        try { Step(world); }
        catch (Exception e) { Warn("tick", "keep-alive check failed: " + e.GetBaseException().Message); }
    }

    static void Step(GameWorld world)
    {
        var e = OpenEntry(world);
        if (e == null) { talkedTo = null; return; }
        if (StorySpawns.ReadySpawner() == null) return;
        if (readyAt < 0f) readyAt = Time.unscaledTime;
        Track(world);
        if (talkedTo != null) { var who = talkedTo; talkedTo = null; TalkRefresh(e, who); return; }
        if (BossAlive() || Landing()) return;
        var dead = DeadBoss();
        if (dead != null) { Fallen(e, dead); return; }
        if (Time.unscaledTime - readyAt < SettleAfter || NativeComing()) return;
        Restore($"there is no {bossRole} in this raid", false);
    }

    /// 老大死了：算数的不补（任务完成、门自己关）；「按 F 再补」那一段里玩家打死的等按 F；别的（别人打死 / 上一段玩家打死没补上）在看不见的点补
    static void Fallen(StorySpawns.Entry e, Member dead)
    {
        if (dead.Counted && !(Room.Crowded && Time.unscaledTime - dead.DiedAt > StillNeeded)) return;
        if (dead.ByPlayer && e.Keep.RefreshOnTalk.Count > 0) return;
        Restore($"{dead.Name} died {(dead.ByPlayer ? "before it could count" : "to someone else")}", true);
    }

    /// 刚补过一组、新那组一个人都还没露面（补完会清掉记的人，露面一个就记上）：再等等，别补第二组
    static bool Landing() => members.Count == 0 && Time.unscaledTime - lastRestore < RestoreGrace;

    /// 原版这局抽中了这个 BOSS、一个人都还没见过、开打不到 180 秒：原版那组还在路上
    static bool NativeComing() =>
        members.Count == 0 && Time.unscaledTime - readyAt < NativeWait && NativeWave()?.ShallSpawn == true;

    /// RaidNpcs 开对话那一下（按 F）：这个人是哪条刷兵条目刷的（null = 不是剧情刷兵）。
    /// ⚠️ 只记下来，下一拍（Step）再看要不要整组换新：不在原生开对话的调用里删尸体、拿人、刷兵
    internal static void Talking(string spawnEntry)
    {
        if (entries.Count == 0 || string.IsNullOrEmpty(spawnEntry)) return;
        talkedTo = spawnEntry;
        nextTick = 0f;
    }

    /// 按 F 的那一下（门开着、写了 refreshOnTalk 且包含这个人）：这一组少了人就整组换新
    static void TalkRefresh(StorySpawns.Entry e, string spawnEntry)
    {
        if (!e.Keep.RefreshOnTalk.Exists(x => Same(x, spawnEntry))) return;
        if (Landing() || NativeComing()) { Plugin.L.LogInfo($"VisitAPI: keep-alive: the player talks to {spawnEntry}; a {bossRole} group is still on its way."); return; }
        var missing = Missing();
        if (missing == null) { Plugin.L.LogInfo($"VisitAPI: keep-alive: the player talks to {spawnEntry}; the {bossRole} group is complete."); return; }
        Restore($"the player talks to {spawnEntry} and {missing}", false);
    }

    // ───────────────────────── 这一组 ─────────────────────────

    /// 记下场上新出现的老大 / 保镖（按兵种认：这张图只有原版那一组用这两个兵种），已记的死了就标上
    static void Track(GameWorld world)
    {
        var alive = world?.AllAlivePlayersList;
        if (alive == null) return;
        var escort = Escort();
        for (var i = 0; i < alive.Count && i < 400; i++)
        {
            var p = alive[i];
            if (p == null || !p.IsAI || p.ProfileId == null || members.ContainsKey(p.ProfileId)) continue;
            var role = Role(p);
            var boss = Same(role, bossRole);
            if (!boss && !Same(role, escort)) continue;
            members[p.ProfileId] = new Member { P = p, Name = p.Profile?.Info?.Nickname ?? role, Boss = boss };
        }
        foreach (var m in members.Values)
            if (!m.Dead && !IsAlive(m.P)) { m.Dead = true; m.DiedAt = Time.unscaledTime; }
    }

    static bool BossAlive()
    {
        foreach (var m in members.Values)
            if (m.Boss && !m.Dead && IsAlive(m.P)) return true;
        return false;
    }

    static Member DeadBoss()
    {
        foreach (var m in members.Values)
            if (m.Boss && m.Dead) return m;
        return null;
    }

    /// 这一组缺了什么（没有活着的老大 / 有人死了），齐全返回 null
    static string Missing()
    {
        if (!BossAlive()) return $"there is no live {bossRole}";
        var dead = 0;
        foreach (var m in members.Values)
            if (m.Dead) dead++;
        return dead > 0 ? $"{dead} of the group are dead" : null;
    }

    /// 门开着的第一条（一般同时只有一条开着）
    static StorySpawns.Entry OpenEntry(GameWorld world)
    {
        foreach (var e in entries)
            if (StorySpawns.Whose(e, world, out _) != null) return e;
        return null;
    }

    // ───────────────────────── 整组换新 ─────────────────────────

    /// 活着的拿掉、尸体删掉，照原版波次补一组。先挑点再建波次：hiddenOnly = 只在玩家看不见的刷兵点补，没有就下一拍再看；
    /// 不然看不见的点优先、都看得见就让原生在它的区域里挑
    static void Restore(string why, bool hiddenOnly)
    {
        if (restores >= MaxRestores) { Warn("max", $"keep-alive: {bossRole} was already brought back {MaxRestores} times this raid; not again ({why})."); return; }
        var sp = StorySpawns.ReadySpawner();
        var native = NativeWave();
        if (sp == null || native == null) { Warn("wave", $"keep-alive: this map has no {bossRole} boss wave to copy; nothing is brought back."); return; }
        var (zone, spot) = HiddenSpot(sp, native);
        if (spot == null && hiddenOnly) return;   // 玩家看得见那几个刷兵点：下一拍再看
        var wave = NewWave(native, zone);
        var swept = Sweep();
        if (spot != null) wave.PerfectPos = new Il2CppSystem.Nullable<Vector3>(spot.Value);
        sp.ActivateBotsByWave(wave);
        lastRestore = Time.unscaledTime;
        restores++;
        Plugin.L.LogInfo($"VisitAPI: keep-alive: {why}; {swept}; a new {bossRole} group (+{wave.EscortCount} x {wave.EscortType}) comes "
            + (spot != null ? $"at ({spot.Value.x:0.#}, {spot.Value.y:0.#}, {spot.Value.z:0.#}) in {zone}, out of the player's sight." : $"where the game picks in {wave.BornZone}."));
    }

    /// ⚠️ 原生那条波次抄一份 → Init（区域、保镖人数、难度按原生重算，不 Init 保镖 0 个）→ 不受人数上限；挑了看不见的点就把区域定成那个点所在的区域
    static BossLocationSpawn NewWave(BossLocationSpawn native, string zone)
    {
        var w = native.Copy();
        w.Init();
        w.IgnoreMaxBots = true;
        if (zone != null) w._BornZone_k__BackingField = zone;
        return w;
    }

    /// 这一局的原版 BOSS 波次里、要保的那个兵种那一条；没有返回 null。
    /// ⚠️ 从 IBotGame 拿，别转成 LocalGame：装了 FIKA 单人局也是它自己的 CoopGame，转出来是空的、保底整个不动（12-22）
    static BossLocationSpawn NativeWave()
    {
        var game = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance : null;
        var waves = game?.BossSpawnScenario?.BossSpawnWaves;
        if (waves == null) return null;
        for (var i = 0; i < waves.Length && i < 64; i++)
            if (waves[i] != null && Same(waves[i].BossName, bossRole)) return waves[i];
        return null;
    }

    /// 保镖的兵种（原版波次的 BossEscortType）；第一次用到时读
    static string Escort() => escortRole ??= NativeWave()?.BossEscortType;

    /// 原版波次的区域（BossZone，逗号分开）里玩家看不见（挡着或 250 米外）的原生刷兵点，随机一个（连同所在区域）；没有给 (null, null)
    static (string zone, Vector3? spot) HiddenSpot(BotSpawner sp, BossLocationSpawn native)
    {
        var people = Room.People(Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null);
        var names = (native.BossZone ?? "").Split(',');
        var hidden = new List<(string, Vector3)>();
        foreach (var (z, p, _) in StorySpawns.SpawnPoints(sp))
        {
            if (z?.NameZone == null || Array.IndexOf(names, z.NameZone) < 0) continue;
            if (people.TrueForAll(me => Unseen(me.Position + Vector3.up * 1.5f, p))) hidden.Add((z.NameZone, p));
        }
        if (hidden.Count == 0) return (null, null);
        var pick = hidden[UnityEngine.Random.Range(0, hidden.Count)];
        return (pick.Item1, pick.Item2);
    }

    static bool Unseen(Vector3 eye, Vector3 p) => (p - eye).sqrMagnitude > FarEnough * FarEnough || StorySpawns.Hidden(eye, p);

    /// 整组换新之前：活着的用原生「离开地图」拿掉（拿不掉的打死再删），死了的删尸体（连身上的东西）；返回做了什么（日志用）
    static string Sweep()
    {
        int gone = 0, bodies = 0;
        foreach (var m in members.Values)
        {
            try
            {
                if (!m.Dead && IsAlive(m.P)) { if (TakeOff(m.P)) gone++; }
                else if (RemoveBody(m.P)) bodies++;
            }
            catch (Exception e) { Warn("sweep", $"keep-alive: could not clear {m.Name}: {e.GetBaseException().Message}"); }
        }
        members.Clear();
        return $"{gone} still alive taken off the map, {bodies} bod{(bodies == 1 ? "y" : "ies")} removed";
    }

    /// 活人：原生「离开地图」；万一没有 LeaveData 就打死再删尸体
    static bool TakeOff(Player p)
    {
        var leave = p.AIData?.BotOwner?.LeaveData;
        if (leave != null) { leave.RemoveFromMap(); return true; }
        p.ActiveHealthController?.Kill(EDamageType.Undefined);
        return RemoveBody(p);
    }

    /// 删尸体：GameWorld.DestroyLoot（从战利品表拿掉、交互射线重置、身体回原生的池子）。
    /// ⚠️ 再把死时加在身体上的 Corpse 和骨盆上的 ProxyTransportee 拆掉：不拆的话，下一个用这副身体刷出来的兵身上能「搜索」出死者的东西
    static bool RemoveBody(Player p)
    {
        if (p == null) return false;   // 已经没了（Unity 的 null）
        var c = p.Corpse;
        if (c == null) return false;
        var go = c.gameObject;
        Singleton<GameWorld>.Instance.DestroyLoot(c.Cast<IKillable>());
        var proxies = go.GetComponentsInChildren<ProxyTransportee>(true);
        for (var i = 0; i < proxies.Length && i < 10; i++) UnityEngine.Object.Destroy(proxies[i]);
        UnityEngine.Object.Destroy(c);
        return true;
    }

    // ───────────────────────── 谁打死的 ─────────────────────────

    /// 原生死的那一刻按「最后打它的人」记击杀（Player.OnDead → OnBeenKilledByAggressor；没有凶手的死法不走这里 → 当成不算数）。
    /// ⚠️ 必须排在 RaidCompanion 的前缀后面（Priority.Low）：同伴打死的已经被换成了玩家，这里看到的才是任务那边记的人
    [HarmonyPatch(typeof(LocalPlayer), nameof(LocalPlayer.OnBeenKilledByAggressor))]
    static class KillPatch
    {
        [HarmonyPriority(Priority.Low)]
        static void Prefix(LocalPlayer __instance, IPlayer aggressor)
        {
            if (members.Count == 0) return;
            try
            {
                if (!members.TryGetValue(__instance.ProfileId ?? "", out var m)) return;
                m.Dead = true;
                m.DiedAt = Time.unscaledTime;
                m.ByPlayer = IsPlayer(__instance, aggressor);
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                m.Counted = m.ByPlayer && OpenEntry(world)?.Keep.RefreshOnTalk.Count is null or 0;
                Plugin.L.LogInfo($"VisitAPI: keep-alive: {m.Name} ({(m.Boss ? "the boss" : "an escort")}) was killed by {Who(aggressor)}"
                    + (m.Counted ? " (counts for the player)." : m.ByPlayer ? " (the player, before it counts)." : " (not the player)."));
            }
            catch (Exception e) { Warn("kill", "keep-alive: could not note who killed a member of the group: " + e.GetBaseException().Message); }
        }
    }

    /// 玩家打死的；联机时房间里哪个真人打死的都算，同伴打死、算给了队友的也算
    static bool IsPlayer(Player victim, IPlayer a)
    {
        var me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
        if (a != null && me != null && a.ProfileId == me.ProfileId) return true;
        return Room.Crowded && a != null && (!a.IsAI || RaidCompanion.Credits(a, Role(victim)));
    }

    // ───────────────────────── 小工具 ─────────────────────────

    static bool IsAlive(Player p)
    {
        try { return p != null && p.HealthController?.IsAlive == true; }
        catch { return false; }
    }

    static string Role(Player p)
    {
        try { return p.Profile?.Info?.Settings?.Role.ToString(); }
        catch { return null; }
    }

    static string Who(IPlayer a)
    {
        try { return a == null ? "nobody" : $"{a.Profile?.Info?.Nickname} ({a.Profile?.Info?.Settings?.Role})"; }
        catch { return "?"; }
    }

    static bool Same(string a, string b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static void Warn(string key, string message) => Shared.WarnOnce("StoryKeep." + key, message);
}
