using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using EFT;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Common.Http;
using UnityEngine;

namespace VisitAPI.Client;

/// 共用的小工具：好几个文件里一模一样的那几份，只留这一份（用的文件顶上 `using static VisitAPI.Client.Shared;`）
static class Shared
{
    // ───────────────────────── 读包 JSON ─────────────────────────

    /// 有这个键、是字符串就回它，否则 null
    internal static string Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// 有这个键、是数字就回它（按 double 读再转 float），否则 null
    internal static float? Num(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : null;

    /// 字符串数组里非空白的几项（去掉首尾空白）加进 into；没有这个键 / 不是数组就什么都不加
    internal static void Strings(JsonElement o, string key, List<string> into)
    {
        if (!o.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array) return;
        foreach (var s in v.EnumerateArray())
            if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString())) into.Add(s.GetString().Trim());
    }

    // ───────────────────────── 包里的文件 ─────────────────────────

    /// 服务端说的内容包里那份文件（相对 SPT_Runtime、正斜杠）在这台机器上的路径；服务端不在本机 / 没有这个文件回 null
    internal static string ServerFile(string file)
    {
        if (string.IsNullOrEmpty(file)) return null;
        try
        {
            var p = Path.GetFullPath(Path.Combine(BepInEx.Paths.GameRootPath, "SPT_Runtime", file));
            return File.Exists(p) ? p : null;
        }
        catch { return null; }
    }

    /// 按网址下载的文件存哪：BepInEx\cache\VisitAPI\kind\网址最后两段（= 包\文件名，两个包同名不撞）+ suffix
    internal static string CacheFile(string kind, string url, string suffix = "")
    {
        var parts = url.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = parts.Length > 0 ? FileSafe(parts[^1]) : "_";
        var pack = parts.Length > 1 ? FileSafe(parts[^2]) : "_";
        return Path.Combine(BepInEx.Paths.CachePath, "VisitAPI", kind, pack, name + suffix);
    }

    /// 网址里的一段当文件名用：去掉文件名里不许有的字符，空的 / . / .. 换成 _
    static string FileSafe(string segment)
    {
        var s = string.Concat(segment.Split(Path.GetInvalidFileNameChars()));
        return s is "" or "." or ".." ? "_" : s;
    }

    // ───────────────────────── 只报一次的警告 ─────────────────────────

    /// 各模块共用的去重表（key 由调用方带上自己的类名）；进图 / 进藏身处时清（RaidWatcher）
    static readonly HashSet<string> warned = new();

    /// 同一个 key 这一局只警告一次
    /// ⚠️ 有的调用在后台线程（开游戏预取时读包，如 StorySpawns 读 lead），所以表要上锁
    internal static void WarnOnce(string key, string message)
    {
        bool first;
        lock (warned) first = warned.Add(key);
        if (first) Plugin.L.LogWarning("VisitAPI: " + message);
    }

    /// 清掉一次性警告的记录：每一局各报一次
    internal static void ResetWarnings()
    {
        lock (warned) warned.Clear();
    }

    // ───────────────────────── 其他 ─────────────────────────

    /// 挂一组 Harmony 补丁；挂不上记一条错误、写明后果（consequence），不连累别的补丁
    internal static void Patch(Harmony harmony, Type patch, string consequence)
    {
        try { harmony.PatchAll(patch); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch {patch.Name} failed, {consequence}: {e.GetBaseException().Message}"); }
    }

    /// 时段门 `hours: { from, to }`：跨午夜（from > to）分两段判；没写 / 两头一样 / 取不到游戏时间都放行（宁可多在一会儿，别让剧情卡死）
    internal static bool InHours(float? hourFrom, float? hourTo, GameWorld world)
    {
        if (!hourFrom.HasValue || !hourTo.HasValue) return true;
        float from = hourFrom.Value, to = hourTo.Value;
        if (Mathf.Approximately(from, to)) return true;
        try
        {
            var dt = world?.GameDateTime?.Calculate();
            if (dt == null) return true;
            float now = dt.Value.Hour + dt.Value.Minute / 60f;
            return from < to ? now >= from && now <= to : now >= from || now <= to;
        }
        catch { return true; }
    }

    /// 新手教程图（Sandbox_start，开局有起身动画）
    internal static bool IsTutorialMap(string location) =>
        string.Equals(location, "Sandbox_start", StringComparison.OrdinalIgnoreCase);

    /// 菜单里那份档案的变量（拿不到回 null）
    internal static ProfileVariablesStorage MenuVariables() =>
        TarkovApplication.Exist(out var app) ? app?.Session?.Profile?.ProfileVariables : null;

    /// 兵活着、没被原生拆掉
    /// ⚠️ 停局 / 离开地图时原生 Dispose（BotState 先变 Disposed）而 IsDead 不变，只看 IsDead 会对拆掉的兵下指令、连着抛异常
    internal static bool Alive(BotOwner bot)
    {
        try { return bot != null && !bot.IsDead && bot.BotState != EBotState.Disposed; }
        catch { return false; }
    }

    /// 这个人活着；读不到当死了
    internal static bool Alive(Player p)
    {
        try { return p != null && p.HealthController?.IsAlive == true; }
        catch { return false; }
    }

    static Il2CppReferenceArray<Collider> overlap;

    /// 胶囊 a～b（半径 r）里碰得到 mask 层上的东西（触发体不算）
    /// ⚠️ Physics.CheckCapsule 是 interop 补出来的、一调就抛：用游戏本体有的 OverlapCapsuleNonAlloc
    internal static bool CapsuleBlocked(Vector3 a, Vector3 b, float r, int mask)
    {
        overlap ??= new Il2CppReferenceArray<Collider>(1);
        return Physics.OverlapCapsuleNonAlloc(a, b, r, overlap, mask, QueryTriggerInteraction.Ignore) > 0;
    }
}

