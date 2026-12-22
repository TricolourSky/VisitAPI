using System;
using System.Collections.Generic;
using System.Linq;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;

namespace VisitAPI.Server;

/// 给原版商人入口页加选项的对话（内容包里 IsStart: false 的，编译器的加话剧本 `addon`）：DialogueInjector 进表前调 Check、合格的进表后调 Attach。
/// 原生「嵌入任务对话」：入口页有一行占位（SwitchQuestDialog），客户端遍历任务簿，把顶层 dialogueId 指着这家商人对话的那组 0 号玩家行嵌到占位处
/// （DynamicTraderDialog.GenerateEmbeddedQuestDialogLines，和任务挂在哪个商人名下无关），所以每组加话造一条隐藏任务挂上。
/// ⚠️ 嵌进来的对话 0 号只要有一句 NPC 行成立，原生就 throw「Quest dialog must start with player lines」，这个商人整段入口对话都起不来。
[Injectable]
public class AddonDialogues(ISptLogger<AddonDialogues> log, TemplateTable templates, TradersTable traders, JsonUtil json)
{
    /// 合格的加话挂到哪：商人入口对话 id + 入口页（占位行所在状态）在起点表里的键
    public sealed record Link(MongoId Entry, MongoId Splitter);

    /// 造出来的隐藏任务要补成空串的文案键（PackLoader 和 QuestInjector.ExtraLocaleKeys 一起交给 LocaleInjector）
    public List<string> LocaleKeys { get; } = new();

    static readonly string[] TextKeys = ["name", "description", "note", "failMessageText", "successMessageText", "startedMessageText",
        "changeQuestMessageText", "whileAvailableMessageText", "acceptPlayerMessage", "declinePlayerMessage", "completePlayerMessage"];

    /// 进表前核一组加话：合格回挂到哪；不合格 Error 一条（哪个包哪个文件、对话 id、哪条不满足），回 null（这组不进表、不挂）
    public Link? Check(TraderDialogElement element, string label)
    {
        var link = EntryOf(element.MainTrader, out var why);
        var npc = OpeningNpcs(element);
        if (link != null && npc == null) return link;
        log.Error($"[VisitAPI] 内容包加话 {label} 的对话 {element.Id} 没挂上"
            + " —— 这组对话不进表，原版商人的对话照常"
            + $" / Add-on dialogue {element.Id} in {label} wasn't attached — this group stays out of the table, and the stock trader's dialogue works as usual: {string.Join("；", new[] { why, npc }.Where(s => s != null))}");
        return null;
    }

    /// 商人入口页的起点：商人在表里、有入口对话、对话在表里，再找占位行（Splitter）。每次开服现查、不写死（原版更新只会动这个键）
    Link? EntryOf(MongoId traderId, out string? why)
    {
        why = null;
        var name = Shared.TraderLabel(traders, traderId);
        var known = traders.TryGetValue(traderId, out var trader) && trader?.Base != null;
        var main = known ? trader!.Base!.MainDialogue : null;
        if (!known) why = $"商人 {name} 不在商人表里（加话要写原版商人的 id） / trader {name} isn't in the trader table (add-on dialogue must use a stock trader's id)";
        else if (main == null || !MongoId.IsValidMongoId(main))
            why = $"商人 {name} 没有入口对话（mainDialogue 是空的，原版的 Peacekeeper / Ref / Taran 就是这样，加不了话）"
                + $" / trader {name} has no entry dialogue (mainDialogue is empty; the stock Peacekeeper / Ref / Taran are like this, so no lines can be added)";
        else if (Dialogue(new MongoId(main)) is not { } entry) why = $"商人 {name} 的入口对话 {main} 不在对话表里 / the entry dialogue {main} of trader {name} isn't in the dialogue table";
        else return Splitter(entry, name, out why);
        return null;
    }

    /// 对话表里这个 id 的那组；没有回 null
    TraderDialogElement? Dialogue(MongoId id) =>
        (templates.Dialogue?.Elements ?? []).FirstOrDefault(e => e != null && e.Id == id);

