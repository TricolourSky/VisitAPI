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

/// 读包里 `hideout\*.json`（作者手写：藏身处里的角色，一条一个）、`poses\*.json`（起了名字的姿势）和 `motions\*.json`（动作，一个文件一段），一起回给客户端（GET /visitapi/hideout）：
/// `{ cast: [角色…], poses: { 姿势名: 姿势 }, motions: { 动作名: 动作 } }`（动作只发用到的）。角色 = { id, trader, node?, script?, look: { head, body, feet, hands }, at: { x, y, z, facing }, requiresQuest?, pose?, talkPose?, label?, reach? }；
/// 会走动的另有 motion: { idle, walk, turns }、spots: [ { id, at, pose?, acts?: [ { in, loop, out } ], via?: [x, z], on?: 路线上的点, stay? } ]、paths?: { points: { 名字: [x, z] }, lines: [ [名字, 名字] ] }、stay?: [秒, 秒]、lookAt?: 米。
/// 唯一的加工：`node` 换成那个节点的起点 id `point`（编译器登记在 StartPoints 里的；剧本不写 = 商人 id 那份，先找这一条自己的包），客户端按 F 时从它开对话。
/// 缺 id / 商人 / 外观 / 位置、id 重复、节点找不到的报错、这一条不发；姿势名找不到、姿势的手臂只写了一半的报错、照发（那一部分照底姿势）；
/// 走动那几样指着的东西不在的报错、去掉那一样，待机 / 走路的动作缺了或一个站点都不剩就去掉 motion（她一直站在 at）。
public class HideoutRouter
{
    static JsonElement? cached;
    static readonly object Gate = new();

    /// 全部藏身处角色和姿势（第一次要时读包），路由在 PackDataRouter
    internal static JsonElement Load(ISptLogger<HideoutRouter> log)
    {
        lock (Gate)
        {
            if (cached is { } ready) return ready;
            var poses = Poses(log);
            var motions = Motions(log);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cast = new JsonArray();
            var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var scripts = new ParsedScripts();
            ContentPacks.EachItem(log, "hideout", FileLabel.Folder, (e, label, pack) =>
            {
                if (Resolve(e, label, pack, poses, owner, log, scripts) is not { } one) return;
                Walks(one, label, poses, motions, used, log);
                cast.Add(one);
            });
            var moves = new JsonObject();
            foreach (var name in used) moves[name] = motions[name];
            var all = PackAssets.ToElement(new JsonObject { ["cast"] = cast, ["poses"] = poses, ["motions"] = moves });
            cached = all;
            return all;
        }
    }

    /// 各包 `poses\*.json`（每个文件一个数组）按 id 收成一张表：没写 id、id 和前面的重复（不分大小写）的报错、不收
    static JsonObject Poses(ISptLogger<HideoutRouter> log)
    {
        var poses = new JsonObject();
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ContentPacks.EachItem(log, "poses", FileLabel.Folder, (p, label) =>
        {
            var id = Shared.Str(p, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                log.Error($"[VisitAPI] {label}：有一条姿势没写 id，跳过 / {label}: a pose has no id; skipped");
                return;
            }
            if (!owner.TryAdd(id, label))
            {
                log.Error($"[VisitAPI] 姿势 {id} 在 {owner[id]} 和 {label} 里都有，用前者 / Pose {id} is in both {owner[id]} and {label}; using the first");
                return;
            }
            foreach (var arm in HalfArms(p))
                log.Error($"[VisitAPI] {label}：姿势 {id} 的{arm.Zh}只写了一半（手腕、手肘往哪弯、手指指哪、掌心朝哪四样都要，各是三个数），这条手臂照底姿势垂着"
                    + $" / {label}: the {arm.En} of pose {id} is only half written (it needs all four — wrist, elbow direction, finger direction, palm direction — three numbers each); that arm hangs as in the base pose");
            poses[id] = JsonNode.Parse(p.GetRawText(), null, ContentPacks.Lenient);
        });
        return poses;
    }

    /// 各包 `motions\*.json`（每个文件一段动作）按 id 收成一张表：没写 id、数据不齐、id 重复的报错、不收
    static Dictionary<string, JsonNode> Motions(ISptLogger<HideoutRouter> log)
    {
        var motions = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        ContentPacks.EachFile(log, "motions", FileLabel.Folder, (m, label) =>
        {
            var id = m.ValueKind == JsonValueKind.Object ? Shared.Str(m, "id") : null;
            var lost = id == null ? "id" : Lost(m);
            if (lost != null)
                log.Error($"[VisitAPI] {label}：这段动作缺 {lost}（或长度和帧数对不上），跳过 / {label}: this motion is missing {lost} (or its length doesn't match the frame count); skipped");
            else if (!motions.TryAdd(id!, JsonNode.Parse(m.GetRawText(), null, ContentPacks.Lenient)!))
                log.Error($"[VisitAPI] {label}：动作 {id} 前面已经有了，用前者 / {label}: motion {id} already exists; using the first");
        });
        return motions;
    }

