using System;
using System.Collections.Generic;
using System.Text.Json;
using Comfort.Common;
using EFT;
using EFT.AnimationSequencePlayer;
using EFT.Communications;
using EFT.Interactive;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UI.Subtitles;
using UnityEngine;
using Object = UnityEngine.Object;
using static VisitAPI.Client.Shared;   // Str / Num：读包 JSON

namespace VisitAPI.Client;

/// 战局区域上的字幕 / 语音 /「使用」提示（zones 里区域挂的 `subtitles`，写法见 Read）；字幕走原生字幕总管 SubtitlesAuthorityController，找不到 / 抛错才退回右上角通知。
/// 走进播：玩家拿到控制权后从外面走进区域（出生就在里面的，开始算数那一刻算）→ 门过了、once 允许 → 区域中心 3D 放声音 + 原生字幕；计时区带字幕的在计时满那一刻播（StayZones.Finish 调 Fire）。
/// 「使用」：镜头离点 ≤ dist 米、朝向在 radius 锥里、门过了 → 原生「按 F」（共享一个原生入口贴到准星前），按下去不开对话、放声音 + 字幕，completeOnUse 时替玩家「走进」区域；冷却 1.5 秒。
static class ZoneVoice
{
    internal sealed class Line
    {
        /// 文案键；Start / End 是字幕显示的起止秒。
        public string Key;
        public float Start, End = 5f;
    }

    internal sealed class Variant
    {
        /// `audio`：包里 audio\ 下的声音文件名（只写日志）；`audioUrl`：服务端给的网址，空 = 只有字幕。
        public string Audio, AudioUrl;
        public readonly List<Line> Lines = new();
    }

    internal sealed class Use
    {
        /// `prompt` 提示语文案键（空 = 原生 "Use"）；`trader` 挂的商人（interact 或 subtitles 上写都认；不写 = 空串；原生出「按 F」不读商人，见 RaidTriggers.QuestTrader）。
        public string Prompt, Trader;
        /// `dist` 镜头离点最远几米、`radius` 朝向锥半径（米）。
        public float Dist = 2.5f, Radius = 0.6f;
        /// interact.at 的三个分量，缺的用区域中心
        public float? AtX, AtY, AtZ;
        /// `completeOnUse`：按 F 时替玩家走进区域；默认 true，写 false 才关。
        public bool CompleteOnUse = true;
    }

    internal sealed class Rule
    {
        /// `quest` / `statuses`：任务门。
        public string Quest;
        public readonly List<int> Statuses = new();
        /// `once` 不写 = 每局一次，写 "always" = 每次都播。
        public bool OncePerRaid = true;
        /// `volume`：0～1。
        public float Volume = 0.8f;
        public readonly List<Line> Lines = new();
        public readonly List<Variant> Pool = new();
        public Use Use;

        public Variant Pick()
        {
            if (Pool.Count > 0) return Pool[UnityEngine.Random.Range(0, Pool.Count)];
            var v = new Variant();
            v.Lines.AddRange(Lines);
            return v;
        }
    }

    /// 这一局放下了的、带字幕的区域
    sealed class Spot
    {
        public Zone Zone;
        public GameObject Go;
        public TriggerWithId Trigger;
        public Vector3 At;
        public bool Inside, Played, Announced;
        public float CoolUntil;
    }

    const string Scope = "raid";
    /// 原生文案键（各语言都有：使用 / USE …）。
    const string DefaultPrompt = "Use";
    /// 入口贴到准星前多远（米）。
    const float HoldDistance = 0.6f;
    /// 「使用」冷却（秒）。
    const float Cooldown = 1.5f;
    static readonly Vector3 Parking = new(0f, -2000f, 0f);

