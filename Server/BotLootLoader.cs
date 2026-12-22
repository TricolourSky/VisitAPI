using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers.Bot;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Bots;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 读内容包 `botloot\*.json`（作者手写）改兵种身上的物品：{ "兵种（小写）": { "pockets" / "backpack" / "vest": { "物品id": 权重 }, "ensure": ["物品id", …] } }。
/// pockets / backpack / vest：权重写进原生物品池，原生照抽。
/// ensure：必带，兵生成完身上没有就补一件 —— 先照原生的放法（口袋 / 胸挂 / 背包），放不下就把口袋里一件（优先备用弹匣）原地换掉；
/// 只适合 1×1 的物品（换口袋那条路不挪格子，大物品会摆重叠）。
/// ⚠️ 兵种按难度有整份替换的变体（BotType.DifficultyVariants，生成时 BotGenerator.ApplyDifficultyVariant 把整个 BotInventory 换成变体的），
/// 只改基础那份的话对应难度吃不到，所以基础 + 每个难度变体一起改。
/// 物品池在开服时改就行：SPT 按池子建的战利品缓存在每局结束时清。
[Injectable]
public class BotLootLoader(ISptLogger<BotLootLoader> log, BotTable bots, TemplateTable templates, BotGeneratorHelper botHelper, ItemHelper items)
{
    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取（同 StoryState）
    static BotLootLoader? Current;

    /// 兵种（小写）→ 必带的物品
    static readonly Dictionary<string, List<MongoId>> Ensure = new(StringComparer.OrdinalIgnoreCase);

    /// 三个池子：口袋 / 背包 / 胸挂
    static readonly (string Field, Func<ItemPools, Dictionary<MongoId, double>> Pool)[] Pools =
    [
        ("pockets", p => p.Pockets ??= new Dictionary<MongoId, double>()),
        ("backpack", p => p.Backpack ??= new Dictionary<MongoId, double>()),
        ("vest", p => p.TacticalVest ??= new Dictionary<MongoId, double>())
    ];

    bool patched;

