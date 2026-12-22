using System;
using System.Collections.Generic;
using System.Text.Json;
using Comfort.Common;
using Diz.Jobs;
using EFT;
using EFT.Customization;
using UnityEngine;

namespace VisitAPI.Client;

/// 进图刷同伴时照服务端 /raid 回包的 looks（上衣 / 裤子套装、头、语音）换掉档案外观表，补加载新模型后才放人（EscortRaid 调）；加载失败或超时把改过的格子换回原样。
/// ⚠️ 必须夹在「生成档案」和「放人」之间：原生生成档案时按旧外观加载模型包、放人（Player.Init）时才照外观表穿，
/// 所以改完要照原生同一个调用 ObjectsFactory.LoadBundlesAndCreatePools(Raid, Local, GetAllPrefabPaths(false), General) 补加载。
static class EscortLooks
{
    sealed class Look
    {
        public string Upper, Lower, Head, Voice;
    }

    /// 套装、头、语音会改到的格子（失败时按改之前的值还原）
    static readonly EBodyModelPart[] Parts = { EBodyModelPart.Body, EBodyModelPart.Feet, EBodyModelPart.Head, EBodyModelPart.Hands, EBodyModelPart.Voice };
    const float LoadTimeout = 120f;

    /// 和代号同一个顺序；没设外观的是 null
    static readonly List<Look> looks = new();
    /// 换过外观的档案，和它改之前那几格的值（原来没有这一格记 null）。⚠️ MongoID 在互操作层里是包成类的值类型，不能写成可空结构体。
    static readonly List<(Profile profile, Dictionary<EBodyModelPart, MongoID> before)> changed = new();
    static Il2CppSystem.Threading.Tasks.Task load;
    static float started;

    /// 这一局订单里设了外观的有几个
    public static int Count
    {
        get
        {
            var n = 0;
            foreach (var l in looks) if (l != null) n++;
            return n;
        }
    }

    public static void Clear()
    {
        looks.Clear();
        changed.Clear();
        load = null;
    }

    static void Warn(string key, string message) => Shared.WarnOnce("EscortLooks." + key, message);

