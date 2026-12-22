using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 包数据 GET 路由的请求体：客户端不带参数。
public class PackRequest : IRequestData { }

/// 把内容包数据端给客户端插件的 12 条 GET 路由（第一次请求时读包，之后一直给同一份）；这里只登记地址，读法在同名的类里。
/// /visitapi/quests 回内容包注入的任务 id（QuestInjector.PackQuestIds，开服时定好）：客户端的定时任务只替这些接。
/// ⚠️ 各读法类的类名别改、别并成一个：SPT 的文件日志（user\logs\spt）每行都标着记日志的类名，各类用自己的 ISptLogger<类名>。
[Injectable]
public class PackDataRouter(JsonUtil jsonUtil, HttpResponseUtil http,
    ISptLogger<ZoneRouter> zones, ISptLogger<SpawnRouter> spawns, ISptLogger<NpcRouter> npcs, ISptLogger<TalkRouter> talk,
    ISptLogger<MediaRouter> media, ISptLogger<HintRouter> hints, ISptLogger<EffectRouter> effects,
    ISptLogger<ConfirmRouter> confirm, ISptLogger<ScreenRouter> screens, ISptLogger<VisitTabRouter> tabs, ISptLogger<HideoutRouter> hideout)
    : StaticRouter(jsonUtil,
    [
        Get(http, "/visitapi/zones", () => ZoneRouter.Load(zones)),
        Get(http, "/visitapi/spawns", () => SpawnRouter.Load(spawns)),
        Get(http, "/visitapi/npcs", () => NpcRouter.Load(npcs)),
        Get(http, "/visitapi/talk", () => TalkRouter.Load(talk)),
        Get(http, "/visitapi/media", () => MediaRouter.Load(media)),
        Get(http, "/visitapi/hints", () => HintRouter.Load(hints)),
        Get(http, "/visitapi/effects", () => EffectRouter.Load(effects)),
        Get(http, "/visitapi/confirm", () => ConfirmRouter.Load(confirm)),
        Get(http, "/visitapi/screens", () => ScreenRouter.Load(screens)),
        Get(http, "/visitapi/tabs", () => VisitTabRouter.Load(tabs)),
        Get(http, "/visitapi/hideout", () => HideoutRouter.Load(hideout)),
        Get(http, "/visitapi/quests", () => QuestInjector.PackQuestIds.Select(id => id.ToString()).Order(StringComparer.Ordinal).ToList())
    ])
{
    /// 一条路由：每次请求回 load() 的结果（套上原生回包的外壳）；RouteAction 要 ValueTask<object>。
    static RouteAction Get<T>(HttpResponseUtil http, string url, Func<T> load) =>
        new(url, (_, _, _, _, _) => ValueTask.FromResult<object>(http.GetBody(load())), typeof(PackRequest));
}

/// 读包里 `zones\*.json`（编辑器编出来的触发区域，每个文件一个数组，每条带 `id` 和盒子坐标），回给客户端（GET /visitapi/zones）。
/// 原生只认地图 bundle 里的命名触发点，自定义坐标的盒子由客户端在战局里按坐标生成；服务端不解释字段，
/// 只给字幕 `subtitles.pool[]` 里写了 `audio` 的条目加上 `audioUrl`（这个区域所在包 audio\ 里那个声音的网址），别的原样。
public class ZoneRouter
{
    static List<JsonElement>? cached;
    static readonly object Gate = new();
    /// 报过「包里找不到」的声音（包 + 文件名），同一个只报一次
    static readonly HashSet<string> Warned = new(StringComparer.OrdinalIgnoreCase);

