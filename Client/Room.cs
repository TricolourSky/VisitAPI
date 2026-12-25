using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Alive：人活着没；WarnOnce：同一句一局只报一次

namespace VisitAPI.Client;

/// 联机的房间（FIKA）。规矩：谁的任务到了都刷、一局只刷一份；同伴跟房主，房主没到就跟任务到了的那个人；同伴打死的、带着走到的，房间里正在做这一步的人都算。
/// 做法：每台机器判自己的门，变了就报给房主；兵只有房主刷，场上的事（谁能聊、剧情事件、变量、击杀）由房主告诉大家。
/// 收发在 VisitAPI.Fika.dll（FikaLink 只在装了 FIKA 时加载），一条消息 = 种类 + 一段文字（字段用制表符隔开），都在主线程来。没接上 = 单人：这里当场返回，和没有联机时一样。
/// ⚠️ 房主不能直接读队友的任务来判：FIKA 只在任务「状态」变了才发打了勾的目标，同一局里刚打的勾房主看不到。
public static class Room
{
    enum Seat { Alone, Host, Client }

    /// 一条刷兵条目在一个队友那里怎么样（他报来的）：门开着、进图时就开着、这一局还可能开、leave 门开了、带路等的目标打勾了、还差几只（-1 = 没写 remaining）
    internal readonly record struct Gate(bool Open, bool AtStart, bool Could, bool Leave, bool Lead, int Left);

    /// 房主记的一个队友
    sealed class Mate
    {
        public string Id;
        public readonly Dictionary<string, Gate> Gates = new(StringComparer.Ordinal);
        /// 门开着的战局 NPC 条目（npcs 的 id）
        public readonly HashSet<string> Npcs = new(StringComparer.Ordinal);
        /// 他的对话框这会儿开着
        public bool Screen;
    }

    /// 两边说的话对不对得上（改了消息的写法就加一）
    const string Version = "1";
    /// 客机没收到回音时每隔几秒再打一次招呼、最多几次；门多久看一次变没变
    const float HelloEvery = 3f, GatesEvery = 1f;
    const int MaxHellos = 10;
    /// 开打以后最多等队友报到这么久（秒）
    const float ExpectFor = 20f;
    /// 替玩家按了 F 以后这么久（秒）对话屏还没开 = 没抢到。⚠️ 要比 TriggerAuto.OpenGap 短：下一次自动开口之前得先认完上一次
    const float OpenWait = 2.5f;

    static Seat seat;
    static Action<string, string, string, string> send;
    static Func<string, bool> gone, down;
    static bool inRaid, met, screen;
    static float startedAt = -1f, nextHello, nextGates, undoAt;
    static int hellos;
    static string lastGates, lastBots;
    static Action undo;
    static readonly List<Mate> mates = new();
    /// 房主说过的事（剧情事件、变量）：后来打招呼的人补说一遍
    static readonly List<(string kind, string body)> told = new();

    /// 我是专用主机：没有自己的玩家，GameWorld.MainPlayer 一直是空的（房间连上到断开之间为真）
    public static bool Headless { get; private set; }

    /// 我进的是别人的房间：不刷兵，门报给房主
    internal static bool Joined => seat == Seat.Client;

    /// 我是房主，房间里有装着 VisitAPI 的队友（或者我是专用主机）
    internal static bool Crowded => seat == Seat.Host && (Headless || mates.Count > 0);

    // ───────────────────────── VisitAPI.Fika.dll 调的 ─────────────────────────

    /// 连上房间了。sender(给谁, 我是谁, 种类, 内容)，给谁空着 = 房主发给所有打过招呼的人、客机发给房主；
    /// left(档案 id) = 这个人撤离了没有；downed(档案 id) = 他倒在地上等人救（FIKA 的「倒地可救」，默认关着）
    public static void Open(bool host, bool headless, Action<string, string, string, string> sender, Func<string, bool> left, Func<string, bool> downed)
    {
        seat = host ? Seat.Host : Seat.Client;
        Headless = headless;
        send = sender;
        gone = left;
        down = downed;
        Plugin.L.LogInfo($"VisitAPI: FIKA room open, this machine is {(headless ? "a headless host" : host ? "the host" : "a client")}.");
    }

    /// 房间没了：回到单人
    public static void Close()
    {
        Reset();
        seat = Seat.Alone;
        Headless = false;
        send = null;
        gone = down = null;
    }

