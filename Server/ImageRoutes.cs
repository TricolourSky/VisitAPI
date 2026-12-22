using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Services.Image;

namespace VisitAPI.Server;

/// 把内容包里的图片 / 视频登记成网址（文件留在包自己的文件夹里，不搬进 SPT_Data），用 SPT 原生的 ImageRouter（网址 → 磁盘文件表）。
/// 网址都带包名（名字怎么换见 PackAssets）：`images\banners\` → `/files/quest/icon/<包>/…`（任务的 image 字段，QuestInjector 开服时换上）；
/// `images\icons\` → `/files/quest/chapters_icon/<包>/…`（任务的 icon 字段）；`images\dialogue\` 的图 → `/files/dialogue/event/<包>/…`（台词背景）、
/// 视频 → `/files/visitapi/video/<包>/…`；`images\choices\` → `/files/visitapi/choices/<包>/…`（抉择图）。
/// ⚠️ 网址和原版（或别的模组先登记的）撞了就报错跳过，不顶掉人家的：SPT 的登记表后登记的盖前面的（AddRoute 就是 routes[key] = value）。
[Injectable]
public class ImageRoutes(ISptLogger<ImageRoutes> log, ImageRouter images, ImageRouterService routes)
{
    /// 登记的几类（声音归 AudioRoutes）
    static readonly PackAssets.Kind[] Kinds =
        [PackAssets.Kind.Banner, PackAssets.Kind.Icon, PackAssets.Kind.Dialogue, PackAssets.Kind.Video, PackAssets.Kind.Choice];

    /// 登记所有包的图片 / 视频
    public void Register(IReadOnlyList<PackInfo> packs)
    {
        foreach (var pack in packs)
            foreach (var kind in Kinds)
            {
                foreach (var clash in PackAssets.Clashes(pack, kind)) log.Error(clash);
                foreach (var asset in PackAssets.All(pack, kind).Where(a => !Taken(a))) images.AddRoute(asset.Key, asset.File);
            }
    }

    /// 这个网址登记表里已经有了（原版图，或别的模组先登记的）→ 报错、不登记
    bool Taken(PackAssets.Asset asset)
    {
        if (!routes.ExistsByKey(Shared.RouteKey(asset.Key))) return false;
        log.Error($"[VisitAPI] 图片 {asset.Label} 的网址 {asset.Url} 原版（或别的模组）已经登记了，跳过 —— 登记了会顶掉人家的"
            + $" / The URL {asset.Url} of image {asset.Label} is already registered by the stock game (or another mod); skipped — registering it would replace theirs");
        return true;
    }

    /// 开服时核对每个包 confirm\ 里用到的抉择键：包的 images\choices\ 里缺 键_yes / 键_no 图的报一句
    public void CheckChoices(IReadOnlyList<PackInfo> packs)
    {
        foreach (var pack in packs.Where(p => p.WebClash == null))
            foreach (var key in ConfirmKeys(pack))
            {
                var missing = new[] { "_yes", "_no" }.Select(side => key + side)
                    .Where(stem => PackAssets.FindStem(pack, PackAssets.Kind.Choice, stem) == null).ToList();
                if (missing.Count > 0)
                    log.Warning($"[VisitAPI] 内容包 {pack.Name} 的抉择窗 {key}：images\\choices\\ 里没有 {string.Join(" / ", missing)} 图，"
                        + "游戏里显示原生默认图"
                        + $" / Content pack {pack.Name}, key-choice window {key}: images\\choices\\ has no {string.Join(" / ", missing)} picture, so the game shows the stock default picture");
            }
    }

    /// 包里 confirm\*.json 用到的抉择键（去重、按出现的先后）；读不动的文件跳过（端给插件时 ConfirmRouter 会报）
    static List<string> ConfirmKeys(PackInfo pack)
    {
        var keys = new List<string>();
        foreach (var file in ContentPacks.DataFiles(pack, "confirm"))
            try
            {
                using var doc = ContentPacks.ParseFile(file);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var line in doc.RootElement.EnumerateObject())
                    if (Shared.Str(line.Value, "key") is { Length: > 0 } key && !keys.Contains(key)) keys.Add(key);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return keys;
    }
}
