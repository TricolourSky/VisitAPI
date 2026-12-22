using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Image;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 把内容包的 `quests\*.json` 灌进原生任务表，把 `visitapi.*` 扩展字段翻成原生字段，补原生必填字段，
/// 摘掉客户端读不了的 `notes` 键和 `conditions` 桶，横幅 / 章节 LOGO 换成包里那张图的带包名网址。一个任务文件 = 一章。
[Injectable]
public class QuestInjector(ISptLogger<QuestInjector> log, TemplateTable templates, TradersTable traders, JsonUtil json, ImageRouterService routes)
{
    /// `notes` 的键只能是任务状态。多出来的一律丢掉并报出来。
    static readonly HashSet<string> StatusKeys =
        new(Enum.GetNames<QuestStatusEnum>(), StringComparer.OrdinalIgnoreCase);

    /// 一个任务文件注入的结果（按文件分组，因为日记挂在章节上、章节按文件声明）。
    public record InjectedFile(string Label, List<MongoId> Quests)
    {
        /// 本文件里标了 `visitapi.chapter` 的那条任务。
        /// ⚠️ 不能拿 `isStoryQuest` 当章节判据：原版大量任务都是 true，章节身份来自 `mainQuestNotes.chapterId`。
        public MongoId? Chapter { get; set; }
    }

    public List<InjectedFile> Files { get; } = new();

    /// 注入过的全部任务 id（撞号检查之类用）。
    public IEnumerable<MongoId> Injected => Files.SelectMany(f => f.Quests);

    /// 内容包注入的全部任务 id（Load 做完时填）。静态：QuestFailPatcher / DialogueFinishPatcher 靠它只改包里的任务，它们拿不到实例的 Files。
    internal static readonly HashSet<MongoId> PackQuestIds = new();

    /// `visitapi.anyOf`（二选一）任务 → 为它合成的隐藏任务，见 MakeEitherOr。
    public record EitherOr(MongoId Hidden);
    public IReadOnlyDictionary<MongoId, EitherOr> EitherOrs => eitherOrs;
    readonly Dictionary<MongoId, EitherOr> eitherOrs = new();

    /// 合成出来的隐藏任务要的文案键（原生隐藏任务的文案全是空串），LocaleInjector 给每种语言补上。
    public List<string> ExtraLocaleKeys { get; } = new();

    /// `notes` 里 `cond:<目标id>`（目标打勾就解锁的日记）：任务 → 目标 id → 日记 id。摘下来交给 NotesInjector 翻成原生写法。
    public Dictionary<MongoId, Dictionary<string, string>> ConditionNotes { get; } = new();

    /// 要整个文件扫完才知道章节顺序，所以 anyOf 先记下来、文件扫完再合成
    readonly List<(MongoId Id, Quest Quest, List<string> AnyOf, InjectedFile Group, string Label)> pendingEitherOr = new();

    /// 这个文件里摘了 Started / Success 桶的任务（和桶里原有几个条件），文件读完汇成一条警告
    readonly List<(MongoId Id, int Conditions)> bucketsDropped = new();

    /// 这个文件里商人不在商人表里的任务，文件读完按商人汇成警告
    readonly List<(MongoId Quest, MongoId Trader)> traderMissing = new();

    /// 聊天邀请没选对话、先占了位的任务 id，对话进表后由 LinkInviteDialogues 换成发信商人的入口对话
    readonly HashSet<string> inviteDialoguePending = new();

    /// 这个文件里占了位的任务 id：任务真进了表（没撞号、没出错）才转进 inviteDialoguePending，免得改到原版 / 别的文件的同号任务
    readonly HashSet<string> invitePlaceholders = new(StringComparer.OrdinalIgnoreCase);

    /// 读这个文件时关掉的聊天邀请（为什么关），文件读完报出来
    readonly List<string> inviteNotes = new();

    /// 正在读的任务文件所在的包（横幅 / LOGO 在这个包里找）
    PackInfo? current;