    internal static List<JsonElement> Load(ISptLogger<ZoneRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var list = new List<JsonElement>();
            // 区域 id → 包/文件。不同文件撞 id 就点名、先来的赢；同一个文件里的同名条目是有意的（一个区域多个盒子），照常放行。
            var owner = new Dictionary<string, string>(StringComparer.Ordinal);
            ContentPacks.EachItem(log, "zones", FileLabel.Kind, (zone, label, pack) =>
            {
                if (Accept(zone, label, owner, log)) list.Add(WithAudio(zone, pack, log));
            });
            return cached = list;
        }
    }

    /// 这个区域收不收：和前面别的文件撞了 id 的点名、不收
    static bool Accept(JsonElement zone, string label, Dictionary<string, string> owner, ISptLogger<ZoneRouter> log)
    {
        var id = ZoneId(zone);
        if (id != null && owner.TryGetValue(id, out var first) && first != label)
        {
            log.Error($"[VisitAPI] 触发区域 {id} 在 {first} 和 {label} 里都有，用前者 / Trigger zone {id} is in both {first} and {label}; using the first");
            return false;
        }
        if (id != null) owner[id] = label;
        return true;
    }

    /// 字幕 pool 里写了 audio 的条目加 audioUrl（拷一份改，没有 pool 的原样拷）；拷不了（比如对象里有重复的键）就原样交回、报一句，不连累同文件别的区域
    static JsonElement WithAudio(JsonElement zone, PackInfo pack, ISptLogger<ZoneRouter> log)
    {
        if (zone.ValueKind != JsonValueKind.Object || !zone.TryGetProperty("subtitles", out var s) || s.ValueKind != JsonValueKind.Object
            || !s.TryGetProperty("pool", out var pool) || pool.ValueKind != JsonValueKind.Array) return zone.Clone();
        try
        {
            var node = JsonNode.Parse(zone.GetRawText(), null, ContentPacks.Lenient)!;
            foreach (var variant in node["subtitles"]!["pool"]!.AsArray().OfType<JsonObject>().Where(v => v.ContainsKey("audio")))
                AddAudioUrl(variant, zone, pack, log);
            return PackAssets.ToElement(node);
        }
        catch (Exception e)
        {
            log.Warning($"[VisitAPI] 触发区域 {ZoneId(zone)}（内容包 {pack.Name}）的字幕没法加语音网址，区域照常发、这一组只有字幕 —— 查查这个区域的 JSON 有没有重复的键"
                + $" / Trigger zone {ZoneId(zone)} (content pack {pack.Name}): voice URLs can't be added to its subtitles; the zone is sent as usual and this group only has subtitles — check the zone's JSON for duplicate keys: {e.Message}");
            return zone.Clone();
        }
    }

    /// pool 里的一组加 audioUrl：这个包 audio\ 里找不到给 null、同一个文件报一次
    static void AddAudioUrl(JsonObject variant, JsonElement zone, PackInfo pack, ISptLogger<ZoneRouter> log)
    {
        var name = PackAssets.NameIn(variant["audio"]);
        var asset = name == null ? null : PackAssets.Find(pack, PackAssets.Kind.Audio, name);
        variant["audioUrl"] = asset?.Url;
        if (name != null && asset == null && Warned.Add($"{pack.Folder}|{name}"))
            log.Warning($"[VisitAPI] 触发区域 {ZoneId(zone)} 的字幕语音 {name} 在内容包 {pack.Name} 的 audio\\ 里找不到，游戏里这一组只有字幕、不出声"
                + $" / The subtitle voice {name} of trigger zone {ZoneId(zone)} isn't in content pack {pack.Name}'s audio\\, so in game this group only has subtitles, no sound");
    }

    static string? ZoneId(JsonElement zone) =>
        zone.ValueKind == JsonValueKind.Object && zone.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

/// 读包里 `npcs\*.json`（作者手写，战局内 NPC 互动对话），原样回给客户端（GET /visitapi/npcs）。
/// 一条 = 认哪个兵（刷兵条目 / 兵种 / 名字）+ 哪个剧本的哪个节点（起点 id）+ 条件 + 提示语的文案键；
/// 提示语在 `locales\` 里由 LocaleInjector 合进原生文案表，认兵、中立、按 F、对话时让兵站住全在客户端。
public class NpcRouter
{
    static List<JsonElement>? cached;
    static readonly object Gate = new();

    internal static List<JsonElement> Load(ISptLogger<NpcRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var list = new List<JsonElement>();
            var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ContentPacks.EachItem(log, "npcs", FileLabel.Kind, (n, label, pack) =>
            {
                if (Unique(n, label, pack, owner, log)) list.Add(n.Clone());
            });
            return cached = list;
        }
    }

    /// 同一个 id 的战局 NPC 前面的内容包已经有了：点名两个包、这条不发（先来的赢，id 不分大小写）。同一个包里的都发
    static bool Unique(JsonElement n, string label, PackInfo pack, Dictionary<string, string> owner, ISptLogger<NpcRouter> log)
    {
        var id = Shared.Str(n, "id");
        if (id == null || owner.TryAdd(id, pack.Name) || string.Equals(owner[id], pack.Name, StringComparison.OrdinalIgnoreCase)) return true;
        log.Error($"[VisitAPI] 战局 NPC {id} 在内容包 {owner[id]} 和 {pack.Name}（{label}）里都有，用前者 / Raid NPC {id} is in both content pack {owner[id]} and {pack.Name} ({label}); using the first");
        return false;
    }
}

/// 读包里 `talk\*.json`（编辑器编出来：`trader` 商人 id + `options` 数组），按商人合成一张表回给客户端（GET /visitapi/talk）：
/// { "商人id": [ { "quest": "任务id", "status": ["Started", …] } ] }。客户端拿它点亮商人卡上的金色电话和金色「访问」。
public class TalkRouter
{
    static Dictionary<string, List<JsonElement>>? cached;
    static readonly object Gate = new();

