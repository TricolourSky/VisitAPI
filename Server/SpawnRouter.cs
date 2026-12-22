using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using VisitAPI.Compiler;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 读包里 `spawns\*.json`（作者手写的剧情刷兵点），回给客户端（GET /visitapi/spawns）。
/// 一条 = 地图 + 圆心 / 半径 + 兵种 + 数量 + 任务门（状态）+ 可选时段；判定和落点全在客户端（它才知道任务状态和导航网格）。
/// 服务端只做三种加工：`talk` / `join: { script, node }`（对话走到某节点才刷 / 同伴起身跟随）把节点换成那个节点第一句台词的 id（`line`），
/// 客户端执行到这一句就动手；`lead` / `walk: { route }`（同伴带路 / 一队兵沿路线走）把路线名换成 `routes\路线名.json` 的点（`points`）。
/// 剧本和路线都先在条目自己的包里找，找不到再按名字找别的包。
public class SpawnRouter
{
    static List<JsonElement>? cached;
    static readonly object Gate = new();
    /// 各内容包的路线（按包的先后）：包 → 路线名 → 点（[[x, y, z], …]），routes\*.json 读来的；不同包同名的各归各的包
    static List<(PackInfo Pack, Dictionary<string, JsonArray> Routes)>? routes;
    /// 报过「自己包里没有、好几个别的包都有」的（包 + 路线名），同一个只报一次
    static readonly HashSet<string> sharedRouteWarned = new(StringComparer.OrdinalIgnoreCase);