    /// 这段动作里第一个缺的 / 长度对不上的轨迹；都齐回 null
    static string? Lost(JsonElement m)
    {
        var frames = m.TryGetProperty("frames", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : 0;
        if (frames < 2) return "frames";
        if (!m.TryGetProperty("seconds", out var sec) || sec.ValueKind != JsonValueKind.Number || sec.GetDouble() <= 0) return "seconds";
        bool Fits(JsonElement o, string key, int size) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() == size;
        foreach (var key in new[] { "hip", "ankleL", "ankleR", "kneeL", "kneeR", "armL", "armR", "elbowL", "elbowR" })
            if (!Fits(m, key, frames * 3)) return key;
        var bones = m.TryGetProperty("bones", out var b) ? b : default;
        foreach (var key in new[] { "Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head", "LCollarbone", "RCollarbone", "LPalm", "RPalm", "LFoot", "RFoot", "LToe", "RToe" })
            if (!Fits(bones, key, frames * 4)) return "bones." + key;
        if (m.TryGetProperty("angle", out var angle) && angle.ValueKind == JsonValueKind.Number && angle.GetDouble() != 0 && !Fits(m, "turn", frames)) return "turn";
        var body = m.TryGetProperty("body", out var d) ? d : default;
        foreach (var side in new[] { "L", "R" })
            if (!Fits(body, "toe" + side, 3) || !Fits(body, "collar" + side, 3) || !Fits(body, "palm" + side, 4)) return "body";
        return null;
    }

    // ───────────────────────── 会走动的 ─────────────────────────

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    static bool IsNumber(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out _);

    /// 正好两个数字（`[x, z]`、`[最少, 最多]`）
    static bool IsPair(JsonNode? n) => n is JsonArray { Count: 2 } a && IsNumber(a[0]) && IsNumber(a[1]);

    /// 报一条走动那几样里写错的
    static void Wrong(ISptLogger<HideoutRouter> log, string label, string id, string zh, string en) =>
        log.Error($"[VisitAPI] {label}：藏身处角色 {id} {zh} / {label}: hideout character {id}: {en}");

    /// 会走动的角色（写了 motion）对一遍：动作、路线、站点。用到的动作名记进 used
    static void Walks(JsonNode one, string label, JsonObject poses, Dictionary<string, JsonNode> motions, HashSet<string> used, ISptLogger<HideoutRouter> log)
    {
        var o = one.AsObject();
        if (o["motion"] is not JsonObject m) return;
        var id = Text(o["id"])!;
        var need = new List<string>();
        foreach (var key in new[] { "idle", "walk" })
        {
            var name = Text(m[key]);
            if (name != null && motions.ContainsKey(name)) { need.Add(name); continue; }
            Wrong(log, label, id, $"的 motion.{key}「{name}」在 motions 文件夹里找不到，她不会走动、一直站在 at", $"motion.{key} “{name}” isn't in the motions folder; she doesn't walk around and stays at 'at'");
            o.Remove("motion");
            return;
        }
        if (m["turns"] is JsonArray turns)
            foreach (var t in turns)
            {
                if (Text(t) is { } name && motions.ContainsKey(name)) need.Add(name);
                else Wrong(log, label, id, $"的 motion.turns 里「{Text(t)}」在 motions 文件夹里找不到，少这一段转身", $"“{Text(t)}” in motion.turns isn't in the motions folder; that turn is left out");
            }
        var points = PathPoints(o, id, label, log);
        if (!Spots(o, id, label, poses, motions, points, need, log))
        {
            Wrong(log, label, id, "一个能用的站点（spots）都没有，她不会走动、一直站在 at", "there are no usable spots; she doesn't walk around and stays at 'at'");
            o.Remove("motion");
            return;
        }
        used.UnionWith(need);
    }

    /// 路线（paths）对一遍：点要是 [x, z]，线的两头要是写过的点；写坏的去掉。回点的名字
    static HashSet<string> PathPoints(JsonObject o, string id, string label, ISptLogger<HideoutRouter> log)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (o["paths"] is not JsonObject paths) return names;
        if (paths["points"] is JsonObject points)
            foreach (var (name, at) in points.ToList())
            {
                if (IsPair(at) && names.Add(name)) continue;
                points.Remove(name);
                Wrong(log, label, id, $"的路线点「{name}」不是 [x, z]（或重名），去掉", $"path point “{name}” isn't [x, z] (or is a duplicate); left out");
            }
        if (paths["lines"] is JsonArray lines)
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                if (lines[i] is JsonArray { Count: 2 } l && Text(l[0]) is { } a && Text(l[1]) is { } b && names.Contains(a) && names.Contains(b)) continue;
                Wrong(log, label, id, $"的路线第 {i + 1} 条线两头不是写过的点，去掉", $"the ends of path line {i + 1} aren't points written above; left out");
                lines.RemoveAt(i);
            }
        return names;
    }

    /// 站点（spots）对一遍：没有位置的去掉；姿势 / 动作 / 路线上的点找不到的只去掉那一样。还剩站点回 true
    static bool Spots(JsonObject o, string id, string label, JsonObject poses, Dictionary<string, JsonNode> motions, HashSet<string> points, List<string> need, ISptLogger<HideoutRouter> log)
    {
        if (o["spots"] is not JsonArray spots) return false;
        for (var i = spots.Count - 1; i >= 0; i--)
        {
            var name = Text((spots[i] as JsonObject)?["id"]) ?? $"#{i + 1}";
            if (spots[i] is not JsonObject s || s["at"] is not JsonObject at || !new[] { "x", "y", "z", "facing" }.All(k => IsNumber(at[k])))
            {
                Wrong(log, label, id, $"的站点 {name} 没写全位置（at 的 x / y / z / facing），去掉", $"spot {name} has no full position (x / y / z / facing in 'at'); left out");
                spots.RemoveAt(i);
                continue;
            }
            if (Text(s["pose"]) is { } pose && !poses.Any(p => string.Equals(p.Key, pose, StringComparison.OrdinalIgnoreCase)))
                Wrong(log, label, id, $"的站点 {name} 要的姿势「{pose}」在 poses 文件夹里找不到，她在那儿就站着", $"pose “{pose}” of spot {name} isn't in the poses folder; she just stands there");
            if (s["on"] != null && (Text(s["on"]) is not { } on || !points.Contains(on)))
            {
                Wrong(log, label, id, $"的站点 {name} 的 on「{Text(s["on"])}」不是路线上的点，当没写", $"“{Text(s["on"])}” in 'on' of spot {name} isn't a path point; ignored");
                s.Remove("on");
            }
            Acts(s, name, id, label, motions, need, log);
        }
        return spots.Count > 0;
    }

    /// 一个站点能做的事（acts）：三段动作都在才留
    static void Acts(JsonObject s, string spot, string id, string label, Dictionary<string, JsonNode> motions, List<string> need, ISptLogger<HideoutRouter> log)
    {
        if (s["acts"] is not JsonArray acts) return;
        for (var i = acts.Count - 1; i >= 0; i--)
        {
            var names = new[] { "in", "loop", "out" }.Select(k => (acts[i] as JsonObject)?[k] is { } n ? Text(n) : null).ToList();
            if (names.All(n => n != null && motions.ContainsKey(n))) { need.AddRange(names!); continue; }
            Wrong(log, label, id, $"的站点 {spot} 第 {i + 1} 样动作（in / loop / out = {string.Join(" / ", names.Select(n => n ?? "没写"))}）在 motions 文件夹里不齐，去掉",
                $"act {i + 1} of spot {spot} (in / loop / out = {string.Join(" / ", names.Select(n => n ?? "missing"))}) isn't complete in the motions folder; left out");
            acts.RemoveAt(i);
        }
    }

    /// 这条姿势里只写了一半的手臂（写了手腕，另外三样缺了哪样 / 不是三个数）
    static IEnumerable<(string Zh, string En)> HalfArms(JsonElement p)
    {
        if ((Triple(p, "wh") || Triple(p, "wr")) && !(Triple(p, "hr") && Triple(p, "fr") && Triple(p, "nr"))) yield return ("右臂", "right arm");
        if (Triple(p, "wl") && !(Triple(p, "hl") && Triple(p, "fl") && Triple(p, "nl"))) yield return ("左臂", "left arm");
    }

    /// 这一项是三个数字的数组
    static bool Triple(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 3
        && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number);

    /// 一条角色：查齐不齐、id 重没重，`node` 换成 `point`，姿势名对一遍。不发的回 null
    static JsonNode? Resolve(JsonElement e, string label, PackInfo pack, JsonObject poses, Dictionary<string, string> owner,
        ISptLogger<HideoutRouter> log, ParsedScripts scripts)
    {
        var id = Shared.Str(e, "id");
        var missing = Missing(e);
        if (missing.Count > 0)
        {
            log.Error($"[VisitAPI] {label}：藏身处角色 {id ?? "（没写 id）"} 缺 {string.Join("、", missing)}，这一条不生效"
                + $" / {label}: hideout character {id ?? "(no id)"} is missing {string.Join(", ", missing)}; this one does nothing");
            return null;
        }
        if (!owner.TryAdd(id!, label))
        {
            log.Error($"[VisitAPI] 藏身处角色 {id} 在 {owner[id!]} 和 {label} 里都有，用前者 / Hideout character {id} is in both {owner[id!]} and {label}; using the first");
            return null;
        }
        var o = JsonNode.Parse(e.GetRawText(), null, ContentPacks.Lenient)!.AsObject();
        if (Shared.Str(e, "node") is { } node)
        {
            var script = Shared.Str(e, "script") ?? Shared.Str(e, "trader")!;
            if (PointOf(script, node, pack, log, scripts) is not { } point)
            {
                log.Error($"[VisitAPI] {label}：藏身处角色 {id} 找不到剧本 {script} 的节点 <{node}>（节点名照剧本里 <> 里的写；剧本不是商人 id 那份的另写 script），这一条不生效"
                    + $" / {label}: hideout character {id} can't find node <{node}> of script {script} (the node name is what's inside <> in the script; if the script isn't the one named after the trader id, add script); this one does nothing");
                return null;
            }
            o["point"] = point;
        }
        foreach (var key in new[] { "pose", "talkPose" })
            if (Shared.Str(e, key) is { } name && !poses.Any(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)))
                log.Error($"[VisitAPI] {label}：藏身处角色 {id} 的 {key}「{name}」在 poses 文件夹里找不到，她照底姿势站着"
                    + $" / {label}: the {key} “{name}” of hideout character {id} isn't in the poses folder; she stands in the base pose");
        return o;
    }

    /// 这一条缺的字段名（id、trader、look 的四样、at 的 x / y / z）；都齐给空表
    static List<string> Missing(JsonElement e)
    {
        var missing = new List<string>();
        foreach (var key in new[] { "id", "trader" })
            if (string.IsNullOrWhiteSpace(Shared.Str(e, key))) missing.Add(key);
        var look = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("look", out var l) ? l : default;
        foreach (var part in new[] { "head", "body", "feet", "hands" })
            if (string.IsNullOrWhiteSpace(Shared.Str(look, part))) missing.Add("look." + part);
        var at = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("at", out var a) ? a : default;
        foreach (var axis in new[] { "x", "y", "z" })
            if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty(axis, out var n) || n.ValueKind != JsonValueKind.Number) missing.Add("at." + axis);
        return missing;
    }

    /// 剧本 script 里节点 node 的起点 id：先找 own（这一条所在的包）、再按先后找别的包的 dialogue\剧本名.json，起点表（StartPoints）里有才算；
    /// 每份剧本先按原名算、再按「包文件夹名/剧本名」算（加话剧本的 id 这么算，同 SpawnRouter.LineOf）。找不到给 null；读坏的剧本报一句、当作这里没有
    static string? PointOf(string script, string node, PackInfo own, ISptLogger<HideoutRouter> log, ParsedScripts scripts)
    {
        foreach (var pack in ContentPacks.All(log).OrderBy(p => string.Equals(p.Folder, own.Folder, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            var file = Path.Combine(pack.Folder, "dialogue", script + ".json");
            if (!File.Exists(file)) continue;
            try
            {
                var root = scripts.Root(file);
                foreach (var point in new[] { Ids.Make("startpoint", script, node), Ids.Make("startpoint", Path.GetFileName(pack.Folder) + "/" + script, node) })
                    if (HasStart(root, point)) return point;
            }
            catch (Exception e)
            {
                log.Error($"[VisitAPI] 剧本 {pack.Name}/dialogue/{script}.json 读不动，当作找不到节点 <{node}>"
                    + $" / Script {pack.Name}/dialogue/{script}.json can't be read, so node <{node}> counts as not found: {e.Message}");
            }
        }
        return null;
    }

    /// 这份剧本（解析后的根）的起点表里有没有这个起点
    static bool HasStart(JsonElement root, string point) =>
        root.TryGetProperty("elements", out var els) && els.ValueKind == JsonValueKind.Array
        && els.EnumerateArray().Any(el => el.ValueKind == JsonValueKind.Object && el.TryGetProperty("StartPoints", out var sp)
            && sp.ValueKind == JsonValueKind.Object && sp.TryGetProperty(point, out _));
}