    /// 入口对话里占位行（SwitchQuestDialog）所在的状态号 → 起点表里对应的键（回入口页就跳这个键）
    static Link? Splitter(TraderDialogElement entry, string name, out string? why)
    {
        why = null;
        var line = entry.Lines?.FirstOrDefault(l => l?.Actions?.Any(a => a?.Type == "SwitchQuestDialog") == true);
        var state = line == null ? null : StateOf(line, entry.MainVariable);
        if (line == null) why = $"商人 {name} 的入口页上没有嵌入任务对话的占位行（SwitchQuestDialog，原版电台就没有，加不了话）"
            + $" / trader {name}'s main page has no placeholder row for embedded quest dialogue (SwitchQuestDialog; the stock radio has none), so no lines can be added";
        else if (state == null) why = $"商人 {name} 入口页占位行的状态号认不出来（触发条件里没有「计步变量 == N」）"
            + $" / can't tell the state number of the placeholder row on trader {name}'s main page (its trigger has no “step variable == N”)";
        else
        {
            foreach (var (key, value) in entry.StartPoints ?? new Dictionary<MongoId, int>())
                if (value == state) return new Link(entry.Id, key);
            why = $"商人 {name} 的入口对话 {entry.Id} 起点表里没有 {state} 号（入口页占位行所在的状态），回不了入口页"
                + $" / the start-point table of trader {name}'s entry dialogue {entry.Id} has no state {state} (the state of the main-page placeholder row), so there's no way back to the main page";
        }
        return null;
    }

    /// 一行的状态号：触发条件里「计步变量 == N」的 N（几个子组取第一个）；没有回 null
    static int? StateOf(TraderDialogLine line, MongoId main) =>
        (line.Trigger?.Conditions ?? []).Where(g => g?.Conditions != null).SelectMany(g => g.Conditions)
            .OfType<TraderDialogVariableValueCondition>()
            .FirstOrDefault(c => c.VariableId == main && c.Operator == "==")?.Value;

    /// 0 号可能出现的 NPC 行（有回一句说明，没有回 null）。触发条件里没限制计步变量的也算；几个子组是「或」，任何一组可能在 0 号成立就算
    static string? OpeningNpcs(TraderDialogElement element)
    {
        var bad = (element.Lines ?? []).Where(l => l != null && string.Equals(l.DialogSide, "Npc", StringComparison.OrdinalIgnoreCase)
            && MayShowAtZero(l.Trigger, element.MainVariable)).Select(l => l.Id.ToString()).ToList();
        if (bad.Count == 0) return null;
        return $"0 号上有 {bad.Count} 句 NPC 台词可能出现（{string.Join(", ", bad.Take(3))}{(bad.Count > 3 ? " …" : "")}）—— 原版要求嵌进商人入口页的对话"
            + "第一步只能是玩家选项，挂上的话这个商人整个入口对话都打不开"
            + $" / {bad.Count} trader line(s) may show at state 0 ({string.Join(", ", bad.Take(3))}{(bad.Count > 3 ? " …" : "")}) — the stock game requires dialogue embedded in a trader's main page to start with player options only; attached as is, this trader's whole entry dialogue would fail to open";
    }

    /// 计步变量是 0 时这行可能出现：没有条件组、或任何一个子组可能成立
    static bool MayShowAtZero(TraderDialogTrigger? trigger, MongoId main) =>
        trigger?.Conditions is not { Count: > 0 } groups || groups.Any(g => GroupMayHold(g, main));

    /// 一个子组（里面全部 AND）在计步变量 = 0 时可能成立：只看限制计步变量的条件，别的条件当可能成立（宁可多拦）
    static bool GroupMayHold(TraderDialogConditionGroup? group, MongoId main) =>
        group?.Conditions is not { } conditions
        || conditions.OfType<TraderDialogVariableValueCondition>().Where(c => c.VariableId == main).All(c => HoldsAtZero(c.Operator, c.Value));

    /// 0 和 value 按 op 比；不认识的比较当成立
    static bool HoldsAtZero(string? op, int value) => op switch
    {
        "==" => value == 0, "!=" => value != 0, ">" => 0 > value, ">=" => 0 >= value, "<" => 0 < value, "<=" => 0 <= value,
        _ => true
    };

