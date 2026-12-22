using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 把内容包的 `locales\<语言码>.json`（一层扁平的 `{ "键": "文本" }`）合进全局文案表，另补框架自带文案、对话点提示语、提示小窗的字，
/// 并给没写译文的语言补位。任务和对话自带的 localization 不走这里；商人的名字归登记它的商人模组。
[Injectable]
public class LocaleInjector(ISptLogger<LocaleInjector> log, LocaleTable locales, JsonUtil json)
{
    /// 框架自带的文案（键 → 语言码 → 文本；表里没有的语言用英文）。内容包写了同名键就用内容包的。
    /// `visitapi/dialog/talk`：局内对话点没写提示语时用（原生默认键在 SPT 文案表里没有，不补就原样显示英文键名）；
    /// `visitapi/stay/*`：计时区的倒计时框字和走出范围提示；`visitapi/escort/*`：AI 队友就位提示，称呼由 pack.json 的 `escort.label` 写（EscortLabels），没写用「队友」。
    static readonly Dictionary<string, Dictionary<string, string>> Builtin = new()
    {
        ["visitapi/dialog/talk"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "对话", ["en"] = "Talk", ["jp"] = "話す", ["ru"] = "Поговорить",
            ["ge"] = "Sprechen", ["fr"] = "Parler", ["es"] = "Hablar", ["es-mx"] = "Hablar", ["it"] = "Parla",
            ["pl"] = "Rozmawiaj", ["cz"] = "Mluvit", ["sk"] = "Hovoriť", ["hu"] = "Beszélgetés",
            ["po"] = "Conversar", ["tu"] = "Konuş", ["ro"] = "Vorbește", ["kr"] = "대화"
        },
        // 对话卡死兜底：一页选项全被藏掉时原生的「返回」换成它，点了关对话（客户端 DialogEndFallback）；中文以外都是 (End)
        ["visitapi/dialog/end"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "（结束）", ["en"] = "(End)"
        },
        // 聊天邀请 / 剧情页「对话」按钮开不了时右上角那句（客户端 DialogStartRouter）；别的语言退英文
        ["visitapi/invite/unreachable"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "现在接不通，看 BepInEx 日志里 VisitAPI 的 invite 那几行",
            ["en"] = "Cannot connect right now, see the VisitAPI invite lines in the BepInEx log"
        },
        ["visitapi/stay/caption"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "警戒中", ["en"] = "Guarding", ["jp"] = "警戒中", ["ru"] = "Охрана"
        },
        ["visitapi/stay/left"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "离开了警戒范围，计时重新开始", ["en"] = "You left the area. The timer restarts.",
            ["jp"] = "警戒範囲を離れました。タイマーをやり直します。", ["ru"] = "Вы покинули зону. Отсчёт начнётся заново."
        },
        ["visitapi/escort/arrived"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "{0}已就位：{1}", ["en"] = "{0} in position: {1}", ["jp"] = "{0}が到着：{1}", ["ru"] = "{0} на позиции: {1}"
        },
        ["visitapi/escort/sep"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "、", ["en"] = ", ", ["jp"] = "、", ["ru"] = ", "
        },
        ["visitapi/escort/label"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ch"] = "队友", ["en"] = "Teammates", ["jp"] = "仲間", ["ru"] = "Союзники"
        }
    };

    /// 这个语言要补的框架文案（键 → 文本）
    static List<KeyValuePair<string, string>> BuiltinFor(string code)
    {
        var rows = new List<KeyValuePair<string, string>>();
        foreach (var (key, texts) in Builtin)
            rows.Add(new(key, texts.TryGetValue(code, out var t) ? t : texts["en"]));
        return rows;
    }