    /// 读 /raid 回包的 looks：[ { upper, lower, head, voice } | null ]，顺序同 names。
    public static void Read(JsonElement d)
    {
        looks.Clear();
        if (!d.TryGetProperty("looks", out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var x in list.EnumerateArray())
            looks.Add(x.ValueKind != JsonValueKind.Object ? null
                : new Look { Upper = Str(x, "upper"), Lower = Str(x, "lower"), Head = Str(x, "head"), Voice = Str(x, "voice") });
    }

    static string Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    // ───────────────────────── 换外观、补加载 ─────────────────────────

    /// 档案生成好、改完代号后由 EscortRaid 调：换外观并开始补加载。回 false = 没有要换的。
    public static bool Dress(Il2CppSystem.Collections.Generic.List<Profile> profiles)
    {
        changed.Clear();
        load = null;
        var solver = Singleton<CustomizationSolver>.Instance;
        if (solver == null || profiles == null || Count == 0) return false;
        for (var i = 0; i < profiles.Count && i < looks.Count; i++)
            if (looks[i] != null && profiles[i]?.Customization != null) Apply(solver, profiles[i], looks[i]);
        if (changed.Count == 0) return false;
        try
        {
            load = Load();
            started = Time.unscaledTime;
            return true;
        }
        catch (Exception e)
        {
            Undo("could not start loading their models: " + e.GetBaseException().Message);
            return false;
        }
    }

    /// 补加载完了（或放弃了）回 true；失败 / 超时把外观换回原样
    public static bool Ready()
    {
        if (load == null) return true;
        if (!load.IsCompleted)
        {
            if (Time.unscaledTime - started < LoadTimeout) return false;
            Undo($"their models did not load within {LoadTimeout:0} s");
            return true;
        }
        if (load.IsFaulted || load.IsCanceled)
            Undo("loading their models failed" + (load.Exception != null ? ": " + load.Exception.GetBaseException()?.Message : ""));
        else
            Plugin.L.LogInfo($"VisitAPI: AI teammate looks: models loaded after {Time.unscaledTime - started:0.0} s.");
        load = null;
        return true;
    }

    /// 一个干员：上衣、裤子走原生套装换装，头、语音直接换那一格；换了至少一格才记下来
    static void Apply(CustomizationSolver solver, Profile p, Look look)
    {
        var c = p.Customization;
        var before = Snapshot(c);
        var done = new List<string>();
        if (Suite(solver, c, look.Upper)) done.Add("upper suite " + look.Upper);
        if (Suite(solver, c, look.Lower)) done.Add("lower suite " + look.Lower);
        if (Head(solver, c, look.Head)) done.Add("head " + look.Head);
        var voice = Voice(solver, c, look.Voice);
        if (voice != null) done.Add($"voice {voice} ({look.Voice})");
        if (done.Count == 0) return;
        changed.Add((p, before));
        Plugin.L.LogInfo($"VisitAPI: AI teammate {p.Info?.Nickname ?? "?"} wears {string.Join(", ", done)}.");
    }

    static bool Suite(CustomizationSolver solver, BodyCustomization c, string id)
    {
        if (id == null) return false;
        CustomizationSuite suite = null;
        try { suite = solver.GetSuite(Id(id)); }
        catch (Exception e) { Warn("suite-error", "AI teammate look: looking up a suite failed: " + e.GetBaseException().Message); }
        if (suite == null) { Warn("suite " + id, $"AI teammate look: suite {id} is not in this game's customization list; that part stays as it was."); return false; }
        suite.SetClothingsToProfile(c);
        return true;
    }

    static bool Head(CustomizationSolver solver, BodyCustomization c, string id)
    {
        if (id == null) return false;
        CustomizationHead head = null;
        try { head = solver.GetAnyCustomizationItem(Id(id))?.TryCast<CustomizationHead>(); }
        catch (Exception e) { Warn("head-error", "AI teammate look: looking up a head failed: " + e.GetBaseException().Message); }
        if (head == null) { Warn("head " + id, $"AI teammate look: head {id} is not in this game's customization list; the head stays as it was."); return false; }
        c[EBodyModelPart.Head] = Id(id);
        return true;
    }

    /// 换上语音回它的名字（日志用）；外观表里没有回 null
    static string Voice(CustomizationSolver solver, BodyCustomization c, string id)
    {
        if (id == null) return null;
        CustomizationPlayerVoice voice = null;
        try { voice = solver.GetVoice(Id(id)); }
        catch (Exception e) { Warn("voice-error", "AI teammate look: looking up a voice failed: " + e.GetBaseException().Message); }
        if (voice == null) { Warn("voice " + id, $"AI teammate look: voice {id} is not in this game's customization list; the voice stays as it was."); return null; }
        c[EBodyModelPart.Voice] = Id(id);
        return string.IsNullOrEmpty(voice.Name) ? id : voice.Name;
    }

    /// 字符串隐式转换成 MongoID（new MongoID(string) 要多引一个程序集）。
    static MongoID Id(string s)
    {
        MongoID id = s;
        return id;
    }

    /// 给换过外观的档案补加载「身体 / 腿 / 头 + 装备 + 语音」的包（GetAllPrefabPaths(false)，原生给兵就这么取）。
    static Il2CppSystem.Threading.Tasks.Task Load()
    {
        var keys = new Il2CppSystem.Collections.Generic.List<ResourceKey>();
        foreach (var (p, _) in changed)
            foreach (var k in Paths(p)) keys.Add(k);
        Plugin.L.LogInfo($"VisitAPI: AI teammate looks: loading {keys.Count} model resource(s) for {changed.Count} teammate(s).");
        return Singleton<ObjectsFactory>.Instance.LoadBundlesAndCreatePools(ObjectsFactory.PoolsCategory.Raid, ObjectsFactory.AssemblyType.Local,
            keys.Cast<Il2CppSystem.Collections.Generic.ICollection<ResourceKey>>(), JobYieldPriority.General, null, ObjectsFactory.DefaultCancellationToken);
    }

    static IEnumerable<ResourceKey> Paths(Profile p)
    {
        var src = p.GetAllPrefabPaths(false);
        if (src == null) yield break;
        var en = src.GetEnumerator();
        var it = en.TryCast<Il2CppSystem.Collections.IEnumerator>();
        if (it == null) yield break;
        while (it.MoveNext())
            if (en.Current != null) yield return en.Current;
    }

    // ───────────────────────── 换回原样 ─────────────────────────

    static Dictionary<EBodyModelPart, MongoID> Snapshot(BodyCustomization c)
    {
        var before = new Dictionary<EBodyModelPart, MongoID>();
        foreach (var part in Parts) before[part] = c.ContainsKey(part) ? c[part] : null;
        return before;
    }

    /// 加载不成：改过的格子换回原样，这一局保持默认外观。
    static void Undo(string why)
    {
        foreach (var (p, before) in changed)
        {
            var c = p?.Customization;
            if (c == null) continue;
            foreach (var (part, value) in before)
                if (value != null) c[part] = value;
                else c.Remove(part);
        }
        Plugin.L.LogWarning($"VisitAPI: AI teammate looks not applied ({why}); {changed.Count} teammate(s) keep the default look this raid.");
        changed.Clear();
        load = null;
    }
}