    /// 合格的加话进表后：回入口页那一跳指到入口页起点，造隐藏任务进任务表
    public void Attach(TraderDialogElement element, Link link, PackInfo pack)
    {
        PointBack(element, link);
        var id = new MongoId(Ids.Make("visitapi.addon.quest", element.Id.ToString()));
        if (templates.Quests.ContainsKey(id))
        {
            log.Error($"[VisitAPI] 内容包 {pack.Name} 的加话对话 {element.Id}：要挂的隐藏任务 {id} 和已有的任务撞号，没挂上（入口页上不会出现）"
                + $" / Content pack {pack.Name}, add-on dialogue {element.Id}: its hidden quest {id} clashes with an existing quest id; not attached (it won't show on the main page)");
            return;
        }
        if (HiddenQuest(id, element.Id) is not { } quest) return;
        templates.Quests[id] = quest;
        LocaleKeys.AddRange(TextKeys.Select(k => $"{id} {k}").Append(NeverCondition(element.Id)));
    }

    /// 这组对话里回本商人入口页的 SwitchDialog（编译器写的占位：dialogId = 商人 id）换成入口对话 + 起点键
    static void PointBack(TraderDialogElement element, Link link)
    {
        foreach (var line in element.Lines ?? [])
            foreach (var a in line?.Actions ?? [])
                if (a?.Type == "SwitchDialog" && a.DialogId is { } target && target == element.MainTrader)
                {
                    a.DialogId = link.Entry;
                    a.SplitterNodeId = link.Splitter;
                }
    }

    static string NeverCondition(MongoId dialogue) => Ids.Make("visitapi.addon.finish", dialogue.ToString());

    /// 挂加话的隐藏任务（字段照原版 692d64d1… 和编译器的章节启动器）：挂在 trader_player 名下（SPT 的 Traders.STORYLINE，原版章节、启动器、
    /// 隐藏任务都挂在它名下，一定在商人表里）、玩家看不见、没有开始条件、顶层 dialogueId 指着这组对话、没有奖励。
    /// ⚠️ SPT 发任务列表时把「隐藏 + 没有对话接它」的任务直接开成进行中（StoryProgressHelper.ResolveStorylineStatus），所以完成条件给一条
    /// 永远不满足的（读一个谁都不写的变量）、instantComplete 关着：留空的话客户端当场就算做完；失败条件留空
    Quest? HiddenQuest(MongoId id, MongoId dialogue)
    {
        var never = $$"""{"conditionType":"GlobalVariableValue","id":"{{NeverCondition(dialogue)}}","index":0,"dynamicLocale":false,"visibilityConditions":[],"parentId":"","globalQuestCounterId":"","target":"{{Ids.Make("visitapi.addon.never", dialogue.ToString())}}","value":1,"compareMethod":"==","showCounter":false}""";
        // 文案键照原版隐藏任务：任务上写「<id> 键」（whileAvailableMessageText 只在文案表里，任务上没有这一项）
        var texts = string.Join(", ", TextKeys.Where(k => k != "whileAvailableMessageText").Select(k => $"\"{k}\": \"{id} {k}\""));
        var text = $$"""
            {
              "_id": "{{id}}",
              {{texts}},
              "canShowNotificationsInGame": false, "traderId": "{{Traders.STORYLINE}}", "location": "any", "image": "", "icon": "", "type": "Completion",
              "isStoryQuest": false, "isKey": false, "restartable": false, "instantComplete": false, "secretQuest": false,
              "acceptanceAndFinishingSource": "eft", "status": 0, "side": "Pmc", "progressSource": "eft",
              "rankingModes": [], "gameModes": [], "arenaLocations": [], "inBufferZoneOnly": false,
              "notDisplayedQuest": true, "dialogueId": "{{dialogue}}",
              "notes": { "Started": null, "Success": null, "Fail": null }, "tierAccessory": 0,
              "conditions": { "AvailableForStart": [], "AvailableForFinish": [ {{never}} ], "Fail": [] },
              "rewards": { "Started": [], "Success": [], "Fail": [] }, "rewardsInfo": []
            }
            """;
        try { return json.Deserialize<Quest>(text) ?? throw new InvalidOperationException("造出来是空的 / came out empty"); }
        catch (Exception e) { log.Error($"[VisitAPI] 加话对话 {dialogue} 的隐藏任务造不出来，没挂上 / Couldn't build the hidden quest for add-on dialogue {dialogue}; not attached: {e.Message}"); return null; }
    }
}