    /// 读各内容包 `routes\*.json`：路线名 = 文件名（不带 .json），文件里要有 `points: [[x, y, z], …]`，点少于 2 个的不收。
    static List<(PackInfo Pack, Dictionary<string, JsonArray> Routes)> LoadRoutes(ISptLogger<SpawnRouter> log)
    {
        var all = new List<(PackInfo Pack, Dictionary<string, JsonArray> Routes)>();
        foreach (var pack in ContentPacks.All(log))
        {
            var map = new Dictionary<string, JsonArray>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in ContentPacks.DataFiles(pack, "routes"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: ContentPacks.Lenient);
                    if (root?["points"] is not JsonArray pts || pts.Count < 2) { log.Error($"[VisitAPI] 路线 {pack.Name}/routes/{name}.json 没有 points（至少 2 个点），跳过"
                        + $" / Route {pack.Name}/routes/{name}.json has no points (at least 2 needed); skipped"); continue; }
                    map[name] = pts;
                }
                catch (Exception e) { log.Error($"[VisitAPI] 路线 {pack.Name}/routes/{name}.json 读不动，跳过 / Route {pack.Name}/routes/{name}.json can't be read; skipped: {e.Message}"); }
            }
            all.Add((pack, map));
        }
        return all;
    }

    /// 条目用的路线：先找条目自己的包；没有再按名字找别的包（好几个包都有用排在前面的、报一次）；都没有给 null
    static JsonArray? RouteFor(string route, PackInfo pack, ISptLogger<SpawnRouter> log)
    {
        if (routes == null) return null;
        foreach (var (p, map) in routes)
            if (SamePack(p, pack) && map.TryGetValue(route, out var own)) return own;
        var others = routes.Where(r => !SamePack(r.Pack, pack) && r.Routes.ContainsKey(route)).ToList();
        if (others.Count == 0) return null;
        if (others.Count > 1 && sharedRouteWarned.Add($"{pack.Folder}|{route}"))
            log.Warning($"[VisitAPI] 内容包 {pack.Name} 用的路线「{route}」自己包里没有，内容包 {string.Join("、", others.Select(o => o.Pack.Name))} 里都有，"
                + $"用 {others[0].Pack.Name} 的 —— 要用哪个就把它拷进自己包的 routes 文件夹"
                + $" / Content pack {pack.Name} uses the route “{route}”, which its own pack doesn't have but content packs {string.Join(", ", others.Select(o => o.Pack.Name))} all do; using {others[0].Pack.Name}'s — to use another one, copy it into the pack's own routes folder");
        return others[0].Routes[route];
    }

    static bool SamePack(PackInfo a, PackInfo b) => string.Equals(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);

    /// 全部刷兵点（第一次要时读包），路由在 PackDataRouter
    internal static List<JsonElement> Load(ISptLogger<SpawnRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var list = new List<JsonElement>();
            routes = LoadRoutes(log);
            using var scripts = new ParsedScripts();
            var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ContentPacks.EachItem(log, "spawns", FileLabel.Kind, (s, label, pack) =>
            {
                if (Unique(s, label, pack, owner, log)) list.Add(Resolve(s, label, pack, log, scripts));
            });
            return cached = list;
        }
    }

    /// 同一张图、同一个 id 的刷兵条目前面的内容包已经有了：点名两个包、这条不发（先来的赢；客户端按 id + 地图认条目，不分大小写）。
    /// 同一个包里的都发
    static bool Unique(JsonElement s, string label, PackInfo pack, Dictionary<string, string> owner, ISptLogger<SpawnRouter> log)
    {
        var id = Shared.Str(s, "id");
        var map = Shared.Str(s, "map");
        if (id == null || map == null) return true;
        var key = id + "\u0000" + map;
        if (owner.TryAdd(key, pack.Name) || string.Equals(owner[key], pack.Name, StringComparison.OrdinalIgnoreCase)) return true;
        log.Error($"[VisitAPI] 剧情刷兵 {id}（地图 {map}）在内容包 {owner[key]} 和 {pack.Name}（{label}）里都有，用前者"
            + $" / Story spawn {id} (map {map}) is in both content pack {owner[key]} and {pack.Name} ({label}); using the first");
        return false;
    }

    /// 把条目里 talk / join 的节点换成那个节点第一句台词的 id（`line`），lead / walk 的路线名换成 `points`（见 RouteFor）；别的条目原样返回。
    /// 剧本名 = 内容包 `dialogue\` 下的文件名（= `.dlg` 文件名），节点按编译器写的起点表（`StartPoints`）找，
    /// 算法同 NPC 互动的起点（Ids.Make("startpoint", 剧本, 节点)，见 LineOf）。找不到就报错、那一项不带 line / points，客户端跳过这条。
    static JsonElement Resolve(JsonElement s, string label, PackInfo pack, ISptLogger<SpawnRouter> log, ParsedScripts scripts)
    {
        if (s.ValueKind != JsonValueKind.Object) return s.Clone();
        JsonObject? o = null;
        foreach (var key in new[] { "talk", "join" })
        {
            if (!s.TryGetProperty(key, out var at) || at.ValueKind != JsonValueKind.Object) continue;
            var line = LineFor(s, at, key, label, pack, log, scripts);
            if (line == null) continue;
            o ??= JsonNode.Parse(s.GetRawText())!.AsObject();
            o[key]!["line"] = line;
        }
        foreach (var key in new[] { "lead", "walk" })
        {
            if (!s.TryGetProperty(key, out var r) || r.ValueKind != JsonValueKind.Object || Shared.Str(r, "route") is not { } route) continue;
            if (RouteFor(route, pack, log) is not { } points)
            {
                log.Error($"[VisitAPI] spawns {label}：条目 {Shared.Str(s, "id") ?? "?"} 的 {key} 用的路线「{route}」在内容包的 routes 文件夹里找不到（文件名写 <路线名>.json），这条这次不刷"
                    + $" / spawns {label}: the route “{route}” used by {key} of entry {Shared.Str(s, "id") ?? "?"} isn't in the content pack's routes folder (the file name is <route name>.json); this one doesn't spawn this time");
                continue;
            }
            o ??= JsonNode.Parse(s.GetRawText())!.AsObject();
            o[key]!["points"] = points.DeepClone();
        }
        if (o == null) return s.Clone();
        using var fixedDoc = JsonDocument.Parse(o.ToJsonString());
        return fixedDoc.RootElement.Clone();
    }

    /// 条目里 talk / join 那一项指的节点的第一句台词 id；找不到报错、给 null
    static string? LineFor(JsonElement s, JsonElement at, string key, string label, PackInfo pack, ISptLogger<SpawnRouter> log, ParsedScripts scripts)
    {
        var script = Shared.Str(at, "script");
        var node = Shared.Str(at, "node");
        var line = script == null || node == null ? null : LineOf(script, node, pack, log, scripts);
        if (line == null)
            log.Error($"[VisitAPI] spawns {label}：条目 {Shared.Str(s, "id") ?? "?"} 的 {key} 找不到剧本 {script ?? "（没写 script）"} 的节点 <{node ?? "没写 node"}> —— "
                + "剧本名写 dialogue 文件夹里的文件名（= .dlg 文件名），节点名照剧本里 <> 里的写；"
                + (key == "talk" ? "这条这次不会刷" : "这次对话叫不动同伴跟着走")
                + $" / spawns {label}: {key} of entry {Shared.Str(s, "id") ?? "?"} can't find node <{node ?? "no node given"}> of script {script ?? "(no script given)"} — the script name is the file name in the dialogue folder (= the .dlg file name), and the node name is what's inside <> in the script; "
                + (key == "talk" ? "this one doesn't spawn this time" : "this time the dialogue can't get the companion to follow"));
        return line;
    }

    /// 剧本 script 里节点 node 的第一句台词 id：先找 own（条目所在的包）、再按先后找别的包的 dialogue\剧本名.json；找不到给 null，EffectRouter 也用。
    /// 每份剧本先按原名算起点，找不到再按「包文件夹名/剧本名」算（加话剧本的 id 这么算，同编译器 DlgDocument.IdName）。
    /// 一份剧本文件读坏了只报这一份、当作这里没有，接着找下一个包；剧本文件经 scripts 读，这一轮里同一份只解析一次。
    internal static string? LineOf<T>(string script, string node, PackInfo own, ISptLogger<T> log, ParsedScripts scripts)
    {
        foreach (var pack in ContentPacks.All(log).OrderBy(p => SamePack(p, own) ? 0 : 1))
        {
            var file = Path.Combine(pack.Folder, "dialogue", script + ".json");
            if (!File.Exists(file)) continue;
            try
            {
                var root = scripts.Root(file);
                var id = LineIn(root, Ids.Make("startpoint", script, node))
                    ?? LineIn(root, Ids.Make("startpoint", Path.GetFileName(pack.Folder) + "/" + script, node));
                if (id != null) return id;
            }
            catch (Exception e) { log.Error($"[VisitAPI] 剧本 {pack.Name}/dialogue/{script}.json 读不动，当作找不到节点 <{node}>"
                + $" / Script {pack.Name}/dialogue/{script}.json can't be read, so node <{node}> counts as not found: {e.Message}"); }
        }
        return null;
    }

    /// 一份剧本（解析后的根）里起点 point 那个节点的第一句台词 id；没有给 null（文件坏了会抛，由 LineOf 接住）
    static string? LineIn(JsonElement root, string point)
    {
        if (!root.TryGetProperty("elements", out var els) || els.ValueKind != JsonValueKind.Array) return null;
        foreach (var el in els.EnumerateArray())
            if (el.TryGetProperty("StartPoints", out var sp) && sp.ValueKind == JsonValueKind.Object && sp.TryGetProperty(point, out var at)
                && at.TryGetInt32(out var state) && FirstLineOf(el, state) is { } id)
                return id;
        return null;
    }

    /// ⚠️ 起点表里存的是节点第一句的「状态号」（每句台词的触发条件是「主变量 == 号」），不是这句在 Lines 里的下标：
    /// 哪一页有几条选项，两者就从那里错开。所以按号找触发条件是「主变量 == 号」的第一句。
    static string? FirstLineOf(JsonElement el, int state)
    {
        var main = Shared.Str(el, "MainVariable");
        if (!el.TryGetProperty("Lines", out var lines) || lines.ValueKind != JsonValueKind.Array) return null;
        foreach (var l in lines.EnumerateArray())
            if (HasState(l, main, state)) return Shared.Str(l, "Id");
        return null;
    }

    /// 这句台词的触发条件里有「主变量 == state」
    static bool HasState(JsonElement line, string? main, int state)
    {
        if (line.ValueKind != JsonValueKind.Object || !line.TryGetProperty("Trigger", out var t) || t.ValueKind != JsonValueKind.Object
            || !t.TryGetProperty("Conditions", out var groups) || groups.ValueKind != JsonValueKind.Array) return false;
        foreach (var g in groups.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("Conditions", out var cs) || cs.ValueKind != JsonValueKind.Array) continue;
            foreach (var c in cs.EnumerateArray())
                if (Shared.Str(c, "type") == "VariableValue" && Shared.Str(c, "operator") == "==" && (main == null || Shared.Str(c, "variableId") == main)
                    && c.TryGetProperty("value", out var v) && v.TryGetInt32(out var n) && n == state) return true;
        }
        return false;
    }
}

/// 一轮读包（SpawnRouter / EffectRouter 的 Load）里解析过的剧本文件：好几条刷兵 / 效果指同一份剧本时只解析一次，读完就释放。
sealed class ParsedScripts : IDisposable
{
    readonly Dictionary<string, JsonDocument> docs = new(StringComparer.Ordinal);

    /// 这个剧本文件解析后的根：第一次要时读盘解析；坏文件解析失败照样抛、不记下（下次再要再试一次、再报一次）
    public JsonElement Root(string file)
    {
        if (!docs.TryGetValue(file, out var doc))
        {
            doc = ContentPacks.ParseFile(file);
            docs[file] = doc;
        }
        return doc.RootElement;
    }

    /// 这一轮读完：放掉解析出来的文档
    public void Dispose()
    {
        foreach (var doc in docs.Values) doc.Dispose();
        docs.Clear();
    }
}
