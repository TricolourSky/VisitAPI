using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 内容包里图片 / 视频 / 声音的索引：每个包每一类第一次用到时扫一遍，记「换完的名字（小写）→ 文件 + 网址」。
/// 改任务 / 对话里的网址、端给插件的表、登记网址都查它，和开服时谁先跑无关（任务、对话比登记图片先进表）。
/// 网址 = `前缀/<包的 web>/<换完的名字>`，子文件夹不进网址；换名：图片 / 视频 = Shared.Safe(主名) + 盘上的扩展名，声音 = AudioRoutes.WebName(文件名)。
static class PackAssets
{
    /// 素材的类：各对应包里一个文件夹、几种扩展名、一个网址前缀（见 Specs）
    internal enum Kind { Dialogue, Video, Choice, Banner, Icon, Audio }

    /// 一个素材：盘上的文件、给出去的网址、登记表的键（网址去掉扩展名）、日志里的称呼（包/包里的路径）
    internal sealed record Asset(string File, string Url, string Key, string Label);

    sealed record Spec(string Folder, string[] Exts, string Route);

    static readonly string[] Pictures = [".png", ".jpg", ".jpeg"];

    /// 声音的扩展名：audio\ 和 voice\<商人id>\ 都只收这三种（客户端认文件头：RIFF / OggS / ID3 或 MPEG 帧）；⚠️ 插件只放得了 WAV，见 AudioRoutes
    static readonly string[] Sounds = [".wav", ".ogg", ".mp3"];

    static readonly Dictionary<Kind, Spec> Specs = new()
    {
        [Kind.Dialogue] = new(Path.Combine("images", "dialogue"), Pictures, "/files/dialogue/event"),
        [Kind.Video] = new(Path.Combine("images", "dialogue"), [".mp4", ".webm"], "/files/visitapi/video"),
        [Kind.Choice] = new(Path.Combine("images", "choices"), Pictures, "/files/visitapi/choices"),
        [Kind.Banner] = new(Path.Combine("images", "banners"), Pictures, "/files/quest/icon"),
        [Kind.Icon] = new(Path.Combine("images", "icons"), Pictures, "/files/quest/chapters_icon"),
        [Kind.Audio] = new("audio", Sounds, "/files/visitapi/audio"),
    };

    /// 这个文件是不是声音（扩展名在 Sounds 里，不分大小写）
    internal static bool IsSound(string file) => Sounds.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    /// 这一类素材网址的前缀，带结尾的 /（如 Dialogue = /files/dialogue/event/，原生台词 media.image 就是这么写的）
    internal static string Prefix(Kind kind) => Specs[kind].Route + "/";

    /// 一个包的一类：换完的名字（小写）→ 素材、按路径排序的清单（撞名的只留先来的）、撞名的说明
    sealed record Shelf(Dictionary<string, Asset> ByKey, List<Asset> List, List<string> Clashes);

    static readonly object Gate = new();
    static readonly Dictionary<(string Folder, Kind Kind), Shelf> Cache = new();

    /// 按文件名在这个包这一类里找（图片按 Safe(主名)、声音按 WebName，子文件夹不算）；找不到给 null
    internal static Asset? Find(PackInfo pack, Kind kind, string fileName) =>
        ShelfOf(pack, kind).ByKey.GetValueOrDefault(KeyOf(kind, Path.GetFileName(fileName)));

    /// 按主名在这个包这一类图片里找（抉择图的「键_yes」：键里的点号不当扩展名）；找不到给 null
    internal static Asset? FindStem(PackInfo pack, Kind kind, string stem) =>
        ShelfOf(pack, kind).ByKey.GetValueOrDefault(Shared.Safe(stem).ToLowerInvariant());

    /// 这个包这一类的全部素材（按路径排序，撞名的只留先来的）
    internal static IReadOnlyList<Asset> All(PackInfo pack, Kind kind) => ShelfOf(pack, kind).List;

    /// 扫这一类时包里换完撞名的（Error 原文，登记网址时报）
    internal static IReadOnlyList<string> Clashes(PackInfo pack, Kind kind) => ShelfOf(pack, kind).Clashes;

    /// JSON 里的非空字符串，别的给 null
    internal static string? NameIn(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;

    /// 改好的 JSON 拷一份交回成 JsonElement（各路由按 JsonElement 回包）
    internal static JsonElement ToElement(JsonNode node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    /// 文件名换完的名字（小写）= 登记表键的最后一段
    static string KeyOf(Kind kind, string fileName) =>
        (kind == Kind.Audio
            ? Path.GetFileNameWithoutExtension(AudioRoutes.WebName(fileName))
            : Shared.Safe(Path.GetFileNameWithoutExtension(fileName))).ToLowerInvariant();

    /// 这个包这一类的索引，第一次要时扫；网址名和别的包撞了的包一律是空的
    static Shelf ShelfOf(PackInfo pack, Kind kind)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue((pack.Folder, kind), out var shelf)) return shelf;
            shelf = new Shelf(new Dictionary<string, Asset>(StringComparer.Ordinal), new List<Asset>(), new List<string>());
            if (pack.WebClash == null) Scan(pack, kind, shelf);
            return Cache[(pack.Folder, kind)] = shelf;
        }
    }

    /// 扫包里这一类的文件夹（含子文件夹、按路径排序）：换完一样的点名、先来的赢
    static void Scan(PackInfo pack, Kind kind, Shelf shelf)
    {
        var spec = Specs[kind];
        foreach (var file in ContentPacks.AllFiles(pack, spec.Folder).Where(f => spec.Exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
        {
            var label = $"{pack.Name}/{Path.GetRelativePath(pack.Folder, file).Replace('\\', '/')}";
            var key = KeyOf(kind, Path.GetFileName(file));
            if (shelf.ByKey.TryGetValue(key, out var first))
            {
                shelf.Clashes.Add($"[VisitAPI] {first.Label} 和 {label} 在网址里是同一个名字（{first.Url}），用前者 —— 改一个的文件名"
                    + $" / {first.Label} and {label} have the same name in URLs ({first.Url}); using the first — rename one of the files");
                continue;
            }
            var name = kind == Kind.Audio
                ? AudioRoutes.WebName(Path.GetFileName(file))
                : Shared.Safe(Path.GetFileNameWithoutExtension(file)) + Path.GetExtension(file);
            var asset = new Asset(file, $"{spec.Route}/{pack.Web}/{name}", $"{spec.Route}/{pack.Web}/{Path.GetFileNameWithoutExtension(name)}", label);
            shelf.ByKey[key] = asset;
            shelf.List.Add(asset);
        }
    }
}