/// 服务端的一张表（GET /visitapi/…）：取到了（哪怕是空表）记下、这次开游戏不再取；请求出错 / 回包为空这次当空表、不记，
/// 隔 60 秒有人再要时再取，最多 3 次，还不行这次开游戏不再取。回包怎么读（parse，读坏了自己兜着、读到多少算多少）由各表自己给。
/// ⚠️ 开游戏时的预取在后台线程：计时用 DateTime，不碰 Unity 的 Time；主线程和后台共用一把锁，一边在取另一边等着
sealed class ServerTable<T> where T : class
{
    const int Tries = 3;
    static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);

    readonly string route, consequence;
    readonly Func<string, T> parse;
    readonly Func<T> empty;
    readonly object gate = new();
    T table;
    int failed;
    DateTime nextTry;

    /// route 路由；consequence 取不到时少了什么（写进警告，如 "no story spawns"）；parse 读回包；empty 造一张空表
    internal ServerTable(string route, string consequence, Func<string, T> parse, Func<T> empty)
    {
        this.route = route;
        this.consequence = consequence;
        this.parse = parse;
        this.empty = empty;
    }

    /// 这张表：取到过给它；没取到、到了该再取的时候当场取一次（⚠️ 会卡住调用的线程）；取不到这次给空表
    internal T Get()
    {
        lock (gate)
        {
            if (table != null) return table;
            if (failed >= Tries || DateTime.UtcNow < nextTry) return empty();
            var json = Request(out var why);
            if (json != null) return table = parse(json) ?? empty();
            Failed(why);
            return empty();
        }
    }

    /// 问服务端；请求出错 / 回包为空回 null，why = 为什么
    string Request(out string why)
    {
        why = "empty response";
        try
        {
            var json = RequestHandler.GetJson(route);
            if (!string.IsNullOrWhiteSpace(json)) return json;
        }
        catch (Exception e) { why = e.GetBaseException().Message; }
        return null;
    }

    /// 记一次失败：没到次数 60 秒后再取，到了这次开游戏不再取；各报一句
    void Failed(string why)
    {
        failed++;
        nextTry = DateTime.UtcNow + RetryAfter;
        Plugin.L.LogWarning(failed < Tries
            ? $"VisitAPI: could not get {route} ({why}); {consequence} for now, will ask again in {RetryAfter.TotalSeconds:0} s."
            : $"VisitAPI: could not get {route} after {Tries} tries ({why}); {consequence} until the game is restarted.");
    }
}
