using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 一个内容包。`Error` 不为空表示 pack.json 有问题，但包照读（按文件夹名当包名）。
public record PackInfo(string Name, string Folder, string? Requires, string? Error)
{
    /// pack.json 的 `needs`：建议一起装的包（写包名或文件夹名）。没装只提示、照样加载
    public IReadOnlyList<string> Needs { get; init; } = Array.Empty<string>();

    /// 网址里的包名段（按文件夹名算，见 ContentPacks.WebOf）
    public string Web { get; init; } = ContentPacks.WebOf(Path.GetFileName(Folder));

    /// 网址名和前面哪个包撞了（那个包的文件夹名）；撞了的包图片 / 声音 / 场景都不登记
    public string? WebClash { get; init; }
}

/// ContentPacks.EachFile 给的 label 和日志里怎么称呼一个文件：
/// Kind = label「包名/文件名」、日志「sub 包名/文件名」；Plain = 都是「包名/文件名」；Folder = 都是「包名/sub/文件名」
enum FileLabel { Kind, Plain, Folder }

/// 内容包清单。布局：`<DLL 同级>\packs\<包名>\{quests,dialogue,locales,images,zones,…}\`，包根有 `pack.json`
/// （字段：`name` 包名、`requires` 要的 VisitAPI 版本范围如 `~1.4`、`needs` 建议一起装的包）。进程内只扫一次，谁先要谁触发。
static class ContentPacks
{
    static readonly object Gate = new();
    static IReadOnlyList<PackInfo>? all;

    public static string ModDir => Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;

    public static string Version =>
        (Assembly.GetExecutingAssembly().GetName().Version ?? new System.Version(0, 0, 0)).ToString(3);

    /// 全部内容包（第一次调时扫一遍、查一遍 pack.json，之后直接给缓存）。
    /// 提示挂在第一个调用者（ItemLoader）的日志名下，所以每行都带「[内容包检查]」字样，别看成物品出错。
    public static IReadOnlyList<PackInfo> All<T>(ISptLogger<T>? log = null)
    {
        lock (Gate)
        {
            if (all != null) return all;
            all = Discover(log);
            foreach (var p in all)
                if (p.Error != null)
                    log?.Warning($"{Tag} 内容包 {p.Name} 按文件夹名当包名照读 / Content pack {p.Name} is read with its folder name as the pack name: {p.Error}");
            foreach (var p in all.Where(p => p.WebClash != null))
                log?.Error($"{Tag} 内容包文件夹「{Path.GetFileName(p.Folder)}」和「{p.WebClash}」在网址里是同一个名字 {p.Web}（不分大小写），"
                    + "后面这个包的图片 / 声音 / 场景都登记不上（先来的赢）—— 把其中一个文件夹改个名"
                    + $" / Content pack folders “{Path.GetFileName(p.Folder)}” and “{p.WebClash}” have the same name {p.Web} in URLs (case-insensitive); the later pack's images / sounds / scenes can't be registered (first come wins) — rename one of the folders");
            if (all.Count == 0) log?.Warning($"{Tag} {Path.Combine(ModDir, "packs")} 下面一个内容包都没有，没有剧情可加载"
                + $" / There are no content packs under {Path.Combine(ModDir, "packs")}, so there's no story to load");
            CheckManifests(all, log);
            foreach (var p in all.Where(p => Directory.Exists(Path.Combine(p.Folder, "traders"))))
                log?.Warning($"{Tag} 内容包 {p.Name} 里有 traders 文件夹：VisitAPI 5.0 不登记商人，里面的商人不会进游戏 —— 商人要由你自己的商人模组登记"
                    + $" / Content pack {p.Name} has a traders folder: VisitAPI 5.0 doesn't register traders, so the traders in it won't be in the game — traders have to be registered by your own trader mod");
            return all;
        }
    }

    /// 内容包检查的日志前缀
    const string Tag = "[VisitAPI][内容包检查 / Pack check]";