    /// 收到一条。还没进图 / 已经出图的不认（客机隔几秒会再打招呼）
    public static void Receive(string from, string kind, string body)
    {
        if (!inRaid || seat == Seat.Alone || string.IsNullOrEmpty(kind)) return;
        try
        {
            if (seat == Seat.Host) FromMate(from ?? "", kind, body ?? "");
            else FromHost(kind, body ?? "");
        }
        catch (Exception e) { WarnOnce("Room." + kind, $"could not handle '{kind}' from the FIKA room: {e.GetBaseException().Message}"); }
    }

    /// 队友断线了：他报的都不算了
    public static void Lost(string id)
    {
        if (mates.RemoveAll(m => m.Id == id) > 0) Plugin.L.LogInfo("VisitAPI: a player left the FIKA room; their quests no longer count.");
    }

    /// 按下这个对话入口要不要先占位（FIKA 一个点一次只许一个人）：按 F 做任务动作的点、这一刻不该开的对话点都不占
    public static bool NeedsClaim(RaidDialogEntryPoint ep) => RaidTriggers.PressZone(ep) == null && !RaidTriggers.DialogWithheld(ep, quiet: true);

    // ───────────────────────── 一局 ─────────────────────────

    /// 进图（RaidWatcher，排在各模块前面）
    internal static void Begin()
    {
        Reset();
        inRaid = true;
    }

    /// 出图；进图前也调
    internal static void Reset()
    {
        inRaid = met = screen = false;
        startedAt = -1f;
        nextHello = nextGates = undoAt = 0f;
        hellos = 0;
        lastGates = lastBots = null;
        undo = null;
        mates.Clear();
        told.Clear();
    }

    /// RaidWatcher 战局里 0.25 秒一次
    internal static void Tick(GameWorld world)
    {
        if (seat == Seat.Alone) return;
        if (startedAt < 0f && Started()) startedAt = Time.unscaledTime;
        WatchUndo();
        if (seat == Seat.Client && startedAt >= 0f) TickClient(world);
    }

    /// 原生战局开打了没有（读图、FIKA 房主停在「启动战局」等人都不算）
    internal static bool Started()
    {
        try { return Singleton<AbstractGame>.Instantiated && Singleton<AbstractGame>.Instance.Status == GameStatus.Started; }
        catch { return false; }
    }

    /// 客机：先打招呼（带着自己的门），有回音以后对话框开关、门变了各报一次
    static void TickClient(GameWorld world)
    {
        var now = Time.unscaledTime;
        if (!met) { SayHello(world, now); return; }
        var open = RaidCompanion.DialogOpen();
        if (open != screen) { screen = open; Send("screen", open ? "1" : "0"); }
        if (now < nextGates) return;
        nextGates = now + GatesEvery;
        var gates = Gates(world);
        if (gates == lastGates) return;
        lastGates = gates;
        Send("gates", gates);
    }

    static void SayHello(GameWorld world, float now)
    {
        if (hellos >= MaxHellos || now < nextHello) return;
        nextHello = now + HelloEvery;
        if (++hellos == MaxHellos)
            Plugin.L.LogWarning("VisitAPI: the host of this FIKA room does not answer (no VisitAPI, or no VisitAPI.Fika.dll, on that machine); story bots only follow the host's quests this raid.");
        lastGates = Gates(world);
        Send("hello", Version + "\n" + lastGates);
    }

    /// 我这边的门：每条刷兵条目一行（StorySpawns.Report），门开着的战局 NPC 条目一行一个、前面加 *
    static string Gates(GameWorld world) => StorySpawns.Report(world) + RaidNpcs.OpenIds();

    // ───────────────────────── 收 ─────────────────────────

    static void FromMate(string from, string kind, string body)
    {
        if (kind == "hello") { Hello(from, body); return; }
        var m = mates.Find(x => x.Id == from);
        var who = m != null ? PlayerOf(from) : null;
        if (who == null) return;   // 没打过招呼的 / 已经不在局里的不认
        var f = body.Split('\t');
        switch (kind)
        {
            case "gates": Learn(m, body); return;
            case "screen": m.Screen = body == "1"; return;
            case "line": TalkSpawns.FromMate(who, f[0], f.Length > 1 ? f[1].Split(',') : Array.Empty<string>()); return;
            case "talk": RaidNpcs.TalkTo(body, who); return;
            case "zone": StayZones.FromMate(who, f); return;
            case "say": EscortCommands.FromMate(who, body); return;
        }
    }