    internal static Dictionary<string, List<JsonElement>> Load(ISptLogger<TalkRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var all = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
            ContentPacks.EachFile(log, "talk", FileLabel.Plain, (root, label) => Read(all, root, label, log));
            return cached = all;
        }
    }

    static void Read(Dictionary<string, List<JsonElement>> all, JsonElement root, string label, ISptLogger<TalkRouter> log)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("trader", out var trader) || trader.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
        {
            log.Error($"[VisitAPI] {label} 格式不对（要有 trader 和 options），跳过 / {label} has the wrong format (it needs trader and options); skipped");
            return;
        }
        var id = trader.GetString()!;
        if (!all.TryGetValue(id, out var list)) all[id] = list = new List<JsonElement>();
        foreach (var o in options.EnumerateArray()) list.Add(o.Clone());
    }
}

/// 读包里 `media\*.json`（编辑器编出来：台词 id → 背景图 / 视频 / 语音 / BGM），合成一张表回给客户端（GET /visitapi/media）。
/// 局内对话原生不显示背景（图片 / 视频归入口点上的媒体呈现器，我们的对话点没有），所以客户端在每句播出时按这张表自己画。
/// 每条按它所在的包加上带包名的网址：imageUrl / videoUrl（+ videoFile 相对 SPT_Runtime 的路径）/ voiceUrl / bgmUrl，原字段没写的不加。
public class MediaRouter
{
    static Dictionary<string, JsonElement>? cached;
    static readonly object Gate = new();
    /// 报过「包里找不到」的（包 + 类 + 文件名），同一个只报一次
    static readonly HashSet<string> Warned = new(StringComparer.OrdinalIgnoreCase);

    /// 原字段 → 加的网址字段、在哪一类里找、找不到时日志里的说法（中英各一份，{0} = 文件名）
    static readonly (string Field, string Url, PackAssets.Kind Kind, string Missing, string MissingEn)[] Fields =
    [
        ("image", "imageUrl", PackAssets.Kind.Dialogue, "对话背景 {0} 在 images\\dialogue\\ 里找不到，游戏里用到它的台词没有背景图",
            "dialogue background {0} isn't in images\\dialogue\\, so the lines that use it have no background picture"),
        ("video", "videoUrl", PackAssets.Kind.Video, "背景视频 {0} 在 images\\dialogue\\ 里找不到，游戏里只显示它的海报（没有海报就没背景）",
            "background video {0} isn't in images\\dialogue\\, so the game only shows its poster (no poster, no background)"),
        ("voice", "voiceUrl", PackAssets.Kind.Audio, "台词语音 {0} 在 audio\\ 里找不到，游戏里这几句不出声",
            "line voice {0} isn't in audio\\, so these lines make no sound in game"),
        ("bgm", "bgmUrl", PackAssets.Kind.Audio, "BGM {0} 在 audio\\ 里找不到，游戏里不放这段音乐",
            "BGM {0} isn't in audio\\, so the game doesn't play this music"),
    ];

    internal static Dictionary<string, JsonElement> Load(ISptLogger<MediaRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var all = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            ContentPacks.EachProperty(log, "media", (p, label, pack) =>
            {
                if (all.ContainsKey(p.Name)) log.Error($"[VisitAPI] 台词 {p.Name} 的背景在两个文件里都有（{label}），用先读到的 / The background of line {p.Name} is in two files ({label}); using the one read first");
                else all[p.Name] = WithUrls(p.Value, pack, log);
            });
            return cached = all;
        }
    }

    /// 一句的记录拷一份、按这一句所在的包加上网址字段（见 Fields）；包里找不到的给 null、同一个文件报一次
    static JsonElement WithUrls(JsonElement entry, PackInfo pack, ISptLogger<MediaRouter> log)
    {
        if (entry.ValueKind != JsonValueKind.Object) return entry.Clone();
        var o = JsonNode.Parse(entry.GetRawText(), null, ContentPacks.Lenient)!.AsObject();
        foreach (var f in Fields)
        {
            if (!o.TryGetPropertyValue(f.Field, out var value)) continue;
            var name = PackAssets.NameIn(value);
            var asset = name == null ? null : PackAssets.Find(pack, f.Kind, name);
            o[f.Url] = asset?.Url;
            if (f.Kind == PackAssets.Kind.Video) o["videoFile"] = asset == null ? null : Shared.Relative(asset.File);
            if (name != null && asset == null && Warned.Add($"{pack.Folder}|{f.Kind}|{name}"))
                log.Warning($"[VisitAPI] 内容包 {pack.Name}：" + string.Format(f.Missing, name)
                    + $" / Content pack {pack.Name}: " + string.Format(f.MissingEn, name));
        }
        return PackAssets.ToElement(o);
    }
}

