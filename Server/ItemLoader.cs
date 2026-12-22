using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Loaders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Bundles;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 内容包自带的任务物品：
/// `items\*.json`：{ "物品id": { "template": {完整物品模板}, "locales": { "语言": { "Name", "ShortName", "Description" } }, "handbook": { "parentId", "price" } } }
/// → SPT 原生 CustomItemService.CreateItem（进物品表、手册、各语言文案；不进跳蚤）；模型可以直接借原版的（模板 _props.Prefab.path 写原版的包路径）。
/// `bundles.json` + `bundles\<key>`（自制模型）：原生 BundleLoader 只扫模组根目录，扫不到 `packs\<包>\` 下面，这里照它的写法自己登记
/// （ModPath = 包文件夹相对 SPT_Runtime；客户端 SPTushonka 照常按 /files/bundle/<key> 取）。
/// ⚠️ 必须在 TraderRegistration 这一档，不能放进 PackLoader（PostLoad）：读档开始以后（SaveCallbacks，600000）CreateItem 直接抛
/// 「items must be added before profiles load」，开服末尾的数据库完整性检查也会抓「读档后多出来的物品」。
/// ⚠️ 撤包前，档案里（仓库、任务仓库、邮件附件）不能留着包里的物品：SPT 默认 removeModItemsFromProfile: false，读到表里没有的物品直接读档失败。
[Injectable(typePriority: OnLoadOrder.TraderRegistration)]
public class ItemLoader(CustomItemService items, TemplateTable templates, BundleLoader bundles, BundleHashCacheService bundleHashes,
    JsonUtil json, ISptLogger<ItemLoader> log) : IOnLoad
{
    /// 物品 id → 哪个包登记的：两个包带同一件时点名、先来的赢
    readonly Dictionary<string, string> owner = new(StringComparer.OrdinalIgnoreCase);

    /// ⚠️ 最外层要兜住：SPT 不接 IOnLoad 抛出来的异常，这里一抛整个服务端就起不来
    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var bundleCount = 0;
        try
        {
            foreach (var pack in ContentPacks.All(log))
            {
                LoadItems(pack);
                bundleCount += await LoadBundles(pack, cancellationToken);
            }
            if (bundleCount > 0) await SaveHashCache(cancellationToken);
        }
        catch (Exception e) { log.Error($"[VisitAPI] 包内物品 / 模型包登记到一半出错，后面的没登记 / Registering pack items / model bundles failed partway; the rest weren't registered: {e.Message}"); }
    }

    void LoadItems(PackInfo pack)
    {
        foreach (var file in ContentPacks.DataFiles(pack, "items"))
        {
            var label = $"{pack.Name}/items/{Path.GetFileName(file)}";
            try
            {
                using var doc = ContentPacks.ParseFile(file);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] 物品 {label}：最外层要是 {{ 物品id: {{ … }} }}，整个文件跳过"
                    + $" / Items {label}: the top level must be {{ itemId: {{ … }} }}; the whole file is skipped"); continue; }
                foreach (var entry in doc.RootElement.EnumerateObject()) Register(entry.Name, entry.Value, label);
            }
            catch (Exception e) { log.Error($"[VisitAPI] 物品 {label} 读不动，整个文件跳过 / Items {label} can't be read; the whole file is skipped: {e.Message}"); }
        }
    }

    /// 一件物品。表里已有同 id：前一个包登记的点名「先来的赢」，原版 / 别的模组已有的沿用它的
    void Register(string id, JsonElement entry, string label)
    {
        if (!MongoId.IsValidMongoId(id)) { log.Error($"[VisitAPI] 物品 {label}：「{id}」不是 24 位物品 id，跳过 / Items {label}: “{id}” isn't a 24-character item id; skipped"); return; }
        if (templates.Items.ContainsKey(new MongoId(id)))
        {
            if (owner.TryGetValue(id, out var first)) log.Error($"[VisitAPI] 物品 {id} 在 {first} 和 {label} 里都有，用前者 / Item {id} is in both {first} and {label}; using the first");
            return;
        }
        var template = Template(id, entry, label);
        if (template == null) return;
        var handbook = entry.TryGetProperty("handbook", out var h) && h.ValueKind == JsonValueKind.Object ? h : default;
        var parent = Shared.Str(handbook, "parentId");
        var result = items.CreateItem(new NewItemDetails
        {
            NewItem = template,
            Locales = Locales(entry),
            AddToHandbook = !string.IsNullOrEmpty(parent),
            HandbookParentId = parent,
            HandbookPriceRoubles = handbook.ValueKind == JsonValueKind.Object && handbook.TryGetProperty("price", out var p)
                                   && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false
        }, Assembly.GetExecutingAssembly());
        if (!result.Success)
        {
            log.Error($"[VisitAPI] 物品 {id}（{label}）登记失败 / Registering item {id} ({label}) failed: {string.Join("；", result.Errors ?? new List<string>())}");
            return;
        }
        owner[id] = label;
    }

    /// 物品模板：先规整成标准 JSON（去掉注释 / 多余逗号）再交给 SPT 反序列化；模板里的 _id 要和键一样，免得登记到别的 id 上
    TemplateItem? Template(string id, JsonElement entry, string label)
    {
        if (!entry.TryGetProperty("template", out var tpl) || tpl.ValueKind != JsonValueKind.Object)
        {
            log.Error($"[VisitAPI] 物品 {id}（{label}）没有 template，跳过 / Item {id} ({label}) has no template; skipped");
            return null;
        }
        TemplateItem? template;
        try { template = json.Deserialize<TemplateItem>(JsonSerializer.Serialize(tpl)); }
        catch (Exception e) { log.Error($"[VisitAPI] 物品 {id}（{label}）的 template 读不动 / The template of item {id} ({label}) can't be read: {e.Message}"); return null; }
        if (template == null || !string.Equals(template.Id.ToString(), id, StringComparison.OrdinalIgnoreCase))
        {
            log.Error($"[VisitAPI] 物品 {id}（{label}）的 template._id（{template?.Id}）和键对不上，跳过 / The template._id ({template?.Id}) of item {id} ({label}) doesn't match its key; skipped");
            return null;
        }
        return template;
    }

    /// 物品名字 / 简称 / 说明（字段写大写 Name / ShortName / Description，也认小写）。
    /// ⚠️ SPT 对包里没写的语言用字典里的第一种语言补（AddToLocaleDbs），所以英文放第一个、没英文放中文（内容包文案没写的语言出英文、英文也没写出中文）。
    static Dictionary<string, LocaleDetails> Locales(JsonElement entry)
    {
        var all = new List<(string Lang, LocaleDetails Text)>();
        if (entry.TryGetProperty("locales", out var loc) && loc.ValueKind == JsonValueKind.Object)
            foreach (var lang in loc.EnumerateObject().Where(l => l.Value.ValueKind == JsonValueKind.Object))
                all.Add((lang.Name, new LocaleDetails
                {
                    Name = Shared.Str(lang.Value, "Name") ?? Shared.Str(lang.Value, "name"),
                    ShortName = Shared.Str(lang.Value, "ShortName") ?? Shared.Str(lang.Value, "shortName"),
                    Description = Shared.Str(lang.Value, "Description") ?? Shared.Str(lang.Value, "description")
                }));
        static int Rank(string lang) => lang.Equals("en", StringComparison.OrdinalIgnoreCase) ? 0 : lang.Equals("ch", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        var result = new Dictionary<string, LocaleDetails>(StringComparer.OrdinalIgnoreCase);
        foreach (var (lang, text) in all.OrderBy(x => Rank(x.Lang)))
            result.TryAdd(lang, text);
        return result;
    }

    /// 包里的 bundles.json（原生 BundleManifest 格式）→ 一条条登记
    async Task<int> LoadBundles(PackInfo pack, CancellationToken ct)
    {
        var manifestFile = Path.Combine(pack.Folder, "bundles.json");
        if (!File.Exists(manifestFile)) return 0;
        BundleManifest? manifest;
        try { manifest = await json.DeserializeFromFileAsync<BundleManifest>(manifestFile, ct); }
        catch (Exception e) { log.Error($"[VisitAPI] {pack.Name}/bundles.json 读不动，模型包都没登记"
            + $" / {pack.Name}/bundles.json can't be read, so none of the model bundles were registered: {e.Message}"); return 0; }
        // ModPath 相对 SPT_Runtime（服务端的当前目录）：原生 BundleLoader、SPTushonka 发 / 读包都按 ModPath/bundles/key 拼路径
        var modPath = Shared.Relative(pack.Folder);
        var n = 0;
        foreach (var entry in manifest?.Manifest ?? [])
            if (await AddBundle(pack, modPath, entry, ct)) n++;
        return n;
    }

    /// 一个模型包：已经登记过的（原版 / 别的模组 / 前一个包）沿用；文件不在、不是 Unity 包、打不开（被占用 / 没权限）都报出来、跳过这一个
    async Task<bool> AddBundle(PackInfo pack, string modPath, BundleManifestEntry? entry, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(entry?.Key)) return false;
        // 已经登记过了（原版、别的模组或前一个包）：沿用
        if (bundles.GetBundle(entry.Key) != null) return false;
        var path = Path.Join(modPath, "bundles", entry.Key).Replace('\\', '/');
        if (!File.Exists(path)) { log.Error($"[VisitAPI] 模型包 {entry.Key}（{pack.Name}）的文件不在 / The file of model bundle {entry.Key} ({pack.Name}) isn't there: {path}"); return false; }
        try
        {
            var hash = await bundleHashes.GetOrCalculateHashAsync(path, ct);
            if (hash == null) { log.Error($"[VisitAPI] 模型包 {entry.Key}（{pack.Name}）不是 Unity 模型包，跳过 / Model bundle {entry.Key} ({pack.Name}) isn't a Unity bundle; skipped"); return false; }
            bundles.AddBundle(entry.Key, new BundleInfo
            {
                ModPath = modPath,
                Bundle = entry,
                Crc = hash.Crc,
                Size = hash.Size,
                ModifiedUtcTicks = hash.ModifiedUtcTicks
            });
            return true;
        }
        catch (Exception e) { log.Error($"[VisitAPI] 模型包 {entry.Key}（{pack.Name}）打不开（文件被占用 / 没权限？），跳过"
            + $" / Model bundle {entry.Key} ({pack.Name}) can't be opened (file in use / no permission?); skipped: {e.Message}"); return false; }
    }

    /// 原生加载模型包的最后一步是把见过的包的校验值写进 user\cache\bundleHashCache.json（BundleLoader.LoadBundlesAsync），
    /// 可它在所有 IOnLoad 之前就写完了，那时还没有我们的包，每次开服都要重算；这里照原生补写一次整份。写不了只是下次重算，不影响用。
    async Task SaveHashCache(CancellationToken ct)
    {
        try { await bundleHashes.WriteCacheAsync(ct); }
        catch (Exception e) { log.Warning($"[VisitAPI] 模型包校验值缓存没写成（下次开服会重算，别的不受影响）"
            + $" / The model bundle checksum cache wasn't written (it's worked out again at the next startup; nothing else is affected): {e.Message}"); }
    }
}