    /// 按文件夹名排序读每个包；包名（pack.json 的 name，没有就是文件夹名）和前面的包一样（不分大小写）的整包跳过、点名两个文件夹；
    /// 网址名和前面的包撞了（不分大小写）的记下撞了谁
    static List<PackInfo> Discover<T>(ISptLogger<T>? log)
    {
        var root = Path.Combine(ModDir, "packs");
        if (!Directory.Exists(root)) return new List<PackInfo>();

        var list = new List<PackInfo>();
        var webs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var pack = ReadManifest(dir);
            if (!names.TryAdd(pack.Name, Path.GetFileName(dir)))
            {
                log?.Error($"{Tag} 内容包文件夹「{Path.GetFileName(dir)}」和「{names[pack.Name]}」是同一个包（包名都是 {pack.Name}，不分大小写），"
                    + "后面这个整包跳过 —— packs 里别放同一个包的副本 / 旧版，删掉或挪走一个"
                    + $" / Content pack folders “{Path.GetFileName(dir)}” and “{names[pack.Name]}” are the same pack (both named {pack.Name}, case-insensitive); the later one is skipped entirely — don't keep copies / old versions of a pack in packs; delete or move one");
                continue;
            }
            if (!webs.TryAdd(pack.Web, Path.GetFileName(dir))) pack = pack with { WebClash = webs[pack.Web] };
            list.Add(pack);
        }
        return list;
    }

    /// 包在网址里的那一段：文件夹名只有 ASCII 字母数字和 _ - 就原样用，否则 Safe(文件夹名) + "-" + MD5(小写文件夹名的 UTF-8) 前 8 位小写十六进制
    internal static string WebOf(string folderName) =>
        folderName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? folderName
            : $"{Shared.Safe(folderName)}-{Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(folderName.ToLowerInvariant())))[..8]}";

    static PackInfo ReadManifest(string dir)
    {
        var folderName = Path.GetFileName(dir);
        var manifest = Path.Combine(dir, "pack.json");
        if (!File.Exists(manifest)) return new PackInfo(folderName, dir, null, "没有 pack.json / no pack.json");

        try
        {
            using var doc = ParseFile(manifest);
            var root = doc.RootElement;
            var name = Shared.Str(root, "name") ?? folderName;
            return new PackInfo(name, dir, Shared.Str(root, "requires"), null) { Needs = Strings(root, "needs") };
        }
        catch (Exception e)
        {
            return new PackInfo(folderName, dir, null, $"pack.json 读不动 / pack.json can't be read: {e.Message}");
        }
    }

    /// 查 pack.json 的 `requires` / `needs`，对不上只报、照样加载：`requires` 版本范围对不上 → Error（写得不像版本范围的不拦，用 SemanticVersioning 比）；
    /// `needs` 里的包没装 → Warning（按 name 或文件夹名找，不分大小写）。版本号读程序集版本（csproj 的 Version）。
    static void CheckManifests<T>(IReadOnlyList<PackInfo> packs, ISptLogger<T>? log)
    {
        if (log == null) return;
        // 查不了就不查：这里在 All() 里，抛出去整个内容包都读不了
        if (!SemanticVersioning.Version.TryParse(Version, out var version))
        {
            log.Warning($"{Tag} VisitAPI 自己的版本号「{Version}」读不懂，内容包的 requires 这次不查 / Can't read VisitAPI's own version “{Version}”, so content pack requires aren't checked this time");
            return;
        }
        foreach (var p in packs.Where(p => p.Error == null))
        {
            if (!string.IsNullOrWhiteSpace(p.Requires) && SemanticVersioning.Range.TryParse(p.Requires, out var range)
                && !range.IsSatisfied(version))
                log.Error($"{Tag} 内容包 {p.Name} 要的是 VisitAPI {p.Requires}，现在装的是 {Version} —— 照样加载，"
                    + "出问题先换成它要的版本（或请作者更新包）"
                    + $" / Content pack {p.Name} wants VisitAPI {p.Requires}, but {Version} is installed — loading it anyway; if anything goes wrong, first switch to the version it wants (or ask the author to update the pack)");
            foreach (var need in p.Needs.Where(n => !packs.Any(o => IsPack(o, n))))
                log.Warning($"{Tag} 内容包 {p.Name} 建议同时装「{need}」，没找到这个包（只是提示，照样加载） / Content pack {p.Name} recommends also installing “{need}”, which wasn't found (just a notice; loading anyway)");
        }
    }

    static bool IsPack(PackInfo p, string name) =>
        string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFileName(p.Folder), name, StringComparison.OrdinalIgnoreCase);

    /// 字符串数组（去空白、去空串）；没写或不是数组给空表
    static IReadOnlyList<string> Strings(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToList()
            : Array.Empty<string>();

    /// 包里某个子目录下的 `*.json`，按文件名排序（保证多次加载顺序一致）。`.bak` 之类一概不读。
    public static IEnumerable<string> DataFiles(PackInfo p, string subDir)
    {
        var dir = Path.Combine(p.Folder, subDir);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    /// 各内容包 `sub\*.json` 逐个解析，最外层交给 read（按包、文件名的先后）；label 的写法见 FileLabel。
    /// 读坏了（read 里抛的也算）记一行「… 读不动，跳过」，接着读下一个
    internal static void EachFile<T>(ISptLogger<T> log, string sub, FileLabel style, Action<JsonElement, string> read) =>
        EachFile(log, sub, style, (JsonElement root, string label, PackInfo _) => read(root, label));

    /// 同上，read 还拿到这个文件所在的包
    internal static void EachFile<T>(ISptLogger<T> log, string sub, FileLabel style, Action<JsonElement, string, PackInfo> read)
    {
        foreach (var pack in All(log))
            foreach (var file in DataFiles(pack, sub))
            {
                var label = style == FileLabel.Folder ? $"{pack.Name}/{sub}/{Path.GetFileName(file)}" : $"{pack.Name}/{Path.GetFileName(file)}";
                try
                {
                    using var doc = ParseFile(file);
                    read(doc.RootElement, label, pack);
                }
                catch (Exception e) { log.Error($"[VisitAPI] {Named(sub, style, label)} 读不动，跳过 / {Named(sub, style, label)} can't be read; skipped: {e.Message}"); }
            }
    }

    /// 同 EachFile，最外层要是数组：每一条交给 add；不是数组记一行「… 最外层不是数组，跳过」
    internal static void EachItem<T>(ISptLogger<T> log, string sub, FileLabel style, Action<JsonElement, string> add) =>
        EachItem(log, sub, style, (JsonElement item, string label, PackInfo _) => add(item, label));

    /// 同上，add 还拿到这一条所在的包
    internal static void EachItem<T>(ISptLogger<T> log, string sub, FileLabel style, Action<JsonElement, string, PackInfo> add) =>
        EachFile(log, sub, style, (JsonElement root, string label, PackInfo pack) =>
        {
            if (root.ValueKind != JsonValueKind.Array) { log.Error($"[VisitAPI] {Named(sub, style, label)} 最外层不是数组，跳过 / {Named(sub, style, label)}: the top level isn't an array; skipped"); return; }
            foreach (var item in root.EnumerateArray()) add(item, label, pack);
        });

    /// 同 EachFile（日志写「sub 包/文件」），最外层要是对象：每一项交给 add；不是对象记一行「… 最外层不是对象，跳过」
    internal static void EachProperty<T>(ISptLogger<T> log, string sub, Action<JsonProperty, string> add) =>
        EachProperty(log, sub, (JsonProperty p, string label, PackInfo _) => add(p, label));

    /// 同上，add 还拿到这一项所在的包
    internal static void EachProperty<T>(ISptLogger<T> log, string sub, Action<JsonProperty, string, PackInfo> add) =>
        EachFile(log, sub, FileLabel.Kind, (JsonElement root, string label, PackInfo pack) =>
        {
            if (root.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] {sub} {label} 最外层不是对象，跳过 / {sub} {label}: the top level isn't an object; skipped"); return; }
            foreach (var p in root.EnumerateObject()) add(p, label, pack);
        });

    /// 日志里这个文件的称呼
    static string Named(string sub, FileLabel style, string label) => style == FileLabel.Kind ? $"{sub} {label}" : label;

    /// 这几个包 `sub\*.json`（最外层是数组的）里每一条用 pick 取一个字符串，按包、文件名、条目的先后收齐（pick 给 null 的不要）。
    /// 最外层不是数组的文件不报、跳过；读坏了记一行「sub 包/文件 读不动，lost」接着读下一个（lost / lostEn 中英各一份）
    internal static List<string> StringsAt<T>(IReadOnlyList<PackInfo> packs, string sub, Func<JsonElement, string?> pick, string lost, string lostEn, ISptLogger<T> log)
    {
        var found = new List<string>();
        foreach (var pack in packs)
            foreach (var file in DataFiles(pack, sub))
            {
                try
                {
                    using var doc = ParseFile(file);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in doc.RootElement.EnumerateArray())
                        if (pick(item) is { } s) found.Add(s);
                }
                catch (Exception e) { log.Error($"[VisitAPI] {sub} {pack.Name}/{Path.GetFileName(file)} 读不动，{lost}"
                    + $" / {sub} {pack.Name}/{Path.GetFileName(file)} can't be read; {lostEn}: {e.Message}"); }
            }
        return found;
    }

    /// 包里某个子目录下的所有文件（图片用，含子目录）。
    public static IEnumerable<string> AllFiles(PackInfo p, string subDir)
    {
        var dir = Path.Combine(p.Folder, subDir);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    /// 包里 JSON 的宽松读法：允许尾逗号和注释。
    public static readonly JsonDocumentOptions Lenient = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// 读包里的一份 JSON（宽松读法）。开头的 UTF-8 BOM 先去掉（PowerShell 5.1 / 老记事本存的会带，按字节解析的 JsonDocument.Parse 不认它）；没有 BOM 照原样解析
    internal static JsonDocument ParseFile(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return JsonDocument.Parse(bytes.AsMemory(bom ? 3 : 0), Lenient);
    }
}