    static readonly List<Spot> spots = new();
    static bool hasUse;
    static GameObject go;
    static RaidDialogEntryPoint ep;
    static Spot offered;
    static SubtitlesAuthorityController authority;
    static bool subtitled;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(UsePatch)); }
        catch (Exception e) { Plugin.L.LogError("VisitAPI: patch ZoneVoice.UsePatch failed, zone use points will not react to F: " + e.GetBaseException().Message); }
    }

    // ───────────────────────── 读数据 ─────────────────────────

    /// ZoneSource.Read 读每条区域时调，解析 `subtitles: { quest, statuses, once, volume, lines: [{ key, start, end }], pool: [{ audio, audioUrl, lines }], interact: { prompt, dist, radius, at, completeOnUse, trader } }`（数字一律按 double 读）；没有 lines 也没有 pool 就忽略。
    internal static Rule Read(JsonElement zone)
    {
        if (!zone.TryGetProperty("subtitles", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        var r = new Rule
        {
            Quest = Str(s, "quest"),
            OncePerRaid = !string.Equals(Str(s, "once"), "always", StringComparison.OrdinalIgnoreCase),
            Volume = Num(s, "volume") ?? 0.8f,
            Use = ReadUse(s)
        };
        ReadStatuses(s, r.Statuses);
        ReadLines(s, r.Lines);
        if (s.TryGetProperty("pool", out var pool) && pool.ValueKind == JsonValueKind.Array)
            foreach (var v in pool.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                var variant = new Variant { Audio = Str(v, "audio"), AudioUrl = Str(v, "audioUrl") };
                ReadLines(v, variant.Lines);
                r.Pool.Add(variant);
            }
        if (r.Lines.Count > 0 || r.Pool.Count > 0) return r;
        Plugin.L.LogWarning($"VisitAPI: zone {ZoneSource.IdOf(zone)}: subtitles have neither lines nor pool, ignored.");
        return null;
    }

    static Use ReadUse(JsonElement s)
    {
        if (!s.TryGetProperty("interact", out var it) || it.ValueKind != JsonValueKind.Object) return null;
        var u = new Use
        {
            Prompt = Str(it, "prompt"),
            Trader = Str(it, "trader") ?? Str(s, "trader"),
            Dist = Num(it, "dist") ?? 2.5f,
            Radius = Num(it, "radius") ?? 0.6f,
            CompleteOnUse = !(it.TryGetProperty("completeOnUse", out var c) && c.ValueKind == JsonValueKind.False)
        };
        if (string.IsNullOrEmpty(u.Prompt)) u.Prompt = null;
        if (it.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Object)
            (u.AtX, u.AtY, u.AtZ) = (Num(at, "x"), Num(at, "y"), Num(at, "z"));
        return u;
    }

    static void ReadLines(JsonElement o, List<Line> into)
    {
        if (!o.TryGetProperty("lines", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var l in arr.EnumerateArray())
        {
            var key = l.ValueKind == JsonValueKind.Object ? Str(l, "key") : null;
            if (!string.IsNullOrEmpty(key)) into.Add(new Line { Key = key, Start = Num(l, "start") ?? 0f, End = Num(l, "end") ?? 5f });
        }
    }

    /// statuses：数字；也认原生状态名（"Started" 这种，和 requiresQuest 一样）。
    static void ReadStatuses(JsonElement s, List<int> into)
    {
        if (!s.TryGetProperty("statuses", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var v in arr.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.Number) into.Add((int)Math.Round(v.GetDouble()));
            else if (v.ValueKind == JsonValueKind.String && Enum.TryParse<EFT.Quests.EQuestStatus>(v.GetString(), true, out var st)) into.Add((int)st);
        }
    }

    // ───────────────────────── 放下 / 走进 ─────────────────────────

    /// RaidTriggers.Create 放好一个区域后调（局内门开了补放的也走这里）。
    /// 自己兜住异常：出错只丢字幕，不能连累区域本身（它在 Create 的 try 里）。
    internal static void Placed(Zone z, GameObject box)
    {
        if (z?.Voice == null || box == null) return;
        try { Register(z, box); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: zone {z.Id}: subtitles could not be set up, the zone itself still works: {e.GetBaseException().Message}"); }
    }

    /// 登记一个带字幕的区域（对话点上的字幕忽略）。
    static void Register(Zone z, GameObject box)
    {
        if (z.IsDialogPoint)
        {
            Shared.WarnOnce("zone-voice-dialog-" + z.Id, $"zone {z.Id}: subtitles on a dialog point are ignored.");
            return;
        }
        var spot = new Spot { Zone = z, Go = box, At = AtOf(z), Trigger = box.GetComponent(Il2CppType.Of<TriggerWithId>())?.TryCast<TriggerWithId>() };
        // 「使用」区（completeOnUse）：盒子本身关掉，走进去不算、按 F 才算。计时区的盒子由计时区自己管，「使用」不管它
        if (z.Voice.Use is { CompleteOnUse: true } && !z.IsStay)
        {
            var collider = box.GetComponent<BoxCollider>();
            if (collider != null) collider.enabled = false;
        }
        spots.Add(spot);
        hasUse |= z.Voice.Use != null && !z.IsStay;
        // 进图就先把声音取好：第一次播的时候声音别比字幕晚
        foreach (var v in z.Voice.Pool)
            if (!string.IsNullOrEmpty(v.Audio)) PackAudio.Get(v.AudioUrl, v.Audio, Scope, null);
        if (Plugin.Verbose.Value) Plugin.L.LogInfo($"VisitAPI: zone {z.Id} carries subtitles{(z.Voice.Use != null ? " with a use point" : "")}.");
    }

    /// 声音从哪出 / 「使用」的那个点：interact.at（缺的分量用区域中心），没写就是区域中心。
    static Vector3 AtOf(Zone z)
    {
        var u = z.Voice?.Use;
        return new Vector3(u?.AtX ?? z.X, u?.AtY ?? z.Y, u?.AtZ ?? z.Z);
    }

    /// 战局里每 0.25 秒（RaidWatcher.TickRaid；自己量位置，不挂原生 TriggerEnter）：触发区开始算数以后（RaidTriggers.ZonesLive）
    /// 从外面走进某个带字幕的区域（盒子开着：enter N 没到点的不播）就播；出生就在里面的，开始算数那一刻算走进。「使用」区、计时区不在这里播。
    internal static void TickWalkIn(GameWorld world)
    {
        if (spots.Count == 0 || !RaidTriggers.ZonesLive) return;
        var player = world?.MainPlayer;
        if (player == null) return;
        var pos = player.Transform.position;
        foreach (var s in spots)
        {
            if (s.Go == null || s.Zone.Voice.Use != null || s.Zone.IsStay) continue;
            var inside = s.Go.activeSelf && RaidTriggers.Contains(s.Go, pos);
            if (inside && !s.Inside) Fire(s, s.Played ? "walked in again" : "walked in");
            s.Inside = inside;
        }
    }

    /// 计时区计时满了（StayZones.Finish 调）。
    internal static void Fire(Zone z, string why)
    {
        foreach (var s in spots)
            if (s.Zone == z) { Fire(s, why); return; }
    }

    static void Fire(Spot s, string why)
    {
        var rule = s.Zone.Voice;
        if ((s.Played && rule.OncePerRaid) || !GateOpen(rule)) return;
        s.Played = true;
        Play(rule, s.At, $"zone {s.Zone.Id}, {why}");
    }

    /// 任务门：没写任务 = 不设门；写了任务就得在任务表里，statuses 空 = 任意状态。读不到就放行（同 RaidTriggers.QuestGateMet）。
    static bool GateOpen(Rule r)
    {
        if (string.IsNullOrEmpty(r.Quest)) return true;
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            var quest = world?.MainPlayer?.QuestController?.Quests?.GetConditional(r.Quest);
            return quest != null && (r.Statuses.Count == 0 || r.Statuses.Contains((int)quest.QuestStatus));
        }
        catch { return true; }
    }

    // ───────────────────────── 播 ─────────────────────────

    /// 播一组：pool 里随机挑一组（没有 pool 用 lines）→ 有声音就在那一点 3D 放（原生 BetterAudio，见 PackAudio.PlayAt）+ 原生字幕。
    static void Play(Rule rule, Vector3 at, string why)
    {
        var pick = rule.Pick();
        var volume = rule.Volume;
        if (!string.IsNullOrEmpty(pick.Audio))
            PackAudio.Get(pick.AudioUrl, pick.Audio, Scope, clip => PackAudio.PlayAt(clip, at, volume));
        Subtitles(pick.Lines);
        Plugin.L.LogInfo($"VisitAPI: zone voice played ({why}{(string.IsNullOrEmpty(pick.Audio) ? "" : ", sound " + pick.Audio)}).");
    }

    /// 原生字幕总管放字幕：和原生字幕轨同一个形状 {key, start, end}，键是包 locales 里的普通文案键，它自己翻译、按时间轴显示。
    /// 找不到总管、或者它抛错 → 退一步，用右上角的原生通知把每句的字显示出来（样子不一样，但字不丢）。
    static void Subtitles(List<Line> lines)
    {
        if (lines.Count == 0) return;
        try
        {
            var ctrl = Authority() ?? throw new InvalidOperationException("SubtitlesAuthorityController not found");
            var list = new Il2CppSystem.Collections.Generic.List<SubtitleParams>();
            foreach (var l in lines)
            {
                var p = new SubtitleParams();
                p.Key = l.Key;
                p.Start = l.Start;
                p.End = l.End;
                list.Add(p);
            }
            ctrl.StartSubtitles(ESubtitlesSource.Common, list.Cast<Il2CppSystem.Collections.Generic.IEnumerable<SubtitleParams>>(), null);
            subtitled = true;
        }
        catch (Exception e)
        {
            Shared.WarnOnce("zone-subtitles", "native subtitles failed, zone subtitles fall back to notifications: " + e.GetBaseException().Message);
            foreach (var l in lines) Notify(l.Key);
        }
    }

    /// 原生字幕总管（Preloader UI/…/SubtitlesController 上那个）。⚠️ 要跳过不在场景里的预制体（scene 无效的）。
    static SubtitlesAuthorityController Authority()
    {
        if (authority != null) return authority;
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<SubtitlesAuthorityController>()))
        {
            var c = o.TryCast<SubtitlesAuthorityController>();
            if (c != null && c.gameObject.scene.IsValid()) { authority = c; break; }
        }
        return authority;
    }

    static void Notify(string key)
    {
        string text;
        try { text = key.Localized(); }
        catch { text = key; }
        try { NotificationManager.DisplayMessageNotification(text); }
        catch { }
    }

    // ───────────────────────── 「使用」 ─────────────────────────

    /// 每帧（RaidWatcher，战局里）：准星对着某个「使用」点（镜头离点 ≤ dist、水平朝向在锥里）、门开着、没在冷却、屏幕上没有对话 / 旁白占着
    /// → 把共享的原生入口贴到准星前（原生交互射线一定打得到它，出的是原生「按 F」）；不满足就停到远处。
    internal static void TickUse()
    {
        if (!hasUse) return;
        var cam = Camera.main;
        var best = cam != null && !Busy() ? BestUse(cam.transform.position, cam.transform.forward) : null;
        if (best == null) { Park(); return; }
        if (go == null && !Make()) return;
        if (offered != best) Configure(best);
        offered = best;
        go.transform.position = cam.transform.position + cam.transform.forward * HoldDistance;
    }

    /// 选当前能「使用」的最近一个点。
    static Spot BestUse(Vector3 camPos, Vector3 forward)
    {
        Spot best = null;
        var bestDistance = float.MaxValue;
        foreach (var s in spots)
        {
            var u = s.Zone.Voice.Use;
            if (u == null || s.Zone.IsStay || s.Go == null || !s.Go.activeSelf || Time.unscaledTime < s.CoolUntil) continue;
            var d = Vector3.Distance(camPos, s.At);
            if (d > u.Dist || d >= bestDistance || !RaidTriggers.Facing(camPos, forward, s.At, u.Radius) || !GateOpen(s.Zone.Voice)) continue;
            best = s;
            bestDistance = d;
        }
        return best;
    }

    /// 屏幕上有别的东西占着：对话框 / 旁白 / 战局 NPC 对话；不是正常战斗界面（开着背包这类）。同 TriggerAuto.Busy。
    static bool Busy()
    {
        if (NarrationBox.Active || NpcTalk.Active || DialogEndFallback.ScreenOpen) return true;
        try
        {
            var battle = MonoBehaviourSingleton<CommonUI>.Instance?.EftBattleUIScreen;
            return battle != null && !battle.gameObject.activeInHierarchy;
        }
        catch { return true; }
    }

    /// 入口换成这个点的提示语。原生出「按 F」不读商人（同 RaidTriggers.QuestTrader），写了 trader 就挂上、没写挂空串；按下去不会开对话。
    static void Configure(Spot s)
    {
        var u = s.Zone.Voice.Use;
        ep._traderId = u.Trader ?? "";
        ep._pointId = "visitapi.use." + s.Zone.Id;
        ep._actionNameLocaleKey = u.Prompt ?? DefaultPrompt;
        ep._interactionDistance = 2f;
        ep._interactionDistanceSqr = 4f;
        if (s.Announced) return;
        s.Announced = true;
        Plugin.L.LogInfo($"VisitAPI: use point {s.Zone.Id} in reach, interaction offered ('{ep._actionNameLocaleKey}').");
    }

    static void Park()
    {
        if (go == null || offered == null) return;
        go.transform.position = Parking;
        offered = null;
    }

    /// 建共享的原生入口。⚠️ 做法同 RaidNpcs.Make / RaidTriggers.MakeDialogPoint：先关着挂组件（Awake 依赖那些字段）、层 22（Interactive）、
    /// 0.5 米小碰撞体（射线从碰撞体内部出发打不中它）、填好字段再打开。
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
            // 建不成时 TickUse 每帧都会再试：只报第一次，不刷屏
            Shared.WarnOnce("zone-use-build", "could not build the zone use point: " + e.GetBaseException().Message);
            if (go != null) Object.Destroy(go);
            go = null;
            ep = null;
            return false;
        }
    }

    /// 玩家对着「使用」点按了 F：放声音 + 字幕；completeOnUse 时替他「走进」这个区域（手动 TriggerEnter，目标照原生的路打勾，同计时区）；冷却 1.5 秒。
    static void Used()
    {
        var s = offered;
        if (s == null || Time.unscaledTime < s.CoolUntil) return;
        s.CoolUntil = Time.unscaledTime + Cooldown;
        Park();
        Play(s.Zone.Voice, s.At, $"zone {s.Zone.Id}, used");
        if (!s.Zone.Voice.Use.CompleteOnUse || s.Trigger == null) return;
        var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
        if (player == null) return;
        s.Trigger.TriggerEnter(player);
        Plugin.L.LogInfo($"VisitAPI: use point {s.Zone.Id} used, zone trigger fired.");
    }

    /// 出局 / 进新的一局（RaidTriggers.Clear 调）。
    internal static void Clear()
    {
        if (go != null) Object.Destroy(go);
        go = null;
        ep = null;
        offered = null;
        spots.Clear();
        hasUse = false;
        if (subtitled)
        {
            try { authority?.StopSubtitles(ESubtitlesSource.Common); }
            catch { }
            subtitled = false;
        }
        PackAudio.Release(Scope);
    }

    /// 按 F 原生执行的是入口的 `_InteractionStates_b__9_0()`（里面就是 StartDialog，TriggerAuto 也靠这个名字）。
    /// 是我们的「使用」点就不开对话，换成「使用」；别的入口原样放行。
    [HarmonyPatch(typeof(RaidDialogEntryPoint), nameof(RaidDialogEntryPoint._InteractionStates_b__9_0))]
    static class UsePatch
    {
        static bool Prefix(RaidDialogEntryPoint __instance)
        {
            bool ours;
            try { ours = ep != null && __instance != null && __instance.Pointer == ep.Pointer; }
            catch { return true; }
            if (!ours) return true;
            try { Used(); }
            catch (Exception e) { Shared.WarnOnce("zone-use", "using a zone failed: " + e.GetBaseException().Message); }
            return false;
        }
    }
}
