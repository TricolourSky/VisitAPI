using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.InRaid;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.InRaid;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 剧情固定出生点：读包里 `playerspawn\*.json`（作者手写），一条 = 地图 + 任务门（quest / statuses / done / undone，同刷兵条目）
/// + 可选时段 hours + 坐标 at + 半径 radius（默认 12 米）。
/// 做法：开局时服务端把这一局的地图数据（含出生点表 SpawnPointParams）发给客户端，只管这一局，客户端自己从表里挑出生点（FIKA 联机是主机挑）；
/// 门开着时，这里把表里「PMC 玩家出生点」（类别含 Player、阵营含 Pmc / All）中离 at 超过 radius 的去掉，剩下的照原生挑。
/// ⚠️ 只动 PMC 玩家点：AI 和 Scav 的点不动、Scav 局不管；一个都不剩就不动（记警告）；不传送、不改客户端。
/// 挂法：StartLocalRaidAsync（开局请求）的后缀，改回给客户端的那一份；地图、阵营、时间（CURR / PAST）都在同一个请求里。
/// ⚠️ 别挂 GenerateLocationAndLoot：装了 FIKA，主机的地图在建房间（/fika/raid/create）那一步就生成好了，开局时不再生成，对不上（12-22）。
/// ⚠️ 时段照 SPT 自己算局内时间的办法（WeatherHelper.GetInRaidTime，PAST 加 12 小时），和进图后客户端的时钟差几分钟，卡在时段边上的局两边可能不一致。
[Injectable(typePriority: OnLoadOrder.PostLoad)]
public class PlayerSpawn(SaveServer saves, WeatherHelper weather, ISptLogger<PlayerSpawn> log) : IOnLoad
{
    sealed class Rule
    {
        public string Id = "", Map = "", Source = "";
        public string? Quest;
        public readonly List<int> Statuses = new();
        public readonly List<string> Done = new(), Undone = new();
        public double? From, To;
        public double X, Z, Radius = 12;
    }

    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取
    static PlayerSpawn? current;
    readonly List<Rule> rules = new();

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            Load();
            current = this;
            if (rules.Count > 0) Hook();
        }
        catch (Exception e) { log.Error($"[VisitAPI] 剧情固定出生点没装上 / Fixed story spawns not loaded: {e.Message}"); }
        return Task.CompletedTask;
    }

    // ───────────────────────── 读 playerspawn\*.json ─────────────────────────

    void Load()
    {
        foreach (var pack in ContentPacks.All(log))
            foreach (var file in ContentPacks.DataFiles(pack, "playerspawn"))
            {
                var label = $"{pack.Name}/playerspawn/{Path.GetFileName(file)}";
                try
                {
                    using var doc = ContentPacks.ParseFile(file);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) { log.Error($"[VisitAPI] {label} 最外层不是数组，跳过 / {label}: the top level isn't an array; skipped"); continue; }
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        var r = Read(e, label, out var why);
                        if (r == null) log.Error($"[VisitAPI] 剧情固定出生点 {label} 有一条没装上 / Fixed story spawns {label}: one entry wasn't loaded: {why}");
                        else rules.Add(r);
                    }
                }
                catch (Exception e) { log.Error($"[VisitAPI] {label} 读不动，跳过 / {label} can't be read; skipped: {e.Message}"); }
            }
    }

    static Rule? Read(JsonElement e, string label, out string why)
    {
        why = "";
        if (e.ValueKind != JsonValueKind.Object) { why = "不是对象 / not an object"; return null; }
        var r = new Rule { Id = Shared.Str(e, "id") ?? "?", Map = Shared.Str(e, "map") ?? "", Quest = Shared.Str(e, "quest"), Source = label };
        if (r.Map.Length == 0) { why = $"{r.Id} 没写 map / {r.Id} has no map"; return null; }
        if (!e.TryGetProperty("at", out var at) || at.ValueKind != JsonValueKind.Object) { why = $"{r.Id} 没写 at（出生在哪） / {r.Id} has no at (where to spawn)"; return null; }
        if (Num(at, "x") is not { } x || Num(at, "z") is not { } z) { why = $"{r.Id} 的 at 缺 x 或 z（要写成数字） / the at of {r.Id} lacks x or z (they must be numbers)"; return null; }
        r.X = x;
        r.Z = z;
        r.Radius = Num(e, "radius") ?? r.Radius;
        if (e.TryGetProperty("statuses", out var st) && st.ValueKind == JsonValueKind.Array)
            foreach (var s in st.EnumerateArray())
                if (s.ValueKind == JsonValueKind.Number) r.Statuses.Add((int)Math.Round(s.GetDouble()));
        Strings(e, "done", r.Done);
        Strings(e, "undone", r.Undone);
        if (e.TryGetProperty("hours", out var h) && h.ValueKind == JsonValueKind.Object) { r.From = Num(h, "from"); r.To = Num(h, "to"); }
        return r;
    }

    // ───────────────────────── 挂补丁 ─────────────────────────

    void Hook()
    {
        var harmony = new Harmony("com.sora.visitapi.server.playerspawn");
        var start = AccessTools.Method(typeof(LocationLifecycleService), nameof(LocationLifecycleService.StartLocalRaidAsync));
        if (start == null) { log.Error("[VisitAPI] 剧情固定出生点：SPT 里找不到开局的方法，这次不固定出生点"
            + " / Fixed story spawns: the raid-start method isn't in SPT, so spawns aren't fixed this time"); return; }
        harmony.Patch(start, postfix: new HarmonyMethod(typeof(PlayerSpawn), nameof(StartPostfix)));
        if (Harmony.GetPatchInfo(start)?.Postfixes.Any(p => p.owner == harmony.Id) != true)
            log.Error("[VisitAPI] 剧情固定出生点：开局补丁挂完一查没挂上，这次不固定出生点 / Fixed story spawns: the raid-start hook didn't stick, so spawns aren't fixed this time");
    }

    /// 开局请求的后缀：把回包换成「先等原来那份做完、再缩小出生点」（⚠️ 参数名要和原方法一致，Harmony 按名字对；FIKA 用前缀整个换掉原方法，后缀照样会跑）
    static void StartPostfix(MongoId sessionId, StartLocalRaidRequestData request, ref Task<StartLocalRaidResponseData> __result)
    {
        if (__result != null && current is { } spawn) __result = spawn.Narrowed(__result, sessionId, request);
    }

    /// 等开局回包做完，按剧情包缩小里面的 PMC 出生点；这里出错就照原样出生，回包照给
    async Task<StartLocalRaidResponseData> Narrowed(Task<StartLocalRaidResponseData> raid, MongoId sessionId, StartLocalRaidRequestData request)
    {
        var response = await raid;
        try { if (response?.LocationLoot != null && request?.Location != null) Apply(sessionId, request, response.LocationLoot); }
        catch (Exception e) { log.Error($"[VisitAPI] 剧情固定出生点出错，这一局照原样出生 / Fixed story spawns failed; this raid spawns as usual: {e.Message}"); }
        return response!;
    }

    // ───────────────────────── 判门、缩小 ─────────────────────────

    void Apply(MongoId sessionId, StartLocalRaidRequestData request, LocationBase location)
    {
        if (string.Equals(request.PlayerSide, "savage", StringComparison.OrdinalIgnoreCase)) return;
        var pmc = saves.GetProfile(sessionId)?.CharacterData?.PmcData;
        foreach (var r in rules)
        {
            if (!string.Equals(r.Map, request.Location, StringComparison.OrdinalIgnoreCase)) continue;
            if (!GateOpen(r, pmc) || !HoursOk(r, request.TimeVariant)) continue;   // 门没开 / 不在时段里：这一局不用
            if (Narrow(r, location)) return;
        }
    }

    /// 任务门：任务在档案里、状态对（statuses 没写不看）、done 里的目标都打勾了、undone 里的都没打勾。没写 quest = 不看任务
    static bool GateOpen(Rule r, PmcData? pmc)
    {
        if (string.IsNullOrEmpty(r.Quest)) return true;
        var qs = pmc?.Quests?.FirstOrDefault(q => q != null && q.QId.ToString() == r.Quest);
        if (qs == null) return false;
        if (r.Statuses.Count > 0 && !r.Statuses.Contains((int)qs.Status)) return false;
        var done = qs.CompletedConditions ?? new List<string>();
        return r.Done.All(id => done.Contains(id)) && !r.Undone.Any(id => done.Contains(id));
    }

    /// 时段：这一局开局时的局内时间（SPT 的算法，PAST 加 12 小时）在不在 from～to（跨零点照写，如 21 → 6）
    bool HoursOk(Rule r, string? timeVariant)
    {
        var t = weather.GetInRaidTime();
        if (string.Equals(timeVariant, "PAST", StringComparison.OrdinalIgnoreCase)) t = t.AddHours(12);
        var hour = t.Hour + t.Minute / 60.0;
        if (r.From == null || r.To == null || Math.Abs(r.From.Value - r.To.Value) < 1e-6) return true;
        return r.From < r.To ? hour >= r.From && hour <= r.To : hour >= r.From || hour <= r.To;
    }

    /// 把 PMC 玩家出生点里离 at 超过 radius 的拿掉（平面距离）；一个都不剩就不动、回 false（让下一条规则试）
    bool Narrow(Rule r, LocationBase location)
    {
        var all = location.SpawnPointParams?.ToList() ?? new List<SpawnPointParam>();
        var pmcPoints = all.Where(IsPmcPlayerPoint).ToList();
        var keep = pmcPoints.Where(s => Flat(s.Position, r) <= r.Radius).ToList();
        if (keep.Count == 0)
        {
            log.Warning($"[VisitAPI] 剧情固定出生点 {r.Id}：{location.Id} 离 ({r.X:0.#}, {r.Z:0.#}) {r.Radius:0.#} 米内一个 PMC 出生点都没有（共 {pmcPoints.Count} 个），这条不用（后面没有能用的就照原样出生）"
                + $" / Fixed story spawn {r.Id}: {location.Id} has no PMC spawn point within {r.Radius:0.#} m of ({r.X:0.#}, {r.Z:0.#}) (out of {pmcPoints.Count}), so this one isn't used (if none after it works, the raid spawns as usual)");
            return false;
        }
        var drop = pmcPoints.Except(keep).ToHashSet();
        location.SpawnPointParams = all.Where(s => !drop.Contains(s)).ToList();
        return true;
    }

    /// PMC 玩家出生点：类别里有 Player、阵营里有 Pmc 或 All（换图前查一下：类别同时含 Player / Bot 且阵营 All 的点也会被当成玩家点）
    static bool IsPmcPlayerPoint(SpawnPointParam s) =>
        s.Categories != null && s.Categories.Any(c => string.Equals(c, "Player", StringComparison.OrdinalIgnoreCase))
        && s.Sides != null && s.Sides.Any(x => string.Equals(x, "Pmc", StringComparison.OrdinalIgnoreCase) || string.Equals(x, "All", StringComparison.OrdinalIgnoreCase));

    static double Flat(SPTarkov.Server.Core.Models.Eft.Common.Vector3 p, Rule r)
    {
        double dx = p.X - r.X, dz = p.Z - r.Z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    static void Strings(JsonElement o, string key, List<string> into)
    {
        if (!o.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array) return;
        foreach (var s in v.EnumerateArray())
            if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString())) into.Add(s.GetString()!.Trim());
    }

    static double? Num(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