    /// PostLoad 时调（包物品在 TraderRegistration 那档已经进表，这里查得到）
    public void Apply(IReadOnlyList<PackInfo> packs)
    {
        Current = this;
        Ensure.Clear();
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "botloot"))
                ApplyFile(file, $"{pack.Name}/botloot/{Path.GetFileName(file)}");
        if (Ensure.Count > 0) Patch();
    }

    void ApplyFile(string file, string label)
    {
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] botloot {label}：最外层要是 {{ 兵种: {{ … }} }}，整个文件跳过"
                + $" / botloot {label}: the top level must be {{ botType: {{ … }} }}; the whole file is skipped"); return; }
            foreach (var role in doc.RootElement.EnumerateObject())
            {
                var key = role.Name.ToLowerInvariant();
                if (role.Value.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] botloot {label}：兵种 {role.Name} 后面要是对象，跳过"
                    + $" / botloot {label}: bot type {role.Name} must be followed by an object; skipped"); continue; }
                if (!bots.Types.TryGetValue(key, out var type) || type?.BotInventory?.Items == null)
                {
                    log.Error($"[VisitAPI] botloot {label}：服务端没有兵种「{role.Name}」，跳过 / botloot {label}: the server has no bot type “{role.Name}”; skipped");
                    continue;
                }
                ApplyRole(key, type, role.Value, label);
            }
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] botloot {label} 读不动，整个文件跳过 / botloot {label} can't be read; the whole file is skipped: {e.Message}");
        }
    }

    /// 一个兵种：三个池子的权重写进基础 + 每个难度变体；ensure 记下来等补丁补
    void ApplyRole(string key, BotType type, JsonElement role, string label)
    {
        var inventories = Inventories(type).ToList();
        foreach (var (field, pool) in Pools)
        {
            if (!role.TryGetProperty(field, out var weights)) continue;
            if (weights.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] botloot {label}：{key}.{field} 要是 {{ 物品: 权重 }}，跳过"
                + $" / botloot {label}: {key}.{field} must be {{ item: weight }}; skipped"); continue; }
            foreach (var item in weights.EnumerateObject())
            {
                if (!KnownItem(item.Name, $"{label} {key}.{field}")) continue;
                if (item.Value.ValueKind != JsonValueKind.Number) { log.Error($"[VisitAPI] botloot {label}：{key}.{field}.{item.Name} 的权重不是数字，跳过"
                    + $" / botloot {label}: the weight of {key}.{field}.{item.Name} isn't a number; skipped"); continue; }
                foreach (var inventory in inventories) pool(inventory.Items)[new MongoId(item.Name)] = item.Value.GetDouble();
            }
        }
        ReadEnsure(key, role, label);
    }

    /// 基础那份 + 每个难度变体那份（变体和基础是同一份对象时只算一次）
    static IEnumerable<BotTypeInventory> Inventories(BotType type)
    {
        yield return type.BotInventory;
        foreach (var variant in (type.DifficultyVariants ?? new Dictionary<string, BotTypeVariant>()).Values)
            if (variant?.BotInventory?.Items != null && !ReferenceEquals(variant.BotInventory, type.BotInventory))
                yield return variant.BotInventory;
    }

    /// ensure 的物品记进必带表（物品表里没有的点名跳过）
    void ReadEnsure(string key, JsonElement role, string label)
    {
        if (!role.TryGetProperty("ensure", out var list)) return;
        if (list.ValueKind != JsonValueKind.Array) { log.Error($"[VisitAPI] botloot {label}：{key}.ensure 要是物品 id 数组，跳过"
            + $" / botloot {label}: {key}.ensure must be an array of item ids; skipped"); return; }
        foreach (var tpl in list.EnumerateArray())
        {
            var id = tpl.ValueKind == JsonValueKind.String ? tpl.GetString() : null;
            if (!KnownItem(id, $"{label} {key}.ensure")) continue;
            if (!Ensure.TryGetValue(key, out var wanted)) Ensure[key] = wanted = new List<MongoId>();
            var mongo = new MongoId(id!);
            if (!wanted.Contains(mongo)) wanted.Add(mongo);
        }
    }

    /// 物品不在物品表（写错 / 包物品没登记上）读表时就报，不等生成兵时空引用
    bool KnownItem(string? id, string where)
    {
        if (id is { Length: 24 } && MongoId.IsValidMongoId(id) && templates.Items.ContainsKey(new MongoId(id))) return true;
        log.Error($"[VisitAPI] botloot {where}：「{id}」不是物品表里的物品 id，跳过 / botloot {where}: “{id}” isn't an item id from the item table; skipped");
        return false;
    }

    /// 给刚生成完战利品的兵补必带物品。出错只记日志，不能让生成兵本身失败
    internal void GiveRequired(MongoId botId, BotGenerationDetails? details, BotBaseInventory? inventory)
    {
        var role = details?.RoleLowercase;
        if (role == null || inventory?.Items == null || !Ensure.TryGetValue(role, out var wanted)) return;
        try
        {
            foreach (var tpl in wanted)
            {
                if (inventory.Items.Any(i => i.Template == tpl)) continue;
                var item = new Item { Id = new MongoId(), Template = tpl, Upd = botHelper.GenerateExtraPropertiesForItem(items.GetItem(tpl).Value, role, true) };
                if (!Give(botId, inventory, item) && !ReplaceInPockets(inventory, item))
                    log.Warning($"[VisitAPI] botloot：{role} 身上放不下必带物品 {tpl}（口袋也没东西可换），这只没带"
                        + $" / botloot: {role} has no room for the must-carry item {tpl} (and nothing in the pockets to swap out), so this one goes without it");
            }
        }
        catch (Exception e) { log.Warning($"[VisitAPI] botloot：给 {role} 补必带物品失败（这只照常生成，只是没带）"
            + $" / botloot: adding must-carry items to {role} failed (the bot spawns as usual, just without them): {e.Message}"); }
    }

    /// 先照原生的放法：口袋 / 胸挂 / 背包有空就放
    bool Give(MongoId botId, BotBaseInventory inventory, Item item)
    {
        var slots = new HashSet<EquipmentSlots> { EquipmentSlots.Pockets, EquipmentSlots.TacticalVest, EquipmentSlots.Backpack };
        return botHelper.AddItemWithChildrenToEquipmentSlot(botId, slots, item.Id, item.Template, [item], inventory) == ItemAddedResult.SUCCESS;
    }

    /// 放不下（没胸挂没背包的兵，备用弹匣常先塞满口袋）：把口袋里一件（优先备用弹匣）连同它里面的东西拿掉，
    /// 必带物品放到同一格同一位置 —— 不挪格子，SPT 的容器占位缓存（BotInventoryContainerService）不用动。
    bool ReplaceInPockets(BotBaseInventory inventory, Item item)
    {
        var equipment = inventory.Equipment?.ToString();
        var pockets = inventory.Items!.FirstOrDefault(i => i.SlotId == "Pockets" && i.ParentId == equipment);
        if (pockets == null) return false;
        var pocketsId = pockets.Id.ToString();
        var victim = inventory.Items!.Where(i => i.ParentId == pocketsId)
            .OrderByDescending(i => items.IsOfBaseclass(i.Template, BaseClasses.MAGAZINE)).FirstOrDefault();
        if (victim == null) return false;
        var gone = new HashSet<string> { victim.Id.ToString() };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var i in inventory.Items!)
                if (i.ParentId != null && gone.Contains(i.ParentId) && gone.Add(i.Id.ToString())) grew = true;
        }
        inventory.Items!.RemoveAll(i => gone.Contains(i.Id.ToString()));
        item.ParentId = pocketsId;
        item.SlotId = victim.SlotId;
        item.Location = victim.Location;
        inventory.Items!.Add(item);
        return true;
    }

    /// 用 Harmony 直接挂、挂完自己查一遍（Shared.Hook）
    void Patch()
    {
        if (patched) return;
        patched = Shared.Hook(log, new HarmonyLib.Harmony("com.sora.visitapi.server.botloot"), EnsurePatch.Target, typeof(EnsurePatch), null, nameof(EnsurePatch.Postfix),
            _ => "[VisitAPI] 兵种必带物品挂完一查没挂上，ensure 的物品只在碰巧抽到时才有 / The bot must-carry item hook didn't stick, so ensure items only show up when they happen to be rolled",
            e => "[VisitAPI] 兵种必带物品挂不上，ensure 的物品只在碰巧抽到时才有 / Couldn't hook bot must-carry items, so ensure items only show up when they happen to be rolled: " + e.Message);
    }

    /// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）：GenerateLoot(botId, sessionId, botJsonTemplate, botGenerationDetails, botInventory)
    public static class EnsurePatch
    {
        public static MethodBase Target() =>
            typeof(BotLootGenerator).GetMethod(nameof(BotLootGenerator.GenerateLoot), BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException(nameof(BotLootGenerator), nameof(BotLootGenerator.GenerateLoot));

        public static void Postfix(MongoId botId, BotGenerationDetails botGenerationDetails, BotBaseInventory botInventory)
        {
            // GiveRequired 自己会记异常；这里再兜一层，补不上也不能把生成兵弄崩
            try { Current?.GiveRequired(botId, botGenerationDetails, botInventory); }
            catch { }
        }
    }
}
