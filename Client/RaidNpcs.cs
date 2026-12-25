using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Str / Strings：读包 JSON；Patch：挂补丁

namespace VisitAPI.Client;

/// 战局内 NPC 互动对话（RaidWatcher 推）：包里 `npcs\*.json` 指定的兵（刷兵条目 / 兵种 / 名字），条件满足时他那一组不打玩家（NpcGuard）、准星对着他出原生「按 F」、
/// 按 F 从剧本的那个节点开原生战局对话（入口的 _pointId 用编译器在 StartPoints 登记的节点起点 id，开对话那一下交给 DialogStartPatches）、对话时他站住看着玩家（NpcTalk）。
/// 「按 F」照局内对话点（RaidTriggers）：把一个原生 RaidDialogEntryPoint 挪到准星前 0.6 米；原生不会对着活人出交互，所以兵身上不挂东西。
/// 联机：兵在房主那边，客机上只有个影子（没有 BotOwner）。房主把哪几个兵能聊告诉大家（Announce → Learn），客机照样自己判门、出「按 F」、开自己的对话，
/// 再报一声「我在和他说话」，房主让那个兵站住看着他（TalkTo）。
static class RaidNpcs
{
    internal sealed class Def
    {
        public string Id, Kind, Who, Trader, Node, Point, Label, Source;
        public float Reach = 3f;
        /// 只用它的任务门（`requiresQuest`，和对话点同一套判断 RaidTriggers.GatesOpen）
        public Zone Gate;
        /// 这一刻门开着（Scan 每 0.5 秒刷新）：开着才出「按 F」；中立是这一局锁定的
        public bool Open;
        /// `done` / `undone`：门的任务（requiresQuest.id）里这些目标都打勾了 / 都还没打勾才算门开着
        public readonly List<string> Done = new(), Undone = new();
        /// `auto: { within?, on? }`：不出「按 F」，门开着、（写了 on 的）这一局发生过那件剧情事件、他活着能聊、
        /// 离玩家 within 米内（默认 6）看得见时自动开口，一局一次（AutoScan）
        public bool Auto;
        public float AutoWithin = 6f;
        public string AutoOn;
        /// 这一局自动开过口了（进图清掉）
        public bool Fired;
        /// `forgiving: true`：对得上这一条的人，他那一组挨了玩家打也不记被惹（照样中立、能按 F 聊、自动开口照样出），见 Forgives
        public bool Forgiving;
    }

    sealed class Npc
    {
        public Player Player;
        /// 客机上是 null（兵在房主那边）
        public BotOwner Bot;
        public Def Def;
        public bool Announced;
        public Vector3 At => Bot != null ? Bot.Position : Player.Position;
        public string Name => RaidNpcs.Name(Player?.Profile);
    }

    /// 对话点默认提示语（「对话 / Talk」，服务端自带各语言），同 RaidTriggers
    const string DefaultTalkKey = "visitapi/dialog/talk";
    const float ScanEvery = 0.5f;
    /// 准星离兵身体（脚 → 头那条线）多近算「对着他」（米）
    const float BodyRadius = 0.45f;
    /// 交互碰撞体挪到准星前多远，同 RaidTriggers.HoldDistance
    const float HoldDistance = 0.6f;
    /// ⚠️ 不用 new Vector3(...)：这个类的静态字段第一次是在后台线程被碰到的（Prefetch 的 Task.Run → All()），
    /// 静态初始化就在那条线程上跑，interop 的构造函数会调进游戏引擎
    static readonly Vector3 Parking = StorySpawns.Vec(0f, -2000f, 0f);

    static readonly ServerTable<List<Def>> table = new("/visitapi/npcs", "no raid NPC dialogues", Parse, () => new List<Def>());
    static readonly Dictionary<IntPtr, Npc> npcs = new();
    /// 本局认过、不是 NPC 的兵（兵种 / 名字 / 刷兵条目一局里不会变，不用每次再认）
    static readonly HashSet<IntPtr> ignored = new();
    /// 有没有门开着的定义（每次认兵前刷新）：建组那一刻 NpcGuard 按组的第一只当场判中立时先看它
    static bool anyOpen;
    static float nextScan;
    static GameObject go;
    static RaidDialogEntryPoint ep;
    static Npc offered, lastOffered;
    static bool warnedTick;
    /// 自动开口后这个时刻之前入口不动（AutoOpen）
    static float autoHoldUntil;
    /// 客机：房主说能聊的兵（档案 id → 这会儿能不能聊）。房主：场上的兵是不是 NPC（认过的记下，兵种 / 名字一局里不变）
    static readonly Dictionary<string, bool> far = new(StringComparer.Ordinal);
    static readonly Dictionary<IntPtr, bool> listed = new();

