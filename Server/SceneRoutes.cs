using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 作者自制的 3D 场景表：读包里 `scene\<剧本名>.json`（编译器写的 { "trader": "商人id", "scene": "场景名" }）和场景包 `scenes\<场景名>.bundle`，
/// 开服时把两样对上，客户端取 GET /visitapi/scenes：{ "商人id": { "scene", "file", "web" } }。
/// file = 相对 SPT_Runtime 的路径，客户端直接读盘，包里找不到场景包时没有这一项；
/// web = 同一个文件的网址 `/files/visitapi/scenes/<包>/<Safe(场景名)>`（ImageRouter 发，支持 Range），服务端不在本机时的退路。
/// 找场景包：同一个包 `scenes\` 里先找 名字.bundle、再找没扩展名的 名字、再找第一个以名字开头的文件（不分大小写）。一家商人两个场景：点名、先来的赢。
[Injectable]
public class SceneTable(ISptLogger<SceneTable> log, ImageRouter images)
{
    public const string WebRoute = "/files/visitapi/scenes/";

    /// 商人 id → 场景。路由是静态的、拿不到注入，所以放静态表；开服时建一次，之后只读
    internal static readonly Dictionary<string, SceneEntry> Entries = new(StringComparer.OrdinalIgnoreCase);

    /// 登记过的场景网址 → 场景包（Safe 以后两个场景名可能一样，别让后面的悄悄顶掉前面的）
    readonly Dictionary<string, string> urls = new(StringComparer.OrdinalIgnoreCase);

    public sealed class SceneEntry
    {
        [JsonPropertyName("scene")] public string Scene { get; init; } = "";
        [JsonPropertyName("file")] public string? File { get; init; }
        [JsonPropertyName("web")] public string? Web { get; init; }
    }

    /// PackLoader 调：各包 scene\ 里的场景登记进表
    public void Build(IReadOnlyList<PackInfo> packs)
    {
        Entries.Clear();
        urls.Clear();
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "scene"))
                Read(pack, file, owner);
    }

    void Read(PackInfo pack, string file, Dictionary<string, string> owner)
    {
        var label = $"{pack.Name}/scene/{Path.GetFileName(file)}";
        string? trader, scene;
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            trader = Shared.Str(doc.RootElement, "trader");
            scene = Shared.Str(doc.RootElement, "scene")?.Trim();
        }
        catch (Exception e) { log.Error($"[VisitAPI] 场景 {label} 读不动，跳过 / Scene {label} can't be read; skipped: {e.Message}"); return; }
        if (trader is not { Length: 24 } || !MongoId.IsValidMongoId(trader) || string.IsNullOrEmpty(scene))
        {
            log.Error($"[VisitAPI] 场景 {label} 格式不对（要有 24 位 trader 和 scene），跳过 / Scene {label} has the wrong format (it needs a 24-character trader and a scene); skipped");
            return;
        }
        if (owner.TryGetValue(trader, out var first)) { log.Error($"[VisitAPI] 商人 {trader} 在 {first} 和 {label} 里都配了场景，用前者"
            + $" / Trader {trader} has a scene in both {first} and {label}; using the first"); return; }
        owner[trader] = label;
        var bundle = FindBundle(pack, scene);
        if (bundle == null)
            log.Warning($"[VisitAPI] 场景 {scene}（{label}）在 {pack.Name}/scenes/ 里没找到场景包（{scene}.bundle / {scene} / {scene}*），"
                + "游戏里这家商人点访问时没有 3D 场景"
                + $" / Scene {scene} ({label}): no scene bundle in {pack.Name}/scenes/ ({scene}.bundle / {scene} / {scene}*), so this trader has no 3D scene when you click Visit in game");
        Entries[trader] = new SceneEntry { Scene = scene, File = bundle == null ? null : Shared.Relative(bundle), Web = WebFor(pack, scene, bundle) };
    }

    /// 名字.bundle → 名字 → 第一个以名字开头的文件
    static string? FindBundle(PackInfo pack, string scene)
    {
        var dir = Path.Combine(pack.Folder, "scenes");
        if (!Directory.Exists(dir)) return null;
        foreach (var exact in new[] { Path.Combine(dir, scene + ".bundle"), Path.Combine(dir, scene) })
            if (File.Exists(exact)) return exact;
        return Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(f => Path.GetFileName(f).StartsWith(scene, StringComparison.OrdinalIgnoreCase));
    }

    /// 登记场景包的网址（带包名、场景名换成 Safe）；没有场景包、包的网址名和别的包撞了、网址已经给了别的场景包都给 null
    string? WebFor(PackInfo pack, string scene, string? bundle)
    {
        if (bundle == null || pack.WebClash != null) return null;
        var url = $"{WebRoute}{pack.Web}/{Shared.Safe(scene)}";
        if (urls.TryGetValue(url, out var first) && !string.Equals(first, bundle, StringComparison.OrdinalIgnoreCase))
        {
            log.Error($"[VisitAPI] 场景 {scene}（{pack.Name}）的网址 {url} 已经给了 {Path.GetFileName(first)}，这个场景包不登记网址 —— 场景名换个写法"
                + $" / The URL {url} of scene {scene} ({pack.Name}) already belongs to {Path.GetFileName(first)}, so this scene bundle gets no URL — spell the scene name differently");
            return null;
        }
        urls[url] = bundle;
        images.AddRoute(url, bundle);
        return url;
    }

}

/// GET /visitapi/scenes：开服时 SceneTable 建好的「商人 → 场景」表。
[Injectable]
public class SceneRouter(JsonUtil jsonUtil, HttpResponseUtil httpResponse)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/scenes",
            (url, info, sessionId, output, ct) =>
                ValueTask.FromResult<object>(httpResponse.GetBody(SceneTable.Entries)),
            typeof(PackRequest))
    ]);
