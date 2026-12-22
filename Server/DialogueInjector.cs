using System;
using System.Collections.Generic;
using System.Linq;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 把内容包的 dialogue\*.json（编译器产出，格式就是原生的 { "elements": [ … ] }）灌进原生叙事对话表 TemplateTable.Dialogue.Elements。
/// 对话元素自带 localization，所以对话文案不进全局 locales；包里没写的语言在这里用英文补（FillLanguages）。
/// IsStart 的登记成商人的入口对话；IsStart: false 的是给原版商人入口页加选项的加话，进表前后交给 AddonDialogues。
/// NPC 台词的原版动作 / 语音（`anim` / `voice`）进表前由 NativeMotions 照原版填时长（索引在灌包之前建）。
[Injectable]
public class DialogueInjector(
    ISptLogger<DialogueInjector> log,
    TemplateTable templates,
    TradersTable traders,
    LocaleTable locales,
    JsonUtil json,
    AddonDialogues addons,
    NativeMotions motions)
{
    /// 注入的对话里所有写进档案的变量（SetVariable 且 saveScope: Profile）：分支旗子、「由对话完成」的任务变量。
    /// 撤离后补剧情状态要靠这张清单把局内对话写的值带回档案（StoryState）。
    public IReadOnlySet<MongoId> ProfileVariables => profileVariables;
    readonly HashSet<MongoId> profileVariables = new();

    /// 加话挂的隐藏任务要补成空串的文案键（PackLoader 交给 LocaleInjector）。⚠️ 从这里拿：AddonDialogues 是每处注入各一份，别另外注入一个去读
    public IReadOnlyList<string> AddonLocaleKeys => addons.LocaleKeys;

    /// 读所有包的 dialogue 文件灌进对话表
    public void Load(IReadOnlyList<PackInfo> packs)
    {
        // Elements 在 SPT 的模型里是 init-only，不能由我们建，只能往现成的 List 里加；原版带 195 组，为空就是数据库没导进来。
        var table = templates.Dialogue;
        if (table?.Elements == null)
        {
            log.Error("[VisitAPI] 原生对话表没准备好（templates.Dialogue.Elements 是空的），对话没法注入 / The native dialogue table isn't ready (templates.Dialogue.Elements is empty), so no dialogue can be injected");
            return;
        }

        // 表里已有的 id → 哪个内容包的哪个文件灌的（原版 / 别的模组的不在里面），撞号时点名
        var existing = table.Elements.Select(e => e.Id).Distinct().ToDictionary(id => id, _ => (string?)null);
        // 原版动作 / 语音的索引要在灌包之前建：灌进去的是包的，不算原版
        motions.Index(table, packs);

        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "dialogue"))
                LoadFile(pack, file, table, existing);
    }

    /// 灌一份对话文件；坏一组只跳这一组、报「包 / 文件 / id」
    void LoadFile(PackInfo pack, string file, TraderDialogs table, Dictionary<MongoId, string?> existing)
    {
        var label = $"{pack.Name}/{Path.GetFileName(file)}";
        TraderDialogs? parsed;
        try
        {
            parsed = json.DeserializeFromFile<TraderDialogs>(file);
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 对话文件 {label} 读不动，整个文件跳过 / Dialogue file {label} can't be read; the whole file is skipped: {e.Message}");
            return;
        }
        if (parsed?.Elements == null) { log.Error($"[VisitAPI] 对话文件 {label} 里没有 elements，跳过 / Dialogue file {label} has no elements; skipped"); return; }

        foreach (var element in parsed.Elements)
        {
            // ⚠️ 逐组兜住：一组坏数据不能让整个服务端起不来
            try
            {
                if (!Validate(element, label) || !Unique(element, label, existing)) continue;
                if (!Admitted(element, label, out var addon)) continue;
                motions.Fill(element, label);
                FillLanguages(element);
                PointImages(pack, element);
                table.Elements.Add(element);
                LinkAsTraderEntry(element, label);
                if (addon != null) addons.Attach(element, addon, pack);
                CollectProfileVariables(element);
            }
            catch (Exception e) { log.Error($"[VisitAPI] 对话 {element?.Id.ToString() ?? "（空）"}（{label}）处理出错，这一组跳过"
                + $" / Processing dialogue {element?.Id.ToString() ?? "(empty)"} ({label}) failed; this group is skipped: {e.Message}"); }
        }
    }

    /// 这组对话的 id 没被占：占了点名是谁（前面的内容包 / 原版或别的模组）、这组跳过回 false；没占记下是这个文件灌的
    bool Unique(TraderDialogElement element, string label, Dictionary<MongoId, string?> existing)
    {
        if (existing.TryAdd(element.Id, label)) return true;
        var first = existing[element.Id];
        log.Error(first != null
            ? $"[VisitAPI] 对话 {element.Id} 在内容包 {first} 和 {label} 里都有，用前者 —— 同一个商人的剧本只能放在一个内容包里（对话 id 按剧本名和商人 id 算）"
            + $" / Dialogue {element.Id} is in both content pack {first} and {label}; using the first — one trader's script can only be in one content pack (dialogue ids come from the script name and the trader id)"
            : $"[VisitAPI] 对话 {element.Id}（{label}）和原版（或别的模组）已有的对话撞号了，跳过 —— 不能顶掉人家的对话"
            + $" / Dialogue {element.Id} ({label}) clashes with an existing stock (or other mod's) dialogue id; skipped — it can't replace theirs");
        return false;
    }

    /// 入口对话（IsStart）直接放行；加话（IsStart: false）进表前核，不合格的不进表（AddonDialogues.Check 报 Error），合格的挂到哪记进 addon
    bool Admitted(TraderDialogElement element, string label, out AddonDialogues.Link? addon)
    {
        addon = element.IsStart ? null : addons.Check(element, label);
        return element.IsStart || addon != null;
    }

    /// 台词原生 media.image（/files/dialogue/event/<名>）换成这个包 images\dialogue\ 里那张图的带包名网址，包里没有的不动
    static void PointImages(PackInfo pack, TraderDialogElement element)
    {
        var route = PackAssets.Prefix(PackAssets.Kind.Dialogue);
        foreach (var media in (element.Lines ?? []).Select(l => l?.AnimationData?.Media))
            if (media?.Image is { } image && image.StartsWith(route, StringComparison.OrdinalIgnoreCase)
                && PackAssets.Find(pack, PackAssets.Kind.Dialogue, Uri.UnescapeDataString(image[route.Length..])) is { } asset)
                media.Image = asset.Url;
    }

    /// 给包里没写的语言补台词。⚠️ 玩家的游戏语言不在对话里时，客户端查不到台词、原样显示一串 id。
    /// 补法：用英文那份，英文也没写用中文；每门语言一份拷贝（不共用同一个表，免得往某一门里加东西连带改了英文）。
    void FillLanguages(TraderDialogElement element)
    {
        var loc = element.LocalizationDictionary;
        if (loc == null || loc.Count == 0) return;
        var source = loc.GetValueOrDefault("en") ?? loc.GetValueOrDefault("ch");
        if (source == null) return;
        foreach (var code in locales.Global.Keys)
            if (!loc.ContainsKey(code)) loc[code] = new Dictionary<MongoId, string>(source);
    }

    /// 记下这组对话写进档案的变量
    void CollectProfileVariables(TraderDialogElement element)
    {
        foreach (var line in element.Lines ?? [])
            foreach (var action in line?.Actions ?? [])
                if (action?.Type == "SetVariable" && action.SaveScope == "Profile" && action.VariableId is { } id)
                    profileVariables.Add(id);
    }

    /// 把 IsStart 的对话登记成商人的入口对话（商人 base 的 mainDialogue）。
    /// ⚠️ 不登记对话开不起来：客户端会报 Entry dialog id not found 然后结束对话（原版商人 mainDialogue 都有值，只有自定义商人没人填）。
    /// 在这里自动填，而不是让商人模组把 id 硬写进 base.json：那个 id 是编译器按源文件算的哈希，写死就把两个工程用一串哈希焊在一起。
    void LinkAsTraderEntry(TraderDialogElement element, string label)
    {
        if (!element.IsStart) return;
        if (element.MainTrader == default) { log.Warning($"[VisitAPI] 对话 {element.Id}（{label}）是 IsStart 但没写 Trader，没法登记成入口"
            + $" / Dialogue {element.Id} ({label}) is IsStart but has no Trader, so it can't be registered as an entry"); return; }

        if (!traders.TryGetValue(element.MainTrader, out var trader) || trader?.Base == null)
        {
            log.Warning($"[VisitAPI] 对话 {element.Id}（{label}）的商人 {element.MainTrader} 不在商人表里，"
                + "入口没登记上 —— 商人模组要排在 VisitAPI 前面加载（TraderRegistration 档）"
                + $" / Dialogue {element.Id} ({label}): trader {element.MainTrader} isn't in the trader table, so the entry wasn't registered — the trader mod has to load before VisitAPI (the TraderRegistration stage)");
            return;
        }

        var existing = trader.Base.MainDialogue;
        if (!string.IsNullOrEmpty(existing) && existing != element.Id)
        {
            log.Error($"[VisitAPI] 商人 {element.MainTrader} 的入口对话已经是 {existing} 了，"
                + $"{label} 里的 {element.Id} 也标了 IsStart —— 保留前者。一个商人只能有一个入口对话"
                + $" / Trader {element.MainTrader}'s entry dialogue is already {existing}, but {element.Id} in {label} is marked IsStart too — keeping the first. A trader can only have one entry dialogue");
            return;
        }

        trader.Base.MainDialogue = element.Id;
    }

    /// 进表前的最低检查。MainVariable 在原版每组里都等于对话自己的 Id，空着就按这个规律补上，免得状态机没有计步变量、整段对话卡在第 0 步。
    bool Validate(TraderDialogElement? element, string label)
    {
        if (element == null) { log.Error($"[VisitAPI] {label} 的 elements 里有一组是空的（null），跳过 / {label}: one group in elements is empty (null); skipped"); return false; }
        if (element.Id == default) { log.Error($"[VisitAPI] {label} 里有一组对话没有 Id，跳过 / {label} has a dialogue group without an Id; skipped"); return false; }

        if (element.MainVariable == default)
        {
            element.MainVariable = element.Id;
            log.Warning($"[VisitAPI] 对话 {element.Id}（{label}）没有 MainVariable，已按原版规律填成它自己的 Id / Dialogue {element.Id} ({label}) has no MainVariable; filled in with its own Id, as the stock data does");
        }

        if (element.Lines == null || element.Lines.Count == 0)
            log.Warning($"[VisitAPI] 对话 {element.Id}（{label}）一句台词都没有 / Dialogue {element.Id} ({label}) has no lines at all");

        return true;
    }
}