    /// 有没有门开着的定义（NpcGuard 的快速出口）
    internal static bool AnyOpen => anyOpen;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} raid NPC definition(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: raid NPC prefetch failed: " + e.GetBaseException().Message); }
    });

    public static void Apply(Harmony harmony)
    {
        Patch(harmony, typeof(OpenPatch), "raid NPC dialogues will open at the script's first node");
    }

    // ───────────────────────── 战局 ─────────────────────────

    public static void Begin(GameWorld world)
    {
        Clear();
        var defs = All();
        foreach (var d in defs) d.Fired = false;   // 自动开口一局一次
        if (defs.Count > 0) Plugin.L.LogInfo($"VisitAPI: {defs.Count} raid NPC definition(s) active on {world?.LocationId}.");
    }

    public static void Clear()
    {
        if (go != null) UnityEngine.Object.Destroy(go);
        go = null; ep = null; offered = lastOffered = null;
        autoHoldUntil = 0f;
        npcs.Clear();
        ignored.Clear();
        far.Clear();
        listed.Clear();
        anyOpen = false;
        nextScan = 0f;
        NpcTalk.End("raid ended");
        NpcGuard.Clear();
    }

    /// RaidWatcher 每帧调：认兵 0.5 秒一次，准星每帧（碰撞体要跟着镜头走），对话时让兵看着玩家
    public static void Tick()
    {
        if (All().Count == 0) return;
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            var me = world?.MainPlayer;
            if (world == null || me == null && !Room.Headless) { Park(); return; }   // 专用主机没有自己的玩家，兵照认
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + ScanEvery; Scan(world); if (!Room.Headless) AutoScan(world, me); }
            NpcTalk.Tick(me);
            if (Room.Headless) return;   // 专用主机没有玩家，不出「按 F」、不自动开口
            // 刚替玩家开过口：入口先别动（原生开对话屏可能晚一两帧，这时准星扫过别的 NPC 会把入口改成那一条的节点）
            if (Time.unscaledTime < autoHoldUntil) return;
            if (NpcTalk.Active || me.HealthController?.IsAlive != true) Park(); else Aim();
        }
        catch (Exception e)
        {
            if (!warnedTick) { Plugin.L.LogWarning("VisitAPI: raid NPC tick failed: " + e.GetBaseException().Message); warnedTick = true; }
        }
    }

    // ───────────────────────── 认兵 ─────────────────────────

    /// 刷新门 → 认场上的兵 → 门开着的锁中立（这一局都算）、订受伤事件（被惹）
    static void Scan(GameWorld world)
    {
        RefreshGates(world);
        var alive = world.AllAlivePlayersList;
        if (alive == null) return;
        var seen = new HashSet<IntPtr>();
        foreach (var p in alive)
        {
            if (p == null || !Candidate(p) || ignored.Contains(p.Pointer)) continue;
            seen.Add(p.Pointer);
            if (npcs.TryGetValue(p.Pointer, out var n)) Reselect(n);
            else if (!Recognize(p, out n)) continue;
            if (n.Bot == null) continue;   // 客机：中立、被惹都由房主管
            if (n.Def.Open || Room.Crowded && OpenFor(n.Bot)) NpcGuard.Latch(n.Bot.BotsGroup, n.Bot);
            NpcGuard.Watch(p);
        }
        NpcGuard.WatchGroups(world);
        foreach (var key in new List<IntPtr>(npcs.Keys)) if (!seen.Contains(key)) npcs.Remove(key);
        if (Room.Crowded) Announce(world);
    }

    /// 可能是 NPC 的：场上的兵；客机上兵都是影子、不算 AI，只看房主说的那几个
    static bool Candidate(Player p) => Room.Joined ? far.ContainsKey(p.ProfileId ?? "") : p.IsAI;

    static void RefreshGates(GameWorld world)
    {
        anyOpen = false;
        foreach (var d in All())
        {
            // done / undone：门的任务里这些目标都打勾了 / 都还没打勾（读现场进度），都没写就不看
            d.Open = RaidTriggers.GatesOpen(d.Gate, world) && StorySpawns.Objectives(d.Gate?.RequiresQuestId, d.Done, d.Undone, world);
            anyOpen |= d.Open || Room.Crowded && Room.AnyNpc(d.Id);
        }
    }

    /// 第一次见到这个兵：按刷兵条目 / 兵种 / 名字对一遍定义；对不上的这一局不再看
    static bool Recognize(Player p, out Npc n)
    {
        n = null;
        var bot = Room.Joined ? null : p.AIData?.BotOwner;
        if (!Room.Joined && bot?.Profile == null) return false;   // 还没刷好，下一轮再认
        var def = FindDef(p.Profile);
        if (def == null) { ignored.Add(p.Pointer); return false; }
        n = new Npc { Player = p, Bot = bot, Def = def };
        npcs[p.Pointer] = n;
        Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name} ({def.Kind} {def.Who}, {def.Source}) recognised; condition {(def.Open ? "met" : "not met yet")}.");
        return true;
    }

    /// 已经认出的兵每轮重挑定义：同一个兵写了好几条时「门开着的第一条」说了算（后来才开门的那条也要能用上）
    static void Reselect(Npc n)
    {
        var d = FindDef(n.Player.Profile);
        if (d == null || d == n.Def) return;
        n.Def = d;
        if (offered == n) offered = null;   // 入口按新定义重填（商人 / 起点 / 提示语）
        Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name} now uses {d.Kind} {d.Who} ({d.Source}); condition {(d.Open ? "met" : "not met")}.");
    }

    /// 这个兵对得上的定义：门开着的优先（同一个兵写了好几条时）
    static Def FindDef(Profile profile)
    {
        if (profile?.Info == null) return null;
        Def first = null;
        foreach (var d in All())
        {
            if (d.Auto || !Matches(d, profile)) continue;   // 自动开口的不出「按 F」（AutoScan 自己找人）
            if (d.Open) return d;
            first ??= d;
        }
        return first;
    }

    /// 这个兵是不是这一条说的人（刷兵条目 id / 兵种 / 名字）
    static bool Matches(Def d, Profile profile)
    {
        var info = profile?.Info;
        if (info == null) return false;
        var who = d.Kind == "role" ? (info.Settings != null ? info.Settings.Role.ToString() : "")
            : d.Kind == "name" ? info.Nickname ?? "" : StorySpawns.EntryOf(profile.Id) ?? "";
        return string.Equals(d.Who, who.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// 门开着的定义里有没有他（联机时队友那边门开着的也算）：建组那一刻 Scan 还没扫到，NpcGuard 按组的第一只来问
    internal static bool OpenFor(BotOwner initial)
    {
        try { return anyOpen && initial?.Profile?.Info != null && All().Exists(d => !d.Auto && (d.Open || Room.Crowded && Room.AnyNpc(d.Id)) && Matches(d, initial.Profile)); }
        catch { return false; }
    }

    /// 场上能聊、和这条任务有关的人（刷出他的条目 / 他这一条的门写的是这条任务）。动态地图标点用
    internal static List<Player> For(string questId, GameWorld world)
    {
        var list = new List<Player>();
        foreach (var n in npcs.Values)
            if (n.Def.Open && Alive(n.Player) && (n.Def.Gate.RequiresQuestId == questId || StorySpawns.QuestOf(n.Player.ProfileId, world) == questId)) list.Add(n.Player);
        return list;
    }

    internal static string Name(BotOwner bot)
    {
        try { return Name(bot?.Profile); }
        catch { return "?"; }
    }

    static string Name(Profile profile)
    {
        try { return profile?.Info?.Nickname ?? "?"; }
        catch { return "?"; }
    }

    /// 这一组里有没有对得上 `forgiving: true` 条目的人（挨打的本人先看，再看场上同组的活人；自动开口的条目也算）。NpcGuard 挨打时问，有就不记被惹
    internal static bool Forgives(BotsGroup g, BotOwner victim)
    {
        if (g == null || !All().Exists(d => d.Forgiving)) return false;
        if (ForgivingOne(victim)) return true;
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null) return false;
        foreach (var p in alive)
        {
            var bot = p != null && p.IsAI ? p.AIData?.BotOwner : null;
            if (bot?.BotsGroup != null && bot.BotsGroup.Pointer == g.Pointer && ForgivingOne(bot)) return true;
        }
        return false;
    }

    /// 这个兵对得上的条目里有一条写了 forgiving
    static bool ForgivingOne(BotOwner bot)
    {
        if (bot?.Profile?.Info == null) return false;
        foreach (var d in All())
            if (d.Forgiving && Matches(d, bot.Profile)) return true;
        return false;
    }

    // ───────────────────────── 联机 ─────────────────────────

    /// 客机报给房主：门开着的条目，一行一个、前面加 *（房主据此让那一组对大家中立）
    internal static string OpenIds()
    {
        var sb = new StringBuilder();
        foreach (var d in All())
            if (d.Open && d.Id != null) sb.Append('*').Append(d.Id).Append('\n');
        return sb.ToString();
    }

    /// 房主：场上哪几个兵是 NPC（自动开口的也算），一行一个：档案 id、哪条刷出来的、这会儿能不能聊
    static void Announce(GameWorld world)
    {
        var sb = new StringBuilder();
        foreach (var p in world.AllAlivePlayersList)
        {
            var bot = p != null && p.IsAI ? p.AIData?.BotOwner : null;
            if (bot?.Profile?.Info == null) continue;
            if (!listed.TryGetValue(p.Pointer, out var npc)) listed[p.Pointer] = npc = All().Exists(d => Matches(d, bot.Profile));
            if (npc) sb.Append(p.ProfileId).Append('\t').Append(StorySpawns.EntryOf(p.ProfileId)).Append('\t').Append(Talkable(bot) ? 1 : 0).Append('\n');
        }
        Room.TellBots(sb.ToString());
    }

    /// 客机：记下房主说的（Announce 写的那几行）
    internal static void Learn(string table)
    {
        far.Clear();
        foreach (var line in table.Split('\n'))
        {
            var f = line.Split('\t');
            if (f.Length < 3) continue;
            far[f[0]] = f[2] == "1";
            if (f[1].Length > 0) StorySpawns.Learn(f[0], f[1]);
        }
    }

    /// 房主：队友和这个兵开始说话了。趴着蹲守的不动，别的站住看着他；BOSS 保底也照按 F 那一下算
    internal static void TalkTo(string profileId, Player who)
    {
        var bot = Singleton<GameWorld>.Instance?.GetAlivePlayerByProfileID(profileId)?.AIData?.BotOwner;
        if (bot == null) return;
        NpcGuard.Latch(bot.BotsGroup, bot);
        if (!StoryPerch.Has(bot)) NpcTalk.Begin(bot, who);
        Plugin.L.LogInfo($"VisitAPI: raid NPC {Name(bot)}: {Name(who.Profile)} is talking to them.");
        StoryKeep.Talking(StorySpawns.EntryOf(profileId));
    }

    // ───────────────────────── 准星 → 「按 F」 ─────────────────────────

    /// 准星打在哪个 NPC 身上（门开着、活着、没被惹、没在交火、够近、中间没墙），挑最近的；没有就收起来
    static void Aim()
    {
        var cam = Camera.main;
        if (cam == null || npcs.Count == 0) { Park(); return; }
        var o = cam.transform.position;
        var d = cam.transform.forward;
        Npc best = null;
        var bestAlong = float.MaxValue;
        foreach (var n in npcs.Values)
        {
            if (!n.Def.Open || (n.At - o).sqrMagnitude > (n.Def.Reach + 2f) * (n.Def.Reach + 2f) || !Talkable(n)) continue;
            var (along, perp, near) = RaySegment(o, d, n.At + Vector3.up * 0.15f, NpcTalk.Head(n.Player) + Vector3.up * 0.12f);
            if (along > n.Def.Reach || perp > BodyRadius || along >= bestAlong) continue;
            if (Physics.Linecast(o, near, LayersMaskController.HighPolyWithTerrainMask)) continue;
            best = n;
            bestAlong = along;
        }
        if (best == null) Park();
        else Offer(best, o, d);
    }

    /// 这会儿能不能聊；客机上听房主的
    static bool Talkable(Npc n) =>
        n.Bot != null ? Talkable(n.Bot) : Room.Joined && Alive(n.Player) && far.TryGetValue(n.Player.ProfileId, out var free) && free;

    /// 活着、没被惹、没在交火
    static bool Talkable(BotOwner bot)
    {
        try { return !bot.IsDead && !NpcGuard.IsProvoked(bot) && !NpcTalk.SawEnemy(bot, out _); }
        catch { return false; }
    }

    /// 射线（o 起，单位方向 d）和线段 a→b（兵的脚 → 头）：线段上取 9 个点投到射线上，返回（沿射线多远、离身体多远、射线上那一点）
    static (float along, float perp, Vector3 near) RaySegment(Vector3 o, Vector3 d, Vector3 a, Vector3 b)
    {
        var u = b - a;
        float best = float.MaxValue, bestT = 0f;
        var bestP = o;
        for (var i = 0; i <= 8; i++)
        {
            var q = a + u * (i / 8f);
            var t = Mathf.Max(0f, Vector3.Dot(q - o, d));
            var p = o + d * t;
            var dist = (q - p).magnitude;
            if (dist < best) { best = dist; bestT = t; bestP = p; }
        }
        return (bestT, best, bestP);
    }

    static void Offer(Npc n, Vector3 o, Vector3 d)
    {
        if (go == null && !Make()) return;
        if (offered != n) Configure(n);
        offered = lastOffered = n;
        go.transform.position = o + d * HoldDistance;
    }

    static void Park()
    {
        if (go == null || offered == null) return;
        go.transform.position = Parking;
        offered = null;
    }

    /// 入口换成这个 NPC 的剧本 / 起点 / 提示语
    static void Configure(Npc n)
    {
        ep._traderId = n.Def.Trader;
        ep._pointId = n.Def.Point;
        ep._actionNameLocaleKey = string.IsNullOrEmpty(n.Def.Label) ? DefaultTalkKey : n.Def.Label;
        ep._interactionDistance = n.Def.Reach;
        ep._interactionDistanceSqr = n.Def.Reach * n.Def.Reach;
        if (n.Announced) return;
        n.Announced = true;
        Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name} in reach, interaction offered ({n.Def.Trader} <{n.Def.Node}>).");
    }

    /// 照 RaidTriggers.MakeDialogPoint：先关着挂组件、层 22（Interactive）、0.5 米小碰撞体、填字段、再打开
    static bool Make()
    {
        try
        {
            go = new GameObject();
            go.hideFlags = HideFlags.HideAndDontSave;
            go.transform.position = Parking;
            go.SetActive(false);
            var box = go.AddComponent<BoxCollider>();
            box.isTrigger = false;
            box.size = new Vector3(0.5f, 0.5f, 0.5f);
            go.layer = LayerMask.NameToLayer("Interactive");
            ep = go.AddComponent(Il2CppType.Of<RaidDialogEntryPoint>())?.TryCast<RaidDialogEntryPoint>();
            if (ep == null) throw new InvalidOperationException("RaidDialogEntryPoint did not come back");
            ep._entryPoint = EFT.Dialogs.EDialogEntryPoint.InRaid;
            ep._isEnabled = true;
            ep._alwaysAvailable = true;
            go.SetActive(true);
            return true;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: could not build the raid NPC interaction point: " + e.GetBaseException().Message);
            if (go != null) UnityEngine.Object.Destroy(go);
            go = null; ep = null;
            return false;
        }
    }

    // ───────────────────────── 自动开口 ─────────────────────────

    /// 0.5 秒一次（跟着 Scan）：写了 `auto` 的条目，门开着、这一局还没开过口、（写了 on 的）那件剧情事件发生过了，
    /// 就找他本人；屏幕空着就替玩家开对话。一次只开一个
    static void AutoScan(GameWorld world, Player me)
    {
        if (!RaidTriggers.ZonesLive || me.HealthController?.IsAlive != true) return;
        foreach (var d in All())
        {
            if (!d.Auto || d.Fired || !d.Open || !StoryEvents.Has(d.AutoOn)) continue;
            var n = AutoTarget(world, d, me);
            if (n == null || TriggerAuto.ScreenBusy(inRaid: true) || Room.Occupied(d.Point)) continue;   // 队友正在和他说这一段：等他说完
            AutoOpen(n, me);
            return;
        }
    }

    /// 自动开口要找的那个人：对得上这一条、能聊、离玩家眼睛 within 米内、中间没有墙。没有返回 null
    static Npc AutoTarget(GameWorld world, Def d, Player me)
    {
        var eye = me.Position + Vector3.up * 1.5f;
        foreach (var p in world.AllAlivePlayersList)
        {
            if (p == null || !Candidate(p)) continue;
            var bot = Room.Joined ? null : p.AIData?.BotOwner;
            if (!Room.Joined && bot?.Profile == null || !Matches(d, p.Profile)) continue;
            var n = new Npc { Player = p, Bot = bot, Def = d };
            var head = NpcTalk.Head(p);
            if (!Talkable(n) || (head - eye).sqrMagnitude > d.AutoWithin * d.AutoWithin) continue;
            if (Physics.Linecast(eye, head, LayersMaskController.HighPolyWithTerrainMask)) continue;
            if (bot != null) NpcGuard.Latch(bot.BotsGroup, bot);
            return n;
        }
        return null;
    }

    /// 替玩家按那一下 F（同 TriggerAuto.OpenRaid）。入口照这一条填好、挪到准星前；之后的起点和站住看着玩家都走按 F 那一路（OpenPatch）。先记「开过了」，开失败也不重试。
    /// ⚠️ 必须先 InteractionStates(玩家的 GamePlayerOwner) 记下「谁在操作」再调开对话那一下，不然不报错也不开
    static void AutoOpen(Npc n, Player me)
    {
        n.Def.Fired = true;
        Room.WatchOpen(() => n.Def.Fired = false);   // 联机：被队友抢先了就过一会再开
        TriggerAuto.MarkOpened();
        if (go == null && !Make()) return;
        Configure(n);
        offered = lastOffered = n;
        autoHoldUntil = Time.unscaledTime + 1.5f;
        var cam = Camera.main;
        go.transform.position = cam != null ? cam.transform.position + cam.transform.forward * HoldDistance : me.Position + Vector3.up * 1.5f;
        try
        {
            var owner = me.gameObject.GetComponent(Il2CppType.Of<GamePlayerOwner>())?.TryCast<GamePlayerOwner>();
            if (owner == null) { Plugin.L.LogWarning($"VisitAPI: raid NPC {n.Name}: the player's GamePlayerOwner was not found; could not start talking by itself."); return; }
            ep.InteractionStates(owner);
            ep._InteractionStates_b__9_0();
            Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name} starts talking by itself ({n.Def.Source}) at {n.Def.Trader} <{n.Def.Node}>"
                + (n.Def.AutoOn != null ? $", after '{n.Def.AutoOn}'." : "."));
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: raid NPC {n.Name}: starting the dialogue by itself failed, it won't retry this raid: {e.GetBaseException().Message}"); }
    }

    static bool Ours(RaidDialogEntryPoint p)
    {
        try { return ep != null && p != null && p.Pointer == ep.Pointer; }
        catch { return false; }
    }

    /// 按 F 后原生开对话屏那一下：从这个 NPC 的节点开始（DialogStartPatches 带起点），他开始站住看着你
    [HarmonyPatch(typeof(RaidDialogEntryPoint), nameof(RaidDialogEntryPoint.ShowRaidTraderDialogScreen))]
    static class OpenPatch
    {
        static void Prefix(RaidDialogEntryPoint __instance, RaidDialogEntryPoint entryPoint)
        {
            try
            {
                if (!Ours(entryPoint ?? __instance) || lastOffered == null) return;
                var n = lastOffered;
                DialogStartPatches.Expect(n.Def.Point);
                if (n.Bot == null)
                {
                    Room.Ask("talk", n.Player.ProfileId);
                    Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name}: dialogue opens at {n.Def.Trader} <{n.Def.Node}>; the host holds them still.");
                    return;
                }
                // 趴着蹲守的同伴对话时不动，不叫 NpcTalk（它会让兵站住、放低枪、转身看玩家）
                var perched = StoryPerch.Has(n.Bot);
                if (!perched) NpcTalk.Begin(n.Bot);
                Plugin.L.LogInfo($"VisitAPI: raid NPC {n.Name}: dialogue opens at {n.Def.Trader} <{n.Def.Node}>" + (perched ? "; she keeps lying where she is." : "."));
                // BOSS 保底：按 F 说话那一刻，StoryKeep 看守的那一组少了人就整组换新（StoryKeep 自己看门开没开）
                StoryKeep.Talking(StorySpawns.EntryOf(n.Bot.Profile?.Id));
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not start a raid NPC dialogue at its node: " + e.GetBaseException().Message); }
        }
    }

    // ───────────────────────── 取数据 ─────────────────────────

    /// 全部战局 NPC 定义；还没取到时是空的（取法见 ServerTable）
    static List<Def> All() => table.Get();

    /// 读服务端回的全部定义：一条坏了只跳过这一条，整个读不动读到多少算多少
    static List<Def> Parse(string json)
    {
        var list = new List<Def>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) return list;
            var index = 0;
            foreach (var e in root.EnumerateArray())
            {
                index++;
                // 一条坏了只跳过这一条：不然它后面的 NPC（可能是别的包的）全丢
                try { var d = Read(e); if (d != null) list.Add(d); }
                catch (Exception ex)
                {
                    Plugin.L.LogWarning($"VisitAPI: raid NPC entry #{index} ({Describe(e)}) could not be read, skipped: {ex.GetBaseException().Message}");
                }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/npcs, no raid NPC dialogues this session: " + e.GetBaseException().Message); }
        return list;
    }

    /// 日志里点名坏掉的那一条：对象报它的 source / id，不是对象报它是什么（字符串 / 数字 / null）
    static string Describe(JsonElement e) =>
        e.ValueKind != JsonValueKind.Object ? $"a {e.ValueKind.ToString().ToLowerInvariant()}, not an object"
            : Str(e, "source") ?? Str(e, "id") ?? "no id";

    /// 读一条 npcs：id、kind（spawn / role / name）、who、trader、node、point、label、reach（0.5～10 米）、forgiving，外加任务门（ZoneSource）、done / undone、auto
    static Def Read(JsonElement e)
    {
        var gate = ZoneSource.Read(e);
        var d = new Def
        {
            Id = Str(e, "id"), Kind = Str(e, "kind")?.ToLowerInvariant(), Who = Str(e, "who"), Trader = Str(e, "trader"),
            Node = Str(e, "node"), Point = Str(e, "point"), Label = Str(e, "label"), Source = Str(e, "source"), Gate = gate
        };
        // ⚠️ 这里跑在后台线程（Prefetch）：用托管的 Math.Clamp，别碰 IL2CPP 的 Mathf
        if (e.TryGetProperty("reach", out var r) && r.ValueKind == JsonValueKind.Number) d.Reach = Math.Clamp((float)r.GetDouble(), 0.5f, 10f);
        d.Forgiving = e.TryGetProperty("forgiving", out var f) && f.ValueKind == JsonValueKind.True;
        ReadM26(e, d);
        if (gate != null && d.Kind is "spawn" or "role" or "name" && !string.IsNullOrEmpty(d.Who)
            && !string.IsNullOrEmpty(d.Trader) && !string.IsNullOrEmpty(d.Point))
        {
            // done / undone 读的是 requiresQuest 那个任务的目标：没写任务，门永远不开
            if ((d.Done.Count > 0 || d.Undone.Count > 0) && !gate.HasQuestGate)
                Plugin.L.LogWarning($"VisitAPI: raid NPC entry {d.Source ?? d.Id} has 'done' / 'undone' but no 'requiresQuest' quest to read them from; its condition is never met.");
            return d;
        }
        Plugin.L.LogWarning($"VisitAPI: a raid NPC entry is incomplete and was skipped ({d.Source ?? d.Id ?? "no id"}).");
        return null;
    }

    /// 读 `done` / `undone`（目标打勾了 / 没打勾门才开）和 `auto`（`true` 或 `{ within?, on? }`：自动开口，within 1～50 米）
    static void ReadM26(JsonElement e, Def d)
    {
        Strings(e, "done", d.Done);
        Strings(e, "undone", d.Undone);
        if (!e.TryGetProperty("auto", out var a)) return;
        d.Auto = a.ValueKind == JsonValueKind.True || a.ValueKind == JsonValueKind.Object;
        if (a.ValueKind != JsonValueKind.Object) return;
        if (a.TryGetProperty("within", out var w) && w.ValueKind == JsonValueKind.Number) d.AutoWithin = Math.Clamp((float)w.GetDouble(), 1f, 50f);
        d.AutoOn = Str(a, "on");
    }
}