    /// 合进所有语言的文案表；emptyKeys 是要补成空串的键（合成的隐藏任务的文案：QuestInjector.ExtraLocaleKeys、加话挂的 AddonDialogues.LocaleKeys），内容包写了同名键的用内容包的。
    public void Load(IReadOnlyList<PackInfo> packs, IReadOnlyList<string> emptyKeys)
    {
        var merged = Merge(packs);
        MergeZoneLabels(packs, merged);   // 要在补位之前：提示语也走「英文 → 中文」
        MergeHintTexts(packs, merged);    // 同上：提示小窗的标题 / 正文
        var escortLabels = EscortLabels(packs);
        var fallback = Fallback(merged);

        foreach (var (code, lazyLocale) in locales.Global)
        {
            merged.TryGetValue(code, out var rows);
            var builtin = BuiltinFor(code);
            var escortLabel = escortLabels.TryGetValue(code, out var l) ? l : escortLabels.GetValueOrDefault("en");
            lazyLocale.AddTransformer(data =>
            {
                if (data == null) return data;
                foreach (var (k, v) in builtin) data.TryAdd(k, v);
                foreach (var k in emptyKeys) data.TryAdd(k, string.Empty);
                if (escortLabel != null) data["visitapi/escort/label"] = escortLabel;
                if (rows != null) foreach (var (k, v) in rows) data[k] = v;
                // 这门语言自己写了的上面已经放进去了，没写的才补（英文，没英文用中文）
                foreach (var (k, v) in fallback) data.TryAdd(k, v);
                return data;
            });
        }
    }

