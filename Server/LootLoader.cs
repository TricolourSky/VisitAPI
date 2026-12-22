using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 读内容包 `loot\*.json`（作者手写：{ "地图": [ 刷新点… ] }）加进地图的「强制刷新点」，剧情物品每局都按这里刷。
/// 格式就是原版 looseLoot.json 里 spawnpointsForced 的格式，原样塞进去、不解释。
/// 「几个位置只刷一个」用 SPT 原生的分组：同一个 `template.Id` 的几个强制点，生成战利品时按各自 probability 抽一个（LocationLootGenerator.ChooseForcedPositions）。
/// 什么时候出现交给客户端（GameWorld.ManageQuestLoot 按玩家的任务决定放不放任务物品）。
/// 挂法同 SPT 自己加刷新点（PostDbLoadService.AddCustomLooseLootPositions，LazyLoad.AddTransformer）。
/// ⚠️ 每次都反序列化一份新的：生成战利品时会改写刷新点里的物品，不能拿同一份对象反复用。
[Injectable]
public class LootLoader(LocationTable locations, JsonUtil json, ISptLogger<LootLoader> log)
{
    /// 各包的刷新点加进地图
    public void Apply(IReadOnlyList<PackInfo> packs)
    {
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "loot"))
                ApplyFile(pack, file);
    }

    void ApplyFile(PackInfo pack, string file)
    {
        var label = $"{pack.Name}/{Path.GetFileName(file)}";
        Dictionary<string, List<Spawnpoint>>? byMap;
        try { byMap = json.Deserialize<Dictionary<string, List<Spawnpoint>>>(File.ReadAllText(file)); }
        catch (Exception e) { log.Error($"[VisitAPI] loot {label} 读不动，整个文件跳过 / loot {label} can't be read; the whole file is skipped: {e.Message}"); return; }
        if (byMap == null) return;
        foreach (var (map, points) in byMap) AddToMap(map, points, label);
    }

    void AddToMap(string map, List<Spawnpoint>? points, string label)
    {
        if (points == null || points.Count == 0) return;
        // ⚠️ SPT 生成战利品时对强制刷新点无条件读 Template.Id / Template.Items：缺了整张图的战利品都生成不出来、进不了图
        var bad = points.RemoveAll(p => p?.Template == null || string.IsNullOrEmpty(p.Template.Id) || p.Template.Items == null || !p.Template.Items.Any());
        if (bad > 0) log.Error($"[VisitAPI] loot {label}：{map} 有 {bad} 个刷新点缺 template / Id / Items，已丢掉（不丢的话整张图生成不了战利品）"
            + $" / loot {label}: {bad} spawn point(s) on {map} lack template / Id / Items and were dropped (kept, the whole map couldn't generate loot)");
        if (points.Count == 0) return;

        var location = locations.GetLocation(map);
        if (location?.LooseLoot == null) { log.Error($"[VisitAPI] loot {label}：服务端没有地图 {map}，{points.Count} 个刷新点没处放"
            + $" / loot {label}: the server has no map {map}, so {points.Count} spawn point(s) have nowhere to go"); return; }

        var raw = json.Serialize(points);
        location.LooseLoot.AddTransformer(loot =>
        {
            if (loot == null) return loot;
            var fresh = json.Deserialize<List<Spawnpoint>>(raw) ?? new List<Spawnpoint>();
            loot.SpawnpointsForced = (loot.SpawnpointsForced ?? Enumerable.Empty<Spawnpoint>()).Concat(fresh).ToList();
            return loot;
        });
    }
}