    static void FromHost(string kind, string body)
    {
        var f = body.Split('\t');
        switch (kind)
        {
            case "hello": Met(); return;
            case "bots": RaidNpcs.Learn(body); return;
            case "event": StoryEvents.Raise(body); return;
            case "var": StoryEvents.FromHost(f); return;
            case "kill": RaidCompanion.CountKill(f); return;
            case "order": EscortCommands.Obeyed(body); return;
        }
    }

    /// 客机：房主有回音了
    static void Met()
    {
        if (met) return;
        met = true;
        Plugin.L.LogInfo("VisitAPI: the host of this FIKA room answered; it spawns story bots for this player's quests too.");
    }

    /// 房主：队友打招呼（重连的会再打一次）。先回音，把说过的事补给他，再记下他的门
    static void Hello(string from, string body)
    {
        var cut = body.IndexOf('\n');
        var version = cut < 0 ? body : body.Substring(0, cut);
        if (version != Version) { WarnOnce("Room.version", $"a player in the FIKA room has another VisitAPI version (protocol {version}, here {Version}); their quests are not counted. Everyone needs the same VisitAPI."); return; }
        if (PlayerOf(from) == null) return;   // 他的人还没在这边生出来：不回音，他隔几秒再来
        var m = mates.Find(x => x.Id == from);
        if (m == null) mates.Add(m = new Mate { Id = from });
        Send("hello", Version, from);
        foreach (var (kind, text) in told) Send(kind, text, from);
        if (lastBots != null) Send("bots", lastBots, from);
        Plugin.L.LogInfo($"VisitAPI: {NameOf(PlayerOf(from))} joined with VisitAPI; story bots now also come for their quests.");
        Learn(m, cut < 0 ? "" : body.Substring(cut + 1));
    }

