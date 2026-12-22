using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Str：读包 JSON

namespace VisitAPI.Client;

/// 对话结束给玩家上原生的身体效果：剧情包 `effects\*.json`，一条 = `{ id, talk: { script, node }, contusion?: { seconds, strength }, tunnelVision?: { seconds }, stun?: { seconds, strength }, disorientation?: { seconds } }`（服务端把节点换成那个节点第一句台词的 id，`talk.line`）。
/// 对话执行到那一句（TalkSpawns 的台词钩子）就记下；对话框见过开着、又关了，就用原生 ActiveHealthController 的 DoContusion / ApplyPerkTunnelVision / DoStun / DoDisorientation 上效果。只在战局里。
static class DialogueEffects
{
    sealed class Def
    {
        public string Id, Line;
        public float ContusionSeconds, ContusionStrength = 1f, TunnelSeconds, StunSeconds, StunStrength = 1f, DisorientSeconds;
    }

    static readonly ServerTable<List<Def>> table = new("/visitapi/effects", "no dialogue effects", Parse, () => new List<Def>());
    /// 已经执行到那一句、等对话框关的；见过对话框开着没有
    static readonly List<Def> armed = new();
    static bool sawOpen;

    /// 有没有写效果（TalkSpawns 的台词钩子据此决定要不要读台词 id）
    internal static bool Listening => All().Count > 0;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; if (n > 0) Plugin.L.LogInfo($"VisitAPI: {n} dialogue effect(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: dialogue effect prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 进图 / 出图（RaidWatcher）
    public static void Clear()
    {
        armed.Clear();
        sawOpen = false;
    }

    /// 对话执行到一句台词（TalkSpawns 的台词钩子）：是哪条效果的那一句就记下，等对话关
    internal static void OnLine(string id)
    {
        if (id == null) return;
        foreach (var d in All())
        {
            if (d.Line != id || armed.Contains(d)) continue;
            armed.Add(d);
            // 这一刻对话框就开着（正常都是），记下来；否则那句一出来不到 0.25 秒就关了的话，Tick 从没见过「开着」，效果一直挂着
            sawOpen = RaidCompanion.DialogOpen();
            Plugin.L.LogInfo($"VisitAPI: dialogue effect {d.Id}: its line came up; applying when the dialogue closes.");
        }
    }

    /// RaidWatcher 战局里 0.25 秒一次：记下了、对话框见过开着、现在关了 → 上效果。藏身处里不上（RaidWatcher 把藏身处也当「在局里」），记下的作废
    public static void Tick(GameWorld world)
    {
        if (armed.Count == 0) return;
        if (world?.LocationId?.IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0) { armed.Clear(); return; }
        if (RaidCompanion.DialogOpen()) { sawOpen = true; return; }
        if (!sawOpen) return;
        var me = world?.MainPlayer;
        foreach (var d in armed) Apply(d, me);
        armed.Clear();
        sawOpen = false;
    }

    static void Apply(Def d, Player me)
    {
        var hc = me?.ActiveHealthController;
        if (hc == null || me.HealthController?.IsAlive != true) return;
        try
        {
            if (d.ContusionSeconds > 0f) hc.DoContusion(d.ContusionSeconds, d.ContusionStrength);
            if (d.TunnelSeconds > 0f) hc.ApplyPerkTunnelVision(d.TunnelSeconds);
            if (d.StunSeconds > 0f) hc.DoStun(d.StunSeconds, d.StunStrength);
            if (d.DisorientSeconds > 0f) hc.DoDisorientation(d.DisorientSeconds);
            Plugin.L.LogInfo($"VisitAPI: dialogue effect {d.Id} applied (contusion {d.ContusionSeconds:0.#} s x{d.ContusionStrength:0.##}, "
                + $"tunnel vision {d.TunnelSeconds:0.#} s, stun {d.StunSeconds:0.#} s, disorientation {d.DisorientSeconds:0.#} s).");
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: dialogue effect {d.Id} could not be applied: {e.GetBaseException().Message}"); }
    }

    // ───────────────────────── 取数据 ─────────────────────────

    /// 全部效果；还没取到时是空的（取法见 ServerTable）
    static List<Def> All() => table.Get();

    /// 读服务端回的全部效果：读不动读到多少算多少
    static List<Def> Parse(string json)
    {
        var list = new List<Def>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) return list;
            foreach (var e in root.EnumerateArray())
            {
                var d = Read(e);
                if (d != null) list.Add(d);
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/effects, no dialogue effects this session: " + e.GetBaseException().Message); }
        return list;
    }

    /// 一条效果。⚠️ 在后台线程跑：只用托管的 Math，别碰引擎。没有台词 id（服务端找不到节点）的跳过
    static Def Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var d = new Def { Id = Str(e, "id") ?? "?" };
        if (e.TryGetProperty("talk", out var talk) && talk.ValueKind == JsonValueKind.Object) d.Line = Str(talk, "line");
        (d.ContusionSeconds, d.ContusionStrength) = Pair(e, "contusion", d.ContusionStrength);
        (d.TunnelSeconds, _) = Pair(e, "tunnelVision", 0f);
        (d.StunSeconds, d.StunStrength) = Pair(e, "stun", d.StunStrength);
        (d.DisorientSeconds, _) = Pair(e, "disorientation", 0f);
        if (d.Line != null) return d;
        Plugin.L.LogWarning($"VisitAPI: dialogue effect {d.Id}: its dialogue node was not found on the server (see the server log), skipped.");
        return null;
    }

    /// `{ seconds, strength? }`：秒数夹在 0～120、强度 0～1
    static (float seconds, float strength) Pair(JsonElement e, string key, float strength)
    {
        if (!e.TryGetProperty(key, out var o) || o.ValueKind != JsonValueKind.Object) return (0f, strength);
        var s = o.TryGetProperty("seconds", out var v) && v.ValueKind == JsonValueKind.Number ? Math.Clamp((float)v.GetDouble(), 0f, 120f) : 0f;
        if (o.TryGetProperty("strength", out var k) && k.ValueKind == JsonValueKind.Number) strength = Math.Clamp((float)k.GetDouble(), 0f, 1f);
        return (s, strength);
    }
}