    /// 提示小窗的字：`hints\*.json` 每条自带 `title` / `text`（文案键 `visitapi/hint/<id>/title|text`）和 `titles` / `texts`（「语言 → 文字」），
    /// 照着登记进各语言文案（同 MergeZoneLabels）；没有 titles 的不登记
    void MergeHintTexts(IReadOnlyList<PackInfo> packs, Dictionary<string, Dictionary<string, string>> merged)
    {
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "hints"))
                try
                {
                    using var doc = ContentPacks.ParseFile(file);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    foreach (var hint in doc.RootElement.EnumerateArray())
                    {
                        AddTexts(hint, "title", "titles", merged);
                        AddTexts(hint, "text", "texts", merged);
                    }
                }
                catch (Exception e) { log.Error($"[VisitAPI] {pack.Name}/hints/{Path.GetFileName(file)} 读不动，提示小窗的文字跳过"
                    + $" / {pack.Name}/hints/{Path.GetFileName(file)} can't be read, so the hint window texts are skipped: {e.Message}"); }
    }

    /// 对话点的提示语：`zones\*.json` 每个区域的 `label` 是文案键（`visitapi/zone/<区域id>`），`labels` 是「语言 → 文字」
    /// （如 `{ "ch": "...", "en": "..." }`），照着登记进各语言文案，客户端拿 label 当键按游戏语言出字；没有 labels 的不登记，label 原样显示
    void MergeZoneLabels(IReadOnlyList<PackInfo> packs, Dictionary<string, Dictionary<string, string>> merged)
    {
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "zones"))
                try
                {
                    using var doc = ContentPacks.ParseFile(file);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    foreach (var zone in doc.RootElement.EnumerateArray()) AddTexts(zone, "label", "labels", merged);
                }
                catch (Exception e) { log.Error($"[VisitAPI] {pack.Name}/zones/{Path.GetFileName(file)} 读不动，对话点提示语的译文跳过"
                    + $" / {pack.Name}/zones/{Path.GetFileName(file)} can't be read, so the translations of dialogue point prompts are skipped: {e.Message}"); }
    }

    /// 一条数据自己带着的字：keyField 是文案键，textsField 是「语言 → 文字」；没带的不登记。locales 里写了同名键的用 locales 的（先来的赢）
    static void AddTexts(JsonElement item, string keyField, string textsField, Dictionary<string, Dictionary<string, string>> merged)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty(keyField, out var label) || label.ValueKind != JsonValueKind.String
            || !item.TryGetProperty(textsField, out var labels) || labels.ValueKind != JsonValueKind.Object) return;
        var key = label.GetString()!;
        foreach (var p in labels.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String) continue;
            if (!merged.TryGetValue(p.Name, out var rows)) merged[p.Name] = rows = new Dictionary<string, string>(StringComparer.Ordinal);
            rows.TryAdd(key, p.Value.GetString()!);
        }
    }

    /// 内容包文案的补位：游戏语言没写这条的译文就用英文，英文也没写用中文（原文，一定有）。
    /// 任务名 / 描述 / 目标、日记、提示小窗、战局 NPC 提示语都走这条；不补的话客户端查不到键、原样显示一串 id。
    /// 对话台词不在这张表里，补位在 DialogueInjector。
    static Dictionary<string, string> Fallback(Dictionary<string, Dictionary<string, string>> merged)
    {
        var fallback = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var lang in new[] { "ch", "en" })   // 后写的赢：有英文就用英文压过中文
        {
            if (!merged.TryGetValue(lang, out var rows)) continue;
            foreach (var (k, v) in rows) fallback[k] = v;
        }
        return fallback;
    }

    /// 语言码 → (键 → 文本)。同一个键被两个包写了，点名、先来的赢。文件名不是游戏认识的语言码的提醒一句（照样合进来，只是哪门语言都用不上它）
    Dictionary<string, Dictionary<string, string>> Merge(IReadOnlyList<PackInfo> packs)
    {
        var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "locales"))
            {
                var code = Path.GetFileNameWithoutExtension(file);
                var label = $"{pack.Name}/{Path.GetFileName(file)}";
                CheckCode(code, label);
                var rows = Read(file, label);
                if (rows == null) continue;

                if (!merged.TryGetValue(code, out var target)) merged[code] = target = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in rows)
                {
                    var scoped = code + '\u0000' + k;
                    if (owner.TryGetValue(scoped, out var first)) { log.Error($"[VisitAPI] 文案键 {k}（{code}）在 {first} 和 {label} 里都有，用前者"
                        + $" / Text key {k} ({code}) is in both {first} and {label}; using the first"); continue; }
                    owner[scoped] = label;
                    target[k] = v;
                }
                // ⚠️ 目标下面那行小字原生的键是 `<条件id>_hint`；旧写法 `<条件id> desc` 客户端不认，补一个 _hint 别名。
                foreach (var (k, v) in rows)
                    if (k.Length == 29 && k.EndsWith(" desc", StringComparison.Ordinal))
                        target.TryAdd(k[..24] + "_hint", v);
            }
        return merged;
    }

    /// locales 的文件名要是游戏认识的语言码（不分大小写）；写成 zh / cn / zh-CN 这类的提醒一句、说该叫什么
    void CheckCode(string code, string label)
    {
        if (locales.Global.Keys.Any(k => string.Equals(k, code, StringComparison.OrdinalIgnoreCase))) return;
        log.Warning($"[VisitAPI] 文案文件 {label}：「{code}」不是游戏认识的语言码，这份文案哪门语言都用不上 —— "
            + $"文件名要用游戏的语言码（中文是 ch.json，英文是 en.json；全部：{string.Join(" ", locales.Global.Keys.OrderBy(k => k, StringComparer.Ordinal))}）"
            + $" / Text file {label}: “{code}” isn't a language code the game knows, so this text file is used for no language — name the file with the game's language code (Chinese is ch.json, English en.json; all of them: {string.Join(" ", locales.Global.Keys.OrderBy(k => k, StringComparer.Ordinal))})");
    }

    /// AI 队友的称呼：第一个写了 pack.json `escort.label`（`{ "语言码": "称呼" }`）的内容包，语言码 → 文本。没写这门语言的 Load 里退英文，都没写用框架默认的「队友」。
    Dictionary<string, string> EscortLabels(IReadOnlyList<PackInfo> packs)
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs)
        {
            var file = Path.Combine(pack.Folder, "pack.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = ContentPacks.ParseFile(file);
                if (!doc.RootElement.TryGetProperty("escort", out var e) || e.ValueKind != JsonValueKind.Object
                    || !e.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in label.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
                        labels[p.Name] = p.Value.GetString()!.Trim();
                if (labels.Count > 0) return labels;
            }
            catch (Exception ex) { log.Error($"[VisitAPI] {pack.Name}/pack.json 读不动，AI 队友的称呼用默认的 / {pack.Name}/pack.json can't be read, so AI teammates get the default label: {ex.Message}"); }
        }
        return labels;
    }

    /// 读一个 locales 文件；读不动返回 null。
    Dictionary<string, string>? Read(string file, string label)
    {
        try
        {
            return json.DeserializeFromFile<Dictionary<string, string>>(file);
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 文案文件 {label} 读不动，跳过 / Text file {label} can't be read; skipped: {e.Message}");
            return null;
        }
    }
}