    /// 房主：记下队友这会儿的门（StorySpawns.Report / RaidNpcs.OpenIds 写的那几行），该补刷的补刷
    static void Learn(Mate m, string text)
    {
        m.Gates.Clear();
        m.Npcs.Clear();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0) continue;
            if (line[0] == '*') { m.Npcs.Add(line.Substring(1)); continue; }
            var f = line.Split('\t');
            if (f.Length < 3) continue;
            m.Gates[f[0]] = new Gate(f[1].Contains('o'), f[1].Contains('s'), f[1].Contains('c'), f[1].Contains('l'), f[1].Contains('d'),
                int.TryParse(f[2], out var left) ? left : -1);
        }
        StorySpawns.MateReported(Singleton<GameWorld>.Instance);
    }

    // ───────────────────────── 发 ─────────────────────────

    static void Send(string kind, string body, string to = null)
    {
        try { send?.Invoke(to, Singleton<GameWorld>.Instance?.MainPlayer?.ProfileId ?? "", kind, body); }
        catch (Exception e) { WarnOnce("Room.send", $"could not send '{kind}' to the FIKA room: {e.GetBaseException().Message}"); }
    }

    /// 客机告诉房主一件事（房主没回过音就不说）
    internal static void Ask(string kind, string body)
    {
        if (seat == Seat.Client && met) Send(kind, body);
    }

    /// 房主告诉大家一件事；keep = 后来的人也要知道（剧情事件、变量）
    internal static void Tell(string kind, string body, bool keep = false)
    {
        if (seat != Seat.Host) return;
        if (keep) told.Add((kind, body));
        if (mates.Count > 0) Send(kind, body);
    }

    /// 房主只告诉一个人
    internal static void Answer(Player who, string kind, string body)
    {
        if (seat == Seat.Host && who != null) Send(kind, body, who.ProfileId);
    }

    /// 房主：场上哪几个兵能聊（RaidNpcs.Announce），变了才说
    internal static void TellBots(string table)
    {
        if (table == (lastBots ?? "")) return;
        lastBots = table;
        Tell("bots", table);
    }

    // ───────────────────────── 问 ─────────────────────────

    static Player PlayerOf(string id)
    {
        try { return string.IsNullOrEmpty(id) ? null : Singleton<GameWorld>.Instance?.GetAlivePlayerByProfileID(id); }
        catch { return null; }
    }

    static string NameOf(Player p) => p?.Profile?.Info?.Nickname ?? "a player";

    /// 这个真人还在局里：活着（或倒在地上等人救）、没撤离（⚠️ 撤离了的房主身子还留在图上、也还活着；撤离了的队友 FIKA 从场上拿掉，手里这个对象还在）
    internal static bool Here(Player p)
    {
        if (seat == Seat.Alone || p == null) return Alive(p);
        try
        {
            var id = p.ProfileId;
            return (Alive(p) || down?.Invoke(id) == true) && (p.IsYourPlayer || PlayerOf(id) != null) && gone?.Invoke(id) != true;
        }
        catch { return false; }
    }

    static Mate MateOf(Player p) => p == null || mates.Count == 0 ? null : mates.Find(m => m.Id == p.ProfileId);

    /// 第一个「这条在他那里符合 which」、还在局里的队友（先打招呼的先算）；没有 = null
    internal static Player First(string key, Predicate<Gate> which)
    {
        foreach (var m in mates)
        {
            if (!m.Gates.TryGetValue(key, out var g) || !which(g)) continue;
            var p = PlayerOf(m.Id);
            if (Here(p)) return p;
        }
        return null;
    }

    internal static bool Any(string key, Predicate<Gate> which) => First(key, which) != null;

    /// 这条在这个人那里怎么样；不是队友（本机玩家 / 没打过招呼）回 false
    internal static bool GateOf(Player who, string key, out Gate gate)
    {
        gate = default;
        var m = MateOf(who);
        return m != null && m.Gates.TryGetValue(key, out gate);
    }

    /// 这一局还用得着这一条的队友里，还差得最多的有几只；没人报 = 0
    internal static int MostLeft(string key)
    {
        var most = 0;
        foreach (var m in mates)
            if (m.Gates.TryGetValue(key, out var g) && g.Could && g.Left > most) most = g.Left;
        return most;
    }

    /// 有队友的这条战局 NPC 条目门开着
    internal static bool AnyNpc(string id) => mates.Exists(m => m.Npcs.Contains(id));

    /// 这个人正开着对话框：本机玩家（who = null 也是）看自己的屏幕，队友看他报来的
    internal static bool InDialog(Player who)
    {
        var m = MateOf(who);
        return m != null ? m.Screen && Here(who) : who == null || who.IsYourPlayer ? RaidCompanion.DialogOpen() : false;
    }

    /// 还在局里的真人（单人 = 只有自己）
    internal static List<Player> People(GameWorld world)
    {
        var list = new List<Player>();
        var me = world?.MainPlayer;
        if (!Headless && Here(me)) list.Add(me);
        if (Crowded)
            foreach (var m in mates)
                if (PlayerOf(m.Id) is { } p && Here(p)) list.Add(p);
        return list;
    }

    /// 房主：刚开打、房间里还有真人没报到。没装 VisitAPI 的永远不会报，所以最多等 ExpectFor 秒
    internal static bool Expecting(GameWorld world)
    {
        if (seat != Seat.Host || startedAt >= 0f && Time.unscaledTime - startedAt > ExpectFor) return false;
        var alive = world?.AllAlivePlayersList;
        if (alive == null) return false;
        foreach (var p in alive)
            if (p != null && !p.IsAI && !p.IsYourPlayer && MateOf(p) == null) return true;
        return false;
    }

    // ───────────────────────── 对话点有人在用 ─────────────────────────

    /// 联机：这个对话点别人正在用
    internal static bool Occupied(string point)
    {
        if (seat == Seat.Alone) return false;
        try
        {
            var world = Singleton<GameWorld>.Instance;
            return world?.RaidDialogEntryController?.IsOccupiedByOther(point, world.MainPlayer.RaidId) == true;
        }
        catch { return false; }
    }

    /// 联机：刚替玩家按了 F。几秒里对话屏没开（那个点被别人先占了）就调 forget 把「这一局开过了」抹掉，过后再试；房间里没有别人就不记
    internal static void WatchOpen(Action forget)
    {
        if (!Joined && !Crowded) return;
        undo = forget;
        undoAt = Time.unscaledTime + OpenWait;
    }

    /// 对话屏开出来了（DialogStartPatches）：不用抹了
    internal static void Opened() => undo = null;

    static void WatchUndo()
    {
        if (undo == null || Time.unscaledTime < undoAt) return;
        var forget = undo;
        undo = null;
        forget();
    }
}