    /// 读所有内容包的任务文件进原生任务表。
    public void Load(IReadOnlyList<PackInfo> packs)
    {
        ClearAll();
        var owner = new Dictionary<MongoId, string>();

        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "quests"))
                LoadFile(pack, file, owner);

        PackQuestIds.Clear();
        PackQuestIds.UnionWith(Injected);
    }

    /// 读之前把上一次读的结果全清掉
    void ClearAll()
    {
        Files.Clear();
        eitherOrs.Clear();
        ExtraLocaleKeys.Clear();
        ConditionNotes.Clear();
        pendingEitherOr.Clear();
        bucketsDropped.Clear();
        traderMissing.Clear();
        inviteDialoguePending.Clear();
        invitePlaceholders.Clear();
        inviteNotes.Clear();
    }

    /// 读一个任务文件；坏文件整个跳过、坏任务只跳那一条。
    int LoadFile(PackInfo pack, string file, Dictionary<MongoId, string> owner)
    {
        var label = $"{pack.Name}/{Path.GetFileName(file)}";
        current = pack;
        Dictionary<MongoId, Quest>? parsed;
        try
        {
            parsed = json.Deserialize<Dictionary<MongoId, Quest>>(WithRequired(file));
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 任务文件 {label} 读不动，整个文件跳过 / Quest file {label} can't be read; the whole file is skipped: {e.Message}");
            return 0;
        }
        foreach (var note in inviteNotes) log.Warning($"[VisitAPI] {label}：{note}");
        if (parsed == null) { log.Error($"[VisitAPI] 任务文件 {label} 解析出来是空的，跳过 / Quest file {label} parsed as empty; skipped"); return 0; }

        var group = new InjectedFile(label, new List<MongoId>());
        foreach (var (id, quest) in parsed) AddQuest(id, quest, label, group, owner);
        ReportDroppedBuckets(label);
        ReportMissingTraders(label);

        // 二选一要等整个文件读完才能合成；一条合成出错只跳这一条
        foreach (var p in pendingEitherOr)
        {
            try { MakeEitherOr(p.Id, p.Quest, p.AnyOf, p.Group, p.Label); }
            catch (Exception e) { log.Error($"[VisitAPI] 任务 {p.Id} ({p.Label}) 的二选一合成出错，没生成 / Building the either-or of quest {p.Id} ({p.Label}) failed; not created: {e.Message}"); }
        }
        pendingEitherOr.Clear();

        if (group.Quests.Count > 0) Files.Add(group);
        return group.Quests.Count;
    }

    /// 返回任务文件原文，每条任务补上 progressSource（eft）/ rankingModes / gameModes / arenaLocations（空数组）。
    /// ⚠️ 这四个是 SPT 必填字段，编辑器写出来的任务没有，缺一个 SPT 就读不进整个文件。任务自己写了的不动，盘上的文件不改。聊天邀请同样补齐（FillMail）。
    string WithRequired(string file)
    {
        inviteNotes.Clear();
        invitePlaceholders.Clear();
        var text = System.IO.File.ReadAllText(file);
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(text, null, ContentPacks.Lenient);
            foreach (var (id, q) in root as System.Text.Json.Nodes.JsonObject ?? new())
            {
                if (q is not System.Text.Json.Nodes.JsonObject quest) continue;
                quest["progressSource"] ??= "eft";
                quest["rankingModes"] ??= new System.Text.Json.Nodes.JsonArray();
                quest["gameModes"] ??= new System.Text.Json.Nodes.JsonArray();
                quest["arenaLocations"] ??= new System.Text.Json.Nodes.JsonArray();
                FillMail(quest, id);
            }
            return root?.ToJsonString() ?? "null";
        }
        // 补不了（同一个键写了两遍之类）就照原文交给 SPT 读，报错由它说
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return text; }
    }

    /// 补齐聊天邀请 `mailSettings`。⚠️ SPT 的 QuestMailSettings 六项全是必填（三项是 24 位 id），缺一项整个任务文件读不进去。
    /// 发信商人缺了依次用对话商人、任务商人；入口 InLobby；正文键「任务id whileAvailableMessageText」；对话 id 先占位，对话进表后由 LinkInviteDialogues 换。
    /// 没选发信商人、或开了「自动接」的邀请关掉 —— 判法要和编辑器信封页、编译器 QuestKinds.HasChatInvite、客户端 TimedTasks 一致。
    void FillMail(System.Text.Json.Nodes.JsonObject quest, string id)
    {
        if (quest["mailSettings"] is not System.Text.Json.Nodes.JsonObject ms) return;
        var on = ms["isEnabled"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out bool b) && b;
        var picked = Hex24(ms["fromTraderId"]);
        var from = picked ?? Hex24(ms["dialogueTraderId"]) ?? Hex24(quest["traderId"]) ?? id;
        ms["fromTraderId"] = from;
        if (Hex24(ms["dialogueTraderId"]) == null) ms["dialogueTraderId"] = from;
        if (string.IsNullOrEmpty(Text(ms["entryPoint"]))) ms["entryPoint"] = "InLobby";
        if (string.IsNullOrEmpty(Text(ms["whileAvailableMessageText"]))) ms["whileAvailableMessageText"] = $"{id} whileAvailableMessageText";
        if (Hex24(ms["dialogueId"]) == null)
        {
            ms["dialogueId"] = id;
            invitePlaceholders.Add(id);
        }
        var auto = quest["visitapi"] is System.Text.Json.Nodes.JsonObject vx && vx["autoStart"] is System.Text.Json.Nodes.JsonValue a
            && a.TryGetValue(out bool ab) && ab;
        if (on && picked == null) inviteNotes.Add($"任务 {id} 开了聊天邀请但没选发信商人：这封信不寄（编辑器信封页上它也是压暗的），选了发信商人才寄"
            + $" / Quest {id} has its chat invite on but no sender trader picked: this mail isn't sent (it's dimmed on the editor's envelope page too); it's sent once a sender trader is picked");
        else if (on && auto) inviteNotes.Add($"任务 {id} 开了聊天邀请又开了「可接时自动接下」：自动接的任务不寄信，邀请关掉（要邀请就把自动接关了）"
            + $" / Quest {id} has its chat invite on and also “accept automatically when available”: auto-accepted quests send no mail, so the invite is turned off (to keep the invite, turn auto-accept off)");
        ms["isEnabled"] = on && picked != null && !auto;
    }

    static string? Text(System.Text.Json.Nodes.JsonNode? n) =>
        n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? s) ? s : null;

    static string? Hex24(System.Text.Json.Nodes.JsonNode? n) => Text(n) is { } s && MongoId.IsValidMongoId(s) ? s : null;

    /// 对话进表后，把 FillMail 占位的邀请对话 id 换成发信商人的入口对话（mainDialogue）；商人没有入口对话的照占位留着（邀请开着就报一句）。
    public void LinkInviteDialogues()
    {
        foreach (var id in inviteDialoguePending)
        {
            if (!MongoId.IsValidMongoId(id) || !templates.Quests.TryGetValue(new MongoId(id), out var quest) || quest?.MailSettings is not { } ms) continue;
            var main = traders.TryGetValue(ms.DialogueTraderId, out var trader) ? trader?.Base?.MainDialogue : null;
            if (!string.IsNullOrEmpty(main) && MongoId.IsValidMongoId(main)) { ms.DialogueId = new MongoId(main); continue; }
            if (ms.IsEnabled)
                log.Warning($"[VisitAPI] 任务 {id} 的聊天邀请：商人 {ms.DialogueTraderId} 没有入口对话，对话 id 先用占位（插件的访问 / 回复不看它）"
                    + $" / Chat invite of quest {id}: trader {ms.DialogueTraderId} has no entry dialogue, so the dialogue id stays a placeholder (the plugin's Visit / Reply don't look at it)");
        }
        inviteDialoguePending.Clear();
    }

    /// 一条任务进表。⚠️ 坏一条只跳这一条并报「包 / 文件 / id」，不能抛（IOnLoad 抛异常整个服务端起不来）；和原版任务撞号的报错跳过，不顶掉原版。
    void AddQuest(MongoId id, Quest? quest, string label, InjectedFile group, Dictionary<MongoId, string> owner)
    {
        if (owner.TryGetValue(id, out var first)) { log.Error($"[VisitAPI] 任务 {id} 在 {first} 和 {label} 里都有，用前者 / Quest {id} is in both {first} and {label}; using the first"); return; }
        if (templates.Quests.ContainsKey(id))
        {
            log.Error($"[VisitAPI] 任务 {id}（{label}）和原版任务撞号了，跳过 —— 原版任务不能顶掉，换一个 id 重新编译"
                + $" / Quest {id} ({label}) clashes with a stock quest id; skipped — stock quests can't be replaced; change the id and build again");
            return;
        }
        if (quest == null) { log.Error($"[VisitAPI] 任务 {id}（{label}）是空的（null），跳过 / Quest {id} ({label}) is empty (null); skipped"); return; }
        try
        {
            Normalize(id, quest, label, group);
            owner[id] = label;
            templates.Quests[id] = quest;
            group.Quests.Add(id);
            if (invitePlaceholders.Contains(id.ToString())) inviteDialoguePending.Add(id.ToString());
        }
        catch (Exception e)
        {
            pendingEitherOr.RemoveAll(p => p.Id == id);     // 没进表的任务别再给它合成二选一
            log.Error($"[VisitAPI] 任务 {id}（{label}）处理出错，这一条跳过 / Processing quest {id} ({label}) failed; this one is skipped: {e.Message}");
        }
    }

    /// 任务的商人不在商人表里：SPT 下发任务列表时直接跳过它（只打一行 Debug），任务静默消失。按商人汇成警告。
    void ReportMissingTraders(string label)
    {
        foreach (var g in traderMissing.GroupBy(m => m.Trader))
            log.Warning($"[VisitAPI] 任务文件 {label}：{g.Count()} 条任务的商人 {(g.Key.IsEmpty ? "（没写 traderId）" : g.Key.ToString())} 不在商人表里"
                + $"（{string.Join(", ", g.Take(3).Select(m => m.Quest))}{(g.Count() > 3 ? " …" : "")}）—— SPT 不会把这些任务发给客户端；"
                + "那个商人的模组没装，或者它登记得比 VisitAPI 晚"
                + $" / Quest file {label}: the trader {(g.Key.IsEmpty ? "(no traderId)" : g.Key.ToString())} of {g.Count()} quest(s) isn't in the trader table ({string.Join(", ", g.Take(3).Select(m => m.Quest))}{(g.Count() > 3 ? " …" : "")}) — SPT won't send these quests to the client; that trader's mod isn't installed, or it registers later than VisitAPI");
        traderMissing.Clear();
    }

    /// 一条任务进表前的全部修补。
    void Normalize(MongoId id, Quest quest, string label, InjectedFile group)
    {
        FillRequired(id, quest, label);
        ApplyVisitApiExtensions(id, quest, label, group);
        StripNonStatusNotes(id, quest, label);
        FillNotes(quest);
        MailItemRewards(quest);
        if (DropClientOnlyBuckets(quest) is { } dropped) bucketsDropped.Add((id, dropped));
        quest.Image = PackImage(id, quest.Image, PackAssets.Kind.Banner, "横幅", "banner", label)!;
        quest.Icon = PackImage(id, quest.Icon, PackAssets.Kind.Icon, "LOGO", "icon", label);
    }

    /// 横幅 / LOGO 的地址（原生写法：这一类的网址前缀 + 图名）：这个包里有这张图就换成带包名的网址；没有就不动，原版也没有这张（不是原版图）的报一句。空的不管
    string? PackImage(MongoId id, string? url, PackAssets.Kind kind, string what, string whatEn, string label)
    {
        var route = PackAssets.Prefix(kind);
        if (string.IsNullOrEmpty(url) || current == null || !url.StartsWith(route, StringComparison.OrdinalIgnoreCase)) return url;
        if (PackAssets.Find(current, kind, Uri.UnescapeDataString(url[route.Length..])) is { } asset) return asset.Url;
        if (!routes.ExistsByKey(Shared.RouteKey(url)))
            log.Warning($"[VisitAPI] 任务 {id}（{label}）的{what} {url} 在包 {current.Name} 里找不到，游戏里没图"
                + $" / The {whatEn} {url} of quest {id} ({label}) isn't in pack {current.Name}, so there's no picture in game");
        return url;
    }

    /// 摘掉 `conditions` 里的 Started / Success 桶，返回桶里原有几个条件，没有这两个桶返回 null。
    /// ⚠️ 必须摘：原版任务没有这两个桶，客户端状态机「下一个状态有条件桶且全满足（空桶算满足）就自己推过去」，
    /// 带 Started 桶的任务一变可接就在客户端本地成了进行中（不发接任务、服务端档案里没有），带 Success 桶的一到可交就本地直接成功。
    static int? DropClientOnlyBuckets(Quest quest)
    {
        var c = quest.Conditions;
        if (c == null || (c.Started == null && c.Success == null)) return null;
        var had = (c.Started?.Count ?? 0) + (c.Success?.Count ?? 0);
        c.Started = null;      // 序列化时 null 不写（JsonUtil: WhenWritingNull），客户端就看不到这个桶
        c.Success = null;
        return had;
    }

    /// 一个文件里摘了桶的任务汇成一条警告，免得每条任务一行刷屏
    void ReportDroppedBuckets(string label)
    {
        if (bucketsDropped.Count == 0) return;
        var conditions = bucketsDropped.Sum(d => d.Conditions);
        log.Warning($"[VisitAPI] 任务文件 {label}：{bucketsDropped.Count} 条任务的 conditions 里有原版没有的 Started / Success 桶，已摘掉"
            + (conditions > 0 ? $"（桶里共 {conditions} 个条件，一并作废）" : "")
            + $"（{string.Join(", ", bucketsDropped.Take(3).Select(d => d.Id))}{(bucketsDropped.Count > 3 ? " …" : "")}）—— "
            + "留着的话 1.3 客户端会自己把可接的任务开成进行中、到可交又自己再交一次，服务端档案里却没有"
            + $" / Quest file {label}: {bucketsDropped.Count} quest(s) had Started / Success buckets in conditions, which the stock game doesn't have; removed{(conditions > 0 ? $" ({conditions} condition(s) in them, dropped too)" : "")} ({string.Join(", ", bucketsDropped.Take(3).Select(d => d.Id))}{(bucketsDropped.Count > 3 ? " …" : "")}) — left in, the 1.3 client would start available quests on its own and hand them in again once ready, while the server profile knows nothing of it");
        bucketsDropped.Clear();
    }

    /// 物品奖励没写 `isDeliverByMail` 的补 true（走邮件）；包里写了的照写的来。
    /// ⚠️ 不补的话客户端当「当场给」，局内交任务奖励会进背包、服务端又寄一封带附件的信，奖励双份。
    static void MailItemRewards(Quest quest)
    {
        foreach (var (_, rewards) in quest.Rewards ?? new Dictionary<string, List<Reward>>())
            foreach (var r in rewards ?? [])
                if (r?.Type == RewardType.Item && r.IsDeliverByMail == null) r.IsDeliverByMail = true;
    }

    /// 补奖励的 Started / Success / Fail 三个桶（缺哪个补哪个并警告），顺手记下商人不在商人表里的任务。
    /// ⚠️ 缺桶 SPT 会抛（发奖励直接 `quest.Rewards[状态]`，接 / 交 / 失败当场失败）；整个 rewards 没写则下发任务列表时空引用，所有任务都拉不到。
    void FillRequired(MongoId id, Quest quest, string label)
    {
        quest.Rewards ??= new Dictionary<string, List<Reward>>();
        var added = new List<string>();
        foreach (var b in new[] { "Started", "Success", "Fail" })
            if (!quest.Rewards.TryGetValue(b, out var list) || list == null) { quest.Rewards[b] = new List<Reward>(); added.Add(b); }
        if (added.Count > 0)
            log.Warning($"[VisitAPI] 任务 {id}（{label}）的 rewards 缺 {string.Join(" / ", added)} 桶，已补成空的（缺桶的话 SPT 发奖励 / 下发任务列表会出错）"
                + $" / The rewards of quest {id} ({label}) lack the {string.Join(" / ", added)} bucket(s); added them empty (missing buckets make SPT fail when giving rewards / sending the quest list)");
        if (!traders.ContainsKey(quest.TraderId)) traderMissing.Add((id, quest.TraderId));
    }

    /// 任务的 `visitapi` 扩展段 → 原生字段，认 chapter（章节）/ icon（章节 LOGO）/ unlockTraderOnReady + unlockTrader（交任务解锁商人）/ anyOf（目标 id 数组，二选一）；
    /// 其它键留在 ExtensionData 里不动。
    void ApplyVisitApiExtensions(MongoId id, Quest quest, string label, InjectedFile group)
    {
        if (Shared.Visit(quest) is not { } v) return;

        if (v.TryGetProperty("chapter", out var ch) && ch.ValueKind == JsonValueKind.True)
        {
            MakeChapter(quest);
            if (group.Chapter == null) group.Chapter = id;
            else log.Error($"[VisitAPI] {label} 里有不止一条标了 chapter 的任务（{group.Chapter} 和 {id}），"
                + $"用前者 —— 一个任务文件只能是一章 / {label} has more than one quest marked chapter ({group.Chapter} and {id}); using the first — one quest file can only be one chapter");
        }

        if (v.TryGetProperty("icon", out var icon) && icon.ValueKind == JsonValueKind.String)
            quest.Icon = icon.GetString();

        if (v.TryGetProperty("unlockTraderOnReady", out var unlock) && unlock.ValueKind == JsonValueKind.True)
            AddTraderUnlock(id, quest, v, label);

        if (v.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
        {
            var ids = anyOf.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            if (ids.Count >= 2) pendingEitherOr.Add((id, quest, ids, group, label));
            else log.Warning($"[VisitAPI] 任务 {id} ({label}) 的 anyOf 不足两条，当普通任务处理 / The anyOf of quest {id} ({label}) has fewer than two entries; treated as a normal quest");
        }
        else if (v.TryGetProperty("anyOf", out var other) && other.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            log.Warning($"[VisitAPI] 任务 {id} ({label}) 的 anyOf 不是目标 id 的数组（4.1 的 anyOf: true 5.0 不认），当普通任务处理（所有目标都要完成）"
                + $" / The anyOf of quest {id} ({label}) isn't an array of objective ids (5.0 doesn't take 4.1's anyOf: true); treated as a normal quest (all objectives must be done)");
    }

    /// `visitapi.anyOf`（列出的目标任一完成即可）→ 原生写法（照原版「塔科夫之旅」的二选一）：
    /// 合成一条隐藏任务（notDisplayedQuest，备选条件放它的 Fail 里，Fail 天然是「任一触发」，AvailableForFinish 放永不满足的占位条件）；
    /// 主任务第一个备选换成 Quest 条件（隐藏任务到 Fail = 状态 5 即完成，文案键沿用原条件 id）；其余备选留在主任务里当进度条（isNecessary false、parentId 指向主条件）。
    /// 不这么做的话，可选备选打了勾，主目标也不会勾。
    void MakeEitherOr(MongoId taskId, Quest task, List<string> altIds, InjectedFile group, string label)
    {
        var aff = task.Conditions?.AvailableForFinish;
        if (aff == null) { log.Error($"[VisitAPI] 任务 {taskId} ({label}) 没有 AvailableForFinish，二选一没生成 / Quest {taskId} ({label}) has no AvailableForFinish, so the either-or wasn't created"); return; }
        var alts = altIds.Select(a => aff.FirstOrDefault(c => c != null && c.Id.ToString() == a)).ToList();
        if (alts.Any(c => c == null)) { log.Error($"[VisitAPI] 任务 {taskId} ({label}) 的 anyOf 里有条件不在 AvailableForFinish 里，二选一没生成"
            + $" / The anyOf of quest {taskId} ({label}) has conditions that aren't in AvailableForFinish, so the either-or wasn't created"); return; }

        var main = alts[0]!;
        var hiddenId = new MongoId(Ids.Make("visitapi.anyof", taskId.ToString()));
        var prev = PreviousTask(group, taskId);

        var hidden = BuildHidden(taskId, task, hiddenId, prev, alts, label);
        if (hidden == null) return;
        var replacement = BuildMainCondition(taskId, main, hiddenId, label);
        if (replacement == null) return;
        aff[aff.IndexOf(main)] = replacement;

        // 其余备选只当进度条
        foreach (var alt in alts.Skip(1))
        {
            alt!.IsNecessary = false;
            alt.ParentId = main.Id.ToString();
        }

        RegisterEitherOr(taskId, hiddenId, hidden, alts, group);
    }

    /// 隐藏任务什么时候开始：上一个章节任务完成时（原生同款）；没有上一个就跟着主任务开始
    static string StartCondition(MongoId taskId, MongoId? prev) =>
        prev != null
            ? $$"""{"conditionType":"Quest","id":"{{Ids.Make("visitapi.anyof.start", taskId.ToString())}}","index":0,"dynamicLocale":false,"visibilityConditions":[],"parentId":"","globalQuestCounterId":"","target":"{{prev}}","status":[4],"availableAfter":0,"dispersion":0,"isFinisher":false}"""
            : $$"""{"conditionType":"Quest","id":"{{Ids.Make("visitapi.anyof.start", taskId.ToString())}}","index":0,"dynamicLocale":false,"visibilityConditions":[],"parentId":"","globalQuestCounterId":"","target":"{{taskId}}","status":[2,3],"availableAfter":0,"dispersion":0,"isFinisher":false}""";

    /// 备选条件复制进隐藏任务的 Fail：换 id、不必要、不挂父条件、没有可见条件
    List<string> FailConditions(List<QuestCondition?> alts)
    {
        var fails = new List<string>();
        for (var i = 0; i < alts.Count; i++)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json.Serialize(alts[i]!, false)!)!.AsObject();
            node["id"] = Ids.Make("visitapi.anyof.fail", alts[i]!.Id.ToString());
            node["index"] = i;
            node["isNecessary"] = false;
            node["parentId"] = "";
            node["visibilityConditions"] = new System.Text.Json.Nodes.JsonArray();
            fails.Add(node.ToJsonString());
        }
        return fails;
    }

    /// 合成二选一的隐藏任务（字段照原版隐藏任务的样子）；造不出来记一行 Error、回 null。
    Quest? BuildHidden(MongoId taskId, Quest task, MongoId hiddenId, MongoId? prev, List<QuestCondition?> alts, string label)
    {
        var startCond = StartCondition(taskId, prev);
        var fails = FailConditions(alts);
        var neverVar = Ids.Make("visitapi.anyof.never", taskId.ToString());
        var hiddenJson = $$"""
            {
              "_id": "{{hiddenId}}",
              "name": "{{hiddenId}} name", "description": "{{hiddenId}} description", "note": "{{hiddenId}} note",
              "failMessageText": "{{hiddenId}} failMessageText", "successMessageText": "{{hiddenId}} successMessageText",
              "startedMessageText": "{{hiddenId}} startedMessageText", "changeQuestMessageText": "{{hiddenId}} changeQuestMessageText",
              "acceptPlayerMessage": "{{hiddenId}} acceptPlayerMessage", "declinePlayerMessage": "{{hiddenId}} declinePlayerMessage",
              "completePlayerMessage": "{{hiddenId}} completePlayerMessage",
              "canShowNotificationsInGame": false,
              "traderId": "{{task.TraderId}}",
              "location": "{{task.Location ?? "any"}}",
              "image": "",
              "type": "Completion",
              "isStoryQuest": false, "isKey": false, "restartable": false, "instantComplete": true, "secretQuest": false,
              "acceptanceAndFinishingSource": "eft", "status": 0, "side": "Pmc", "progressSource": "eft",
              "rankingModes": [], "gameModes": [], "arenaLocations": [], "inBufferZoneOnly": false,
              "notDisplayedQuest": true,
              "notes": { "Started": null, "Success": null, "Fail": null },
              "tierAccessory": 0,
              "conditions": {
                "AvailableForStart": [ {{startCond}} ],
                "AvailableForFinish": [ {"conditionType":"GlobalVariableValue","id":"{{Ids.Make("visitapi.anyof.finish", taskId.ToString())}}","index":0,"dynamicLocale":false,"visibilityConditions":[],"parentId":"","globalQuestCounterId":"","target":"{{neverVar}}","value":1,"compareMethod":"==","showCounter":false} ],
                "Fail": [ {{string.Join(",", fails)}} ],
                "Started": [], "Success": []
              },
              "rewards": { "Started": [], "Success": [], "Fail": [] }
            }
            """;
        Quest? hidden;
        try { hidden = json.Deserialize<Quest>(hiddenJson); }
        catch (Exception e) { log.Error($"[VisitAPI] 任务 {taskId} ({label}) 的二选一隐藏任务造不出来 / Couldn't build the either-or hidden quest of quest {taskId} ({label}): {e.Message}"); return null; }
        if (hidden == null) { log.Error($"[VisitAPI] 任务 {taskId} ({label}) 的二选一隐藏任务造出来是空的 / The either-or hidden quest of quest {taskId} ({label}) came out empty"); return null; }
        return hidden;
    }

    /// 主条件换成「隐藏任务 Fail 了」；id 不变，文案键就不变；目标上的日记（questNoteId）带过去。造不出来回 null。
    QuestCondition? BuildMainCondition(MongoId taskId, QuestCondition main, MongoId hiddenId, string label)
    {
        var visibility = main.VisibilityConditions != null ? json.Serialize(main.VisibilityConditions, false) : "[]";
        var mainJson = $$"""{"conditionType":"Quest","id":"{{main.Id}}","index":{{main.Index ?? 0}},"dynamicLocale":false,"visibilityConditions":{{visibility}},"parentId":"","globalQuestCounterId":"","target":"{{hiddenId}}","status":[5],"availableAfter":0,"dispersion":0,"isFinisher":false}""";
        try
        {
            var cond = json.Deserialize<QuestCondition>(mainJson);
            if (cond != null) cond.QuestNoteId = main.QuestNoteId;
            return cond;
        }
        catch (Exception e) { log.Error($"[VisitAPI] 任务 {taskId} ({label}) 的二选一主条件造不出来 / Couldn't build the either-or main condition of quest {taskId} ({label}): {e.Message}"); return null; }
    }

    /// 隐藏任务进表、记下这组二选一，再记下它要的文案键（原生隐藏任务的文案全是空串，LocaleInjector 给每种语言补上）
    void RegisterEitherOr(MongoId taskId, MongoId hiddenId, Quest hidden, List<QuestCondition?> alts, InjectedFile group)
    {
        templates.Quests[hiddenId] = hidden;
        group.Quests.Add(hiddenId);
        eitherOrs[taskId] = new EitherOr(hiddenId);
        foreach (var key in new[] { "name", "description", "note", "failMessageText", "successMessageText", "startedMessageText", "changeQuestMessageText", "acceptPlayerMessage", "declinePlayerMessage", "completePlayerMessage" })
            ExtraLocaleKeys.Add($"{hiddenId} {key}");
        for (var i = 0; i < alts.Count; i++) ExtraLocaleKeys.Add(Ids.Make("visitapi.anyof.fail", alts[i]!.Id.ToString()));
        ExtraLocaleKeys.Add(Ids.Make("visitapi.anyof.start", taskId.ToString()));
        ExtraLocaleKeys.Add(Ids.Make("visitapi.anyof.finish", taskId.ToString()));
    }

    /// 章节里排在这条任务前面的那条（章节的 AvailableForFinish 里的 Quest 条件按 index 排）；排第一 / 不在章节里回 null。
    /// ⚠️ 别写成 `? order[at - 1] : null`：MongoId 有「字符串 → id」的隐式转换，那个 null 会被转成空 id，隐藏任务的开始条件就指向空 id。
    MongoId? PreviousTask(InjectedFile group, MongoId taskId)
    {
        if (group.Chapter == null || !templates.Quests.TryGetValue(group.Chapter.Value, out var chapter)) return null;
        var order = (chapter.Conditions?.AvailableForFinish ?? [])
            .Where(c => c?.ConditionType == "Quest")
            .OrderBy(c => c!.Index ?? int.MaxValue)
            .Select(c => Shared.FirstTarget(c))
            .Where(t => t != null && MongoId.IsValidMongoId(t))
            .Select(t => new MongoId(t!))
            .ToList();
        var at = order.IndexOf(taskId);
        if (at <= 0) return null;
        return order[at - 1];
    }

    /// 把一条任务补成原版章节任务的样子。
    /// ⚠️ 原版章节任务一律 canShowNotificationsInGame + instantComplete 为 true、secretQuest 为 false：
    /// 通知关着章节开始没提示；instantComplete 关着子任务全做完章节也不会自动完成；secretQuest 会让任务开始前对客户端不可见。
    static void MakeChapter(Quest quest)
    {
        quest.IsStoryQuest = true;
        quest.CanShowNotificationsInGame = true;
        quest.InstantComplete = true;
        quest.SecretQuest = false;
    }

    /// 往 `rewards.Success` 补一条原生 `TraderUnlock`（`unlockTrader` 为 24 位 id 时解锁它，否则解锁任务商人）。
    void AddTraderUnlock(MongoId id, Quest quest, JsonElement visitapi, string label)
    {
        var target = visitapi.TryGetProperty("unlockTrader", out var t) && t.ValueKind == JsonValueKind.String
                     && t.GetString()?.Length == 24
            ? t.GetString()!
            : quest.TraderId.ToString();
        if (target.Length != 24) { log.Error($"[VisitAPI] 任务 {id} ({label}) 要解锁的商人 id 不是 24 位，跳过 / The trader id that quest {id} ({label}) unlocks isn't 24 characters; skipped"); return; }

        var success = quest.Rewards!["Success"];      // 三个桶 FillRequired 已经补齐
        if (success.Any(r => r?.Type == RewardType.TraderUnlock)) return;

        success.Add(new Reward
        {
            // 按「任务 id + 商人 id」算，保证每次开服 id 一样（别用 new MongoId()）
            Id = new MongoId(Ids.Make("visitapi.traderunlock", $"{id}/{target}")),
            Type = RewardType.TraderUnlock,
            Target = target,
            Index = success.Count,
            Unknown = false
        });
    }

    /// `notes` 补成原版的样子：Started / Success / Fail 三个键俱全（没日记的值是 null），已有的不动。
    /// ⚠️ 不能让 `Notes` 是 null：客户端拿到 null 日记表的任务，局里该自动开始时开不起来，停在可接。
    static void FillNotes(Quest quest)
    {
        quest.Notes ??= new Dictionary<string, object?>();
        foreach (var key in new[] { "Started", "Success", "Fail" })
            if (!quest.Notes.Keys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) quest.Notes[key] = null;
    }

    /// ⚠️ `notes` 的键只能是任务状态，别的客户端解析不了，会让 `/client/quest/list` 整个报错，一律摘掉。
    /// `cond:<目标id>`（目标打勾就解锁的日记）摘下来记进 ConditionNotes；其余认不出的报出来。
    void StripNonStatusNotes(MongoId id, Quest quest, string label)
    {
        if (quest.Notes == null || quest.Notes.Count == 0) return;
        var bad = quest.Notes.Keys.Where(k => !StatusKeys.Contains(k)).ToList();
        if (bad.Count == 0) return;
        var unknown = new List<string>();
        foreach (var k in bad)
        {
            var note = quest.Notes[k]?.ToString();
            if (k.StartsWith("cond:", StringComparison.Ordinal) && k.Length == 29 && MongoId.IsValidMongoId(k[5..])
                && note is { Length: 24 } && MongoId.IsValidMongoId(note))
                (ConditionNotes.TryGetValue(id, out var map) ? map : ConditionNotes[id] = new())[k[5..]] = note;
            else unknown.Add(k);
            quest.Notes.Remove(k);
        }
        if (unknown.Count == 0) return;
        log.Warning($"[VisitAPI] 任务 {id} ({label}) 的 notes 里有 {unknown.Count} 个认不出的键已清掉"
            + $"（{string.Join(", ", unknown.Take(3))}{(unknown.Count > 3 ? " …" : "")}）—— "
            + "客户端只认任务状态当键（4.1 的 cond:<目标id> 另外翻成原生写法），留着会让整个任务列表报错"
            + $" / {unknown.Count} unrecognized key(s) in the notes of quest {id} ({label}) were removed ({string.Join(", ", unknown.Take(3))}{(unknown.Count > 3 ? " …" : "")}) — the client only takes quest statuses as keys (4.1's cond:<objectiveId> is turned into the native form separately); left in, they'd make the whole quest list fail");
    }
}
