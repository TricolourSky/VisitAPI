using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 开服核一遍内容包里写的地图名：spawns 的 `map`、zones / npcs 的 `locations`，对照 SPT 数据库里各图 base.json 的 Id（再加 hideout）。
/// 客户端认图是「不分大小写的相等」（StorySpawns.SameMap、Zone.AppliesTo），所以这里也不分大小写；认不出的那条在游戏里永远不生效，
/// 每个文件里每个写错的名字报一行 Warning（点名包 / 文件 / 条目 / 写的名字，附上全部正确写法）。只报不改。
[Injectable]
public class MapNames(LocationTable locations, ISptLogger<MapNames> log)
{
    /// 各包 spawns / zones / npcs 的地图名都核一遍；文件读不动的不在这报（路由读的时候报）
    public void Check(IReadOnlyList<PackInfo> packs)
    {
        var known = Known();
        if (known.Count <= 1) return;   // 数据库里一张图都读不到就不核，免得每条都报
        var all = string.Join(", ", known.Order(StringComparer.OrdinalIgnoreCase));
        foreach (var pack in packs)
            foreach (var (sub, key) in new[] { ("spawns", "map"), ("zones", "locations"), ("npcs", "locations") })
                foreach (var file in ContentPacks.DataFiles(pack, sub))
                    foreach (var (name, items) in Unknown(file, key, known))
                        log.Warning($"[VisitAPI] {sub} {pack.Name}/{Path.GetFileName(file)}：条目 {string.Join(", ", items.Take(3))}{(items.Count > 3 ? " …" : "")}"
                            + $" 写的地图「{name}」游戏里没有，这{(items.Count > 1 ? $" {items.Count} " : "")}条永远不会生效 —— "
                            + $"写游戏的地图 id（不分大小写；海关是 bigmap、工厂是 factory4_day、藏身处是 hideout），全部"
                            + $" / {sub} {pack.Name}/{Path.GetFileName(file)}: entry {string.Join(", ", items.Take(3))}{(items.Count > 3 ? " …" : "")} uses the map “{name}”, which the game doesn't have, so {(items.Count > 1 ? $"these {items.Count} entries never take" : "it never takes")} effect — use the game's map ids (case-insensitive; Customs is bigmap, Factory factory4_day, the hideout hideout); all of them: {all}");
    }

    /// SPT 认识的地图 id：各图 base.json 的 Id，再加 hideout；不分大小写
    HashSet<string> Known()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hideout" };
        foreach (var location in locations.GetDictionary().Values)
            if (location?.Base?.Id is { Length: > 0 } id) set.Add(id);
        return set;
    }

    /// 一个文件里认不出的地图名 → 写了它的条目（id，没有 id 写「第几条」），按第一次出现的先后；文件读不动给空
    static List<(string Name, List<string> Items)> Unknown(string file, string key, HashSet<string> known)
    {
        var found = new List<(string Name, List<string> Items)>();
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return found;
            var index = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                index++;
                foreach (var name in Names(item, key).Where(n => !known.Contains(n)))
                {
                    var at = found.FindIndex(f => f.Name == name);
                    if (at < 0) found.Add((name, new List<string>()));
                    found[at < 0 ? found.Count - 1 : at].Items.Add(Shared.Str(item, "id") ?? $"#{index}");
                }
            }
        }
        catch (Exception) { found.Clear(); }
        return found;
    }

    /// 一条里写的地图名：map 是一个字符串，locations 是字符串数组；没写给空
    static IEnumerable<string> Names(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var v)) return [];
        if (v.ValueKind == JsonValueKind.String) return [v.GetString()!];
        return v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
    }
}