/// 读包里 `confirm\*.json`（编辑器编出来：台词 id → 抉择窗记录，对应 `.dlg` 的 `confirm 键 -> 节点`），合成一张表回给客户端（GET /visitapi/confirm）。
/// 记录里客户端只读 `key`（给原生抉择窗换字）、`yesLine` / `noLine`（两条去路）、服务端加的 `yesUrl` / `noUrl`（这条所在包 images\choices\ 里
/// 键_yes / 键_no 那两张图的网址，没有给 null；缺图开服时 ImageRoutes.CheckChoices 报过）；其余字段原样转发、不解释。
public class ConfirmRouter
{
    static Dictionary<string, JsonElement>? cached;
    static readonly object Gate = new();

    internal static Dictionary<string, JsonElement> Load(ISptLogger<ConfirmRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var all = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            ContentPacks.EachFile(log, "confirm", FileLabel.Plain, (root, label, pack) => Read(all, root, label, pack, log));
            return cached = all;
        }
    }

    static void Read(Dictionary<string, JsonElement> all, JsonElement root, string label, PackInfo pack, ISptLogger<ConfirmRouter> log)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            log.Error($"[VisitAPI] {label} 格式不对（要是「台词id → 记录」的对象），跳过 / {label} has the wrong format (it must be an object of “line id → record”); skipped");
            return;
        }
        foreach (var line in root.EnumerateObject())
            if (all.ContainsKey(line.Name)) log.Warning($"[VisitAPI] {label}：台词 {line.Name} 的抉择窗重复了，用先读到的"
                + $" / {label}: the key-choice window of line {line.Name} is a duplicate; using the one read first");
            else all[line.Name] = WithArt(line.Value, pack);
    }

    /// 一条记录拷一份、加上 yesUrl / noUrl（这条所在包里 键_yes / 键_no 图的网址，没有给 null）
    static JsonElement WithArt(JsonElement record, PackInfo pack)
    {
        if (record.ValueKind != JsonValueKind.Object) return record.Clone();
        var o = JsonNode.Parse(record.GetRawText(), null, ContentPacks.Lenient)!.AsObject();
        var key = Shared.Str(record, "key");
        o["yesUrl"] = key == null ? null : PackAssets.FindStem(pack, PackAssets.Kind.Choice, key + "_yes")?.Url;
        o["noUrl"] = key == null ? null : PackAssets.FindStem(pack, PackAssets.Kind.Choice, key + "_no")?.Url;
        return PackAssets.ToElement(o);
    }
}

/// 读包里 `screens\*.json`（编辑器编出来：台词 id → "Services"，对应 `-> @services`），合成一张表回给客户端（GET /visitapi/screens）。
/// 原生没有「开服务页」的动作，这句发的是开交易界面的 TradingScreenAction；客户端在表里的台词执行时，把开出来的商人界面切到服务页（商人没有服务就留在交易页）。
public class ScreenRouter
{
    static Dictionary<string, string>? cached;
    static readonly object Gate = new();

    internal static Dictionary<string, string> Load(ISptLogger<ScreenRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var all = new Dictionary<string, string>(StringComparer.Ordinal);
            ContentPacks.EachProperty(log, "screens", (p, label) =>
            {
                if (p.Value.ValueKind == JsonValueKind.String && !all.TryAdd(p.Name, p.Value.GetString()!))
                    log.Warning($"[VisitAPI] screens {label}：台词 {p.Name} 前面的文件已经写过了，用前面的 / screens {label}: line {p.Name} was already set by an earlier file; using the earlier one");
            });
            return cached = all;
        }
    }
}

/// 读包里 `talk\*.json` 的 `tab` 字段（编辑器编出来，对应剧本文件头 `tab if 任务=状态`），按商人合成一张表回给客户端（GET /visitapi/tabs）：
/// { "商人id": { "quest": "任务id", "status": ["Success"] } }。任务不在这些状态时商人页的「访问」变灰；没写 tab 的商人不在表里（一直亮）。
public class VisitTabRouter
{
    static Dictionary<string, JsonElement>? cached;
    static readonly object Gate = new();

    internal static Dictionary<string, JsonElement> Load(ISptLogger<VisitTabRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var all = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            ContentPacks.EachFile(log, "talk", FileLabel.Plain, (root, label) => Read(all, root, label, log));
            return cached = all;
        }
    }

    static void Read(Dictionary<string, JsonElement> all, JsonElement root, string label, ISptLogger<VisitTabRouter> log)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tab", out var tab) || tab.ValueKind != JsonValueKind.Object) return;
        if (!root.TryGetProperty("trader", out var trader) || trader.ValueKind != JsonValueKind.String) return;
        if (!all.TryAdd(trader.GetString()!, tab.Clone()))
            log.Error($"[VisitAPI] 商人 {trader.GetString()} 的 tab 在两个文件里都有（{label}），用先读到的 / Trader {trader.GetString()}'s tab is in two files ({label}); using the one read first");
    }
}
