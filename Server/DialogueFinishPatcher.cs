using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 「由对话完成」的任务。编译器把对话里的 complete 任务分成两种，写进 finish\*.json：
/// { "variable": { "任务id": "变量id" }, "handIn": [ "任务id", … ] }。
/// variable 型（对话本身就是目标）：任务的 AvailableForFinish 换成一条 GlobalVariableValue(变量 >= 1) + instantComplete；对话那一步写变量，变量一写任务自己完成；条件 id 沿用原来第一条的（目标文案按条件 id 查）。
/// handIn 型（先做目标、再回来对话交任务）：目标原样保留，关掉 instantComplete（ChapterGate 也会跳过它），目标做完任务停在 AvailableForFinish，由对话里的 FinishQuest 去交。
/// 混合型（也写在 variable 里）：任务数据里已经有一条读这个变量的目标（真目标后面「去对话」的那一步），目标一条都不换，只开 instantComplete。
/// ⚠️ 两种不能混用：对 variable 型发 FinishQuest，客户端因任务还是 Started 直接拒（Conditional is not available for finish），那一行后面的动作全不执行，对话框关了人却卡住；
/// 反过来把 handIn 型换成变量，任务原本的目标就被吞了。
[Injectable]
public class DialogueFinishPatcher(ISptLogger<DialogueFinishPatcher> log, TemplateTable templates, JsonUtil json)
{
    readonly Dictionary<MongoId, MongoId> variableFinished = new();
    readonly HashSet<MongoId> handIn = new();

    /// variable 型：任务 → 变量。StoryState 撤离后补变量要用。
    public IReadOnlyDictionary<MongoId, MongoId> VariableFinished => variableFinished;
    /// handIn 型：这些任务不能补 instantComplete。
    public IReadOnlySet<MongoId> HandIn => handIn;

    /// 读所有包的 finish 文件
    public void Apply(IReadOnlyList<PackInfo> packs)
    {
        variableFinished.Clear();
        handIn.Clear();
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "finish"))
                ApplyFile(pack, file);
    }

    void ApplyFile(PackInfo pack, string file)
    {
        var label = $"{pack.Name}/{Path.GetFileName(file)}";
        JsonDocument doc;
        try { doc = ContentPacks.ParseFile(file); }
        catch (Exception e) { log.Error($"[VisitAPI] {label} 读不动，跳过 / {label} can't be read; skipped: {e.Message}"); return; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            root.TryGetProperty("variable", out var vars);
            root.TryGetProperty("handIn", out var hands);

            if (vars.ValueKind == JsonValueKind.Object)
                foreach (var p in vars.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) PatchVariable(p.Name, p.Value.GetString()!, label);

            if (hands.ValueKind == JsonValueKind.Array)
                foreach (var h in hands.EnumerateArray())
                    if (h.ValueKind == JsonValueKind.String) MarkHandIn(h.GetString()!, label);
        }
    }

    /// variable 型：把任务的完成条件换成读变量的那一条（已经是读变量的、或混合型，只开 instantComplete）
    void PatchVariable(string questId, string variableId, string label)
    {
        if (!TryQuest(questId, label, out var id, out var quest)) return;
        if (!MongoId.IsValidMongoId(variableId)) { log.Error($"[VisitAPI] {label}：任务 {questId} 的变量 id 不是 24 位十六进制，跳过"
            + $" / {label}: the variable id of quest {questId} isn't 24 hex digits; skipped"); return; }
        if (quest.Conditions == null) { log.Error($"[VisitAPI] {label}：任务 {questId} 没有 conditions 段，改不了 / {label}: quest {questId} has no conditions section, so it can't be changed"); return; }

        variableFinished[id] = new MongoId(variableId);

        // ⚠️ 目标里已经有读这个变量的条件：改过了，或是混合型；混合型往下走会把真目标吞掉
        if (quest.Conditions.AvailableForFinish?.Any(c => c?.ConditionType == "GlobalVariableValue" && c.Target?.Item == variableId) == true)
        {
            quest.InstantComplete = true;
            return;
        }

        var existing = quest.Conditions.AvailableForFinish?.FirstOrDefault(c => c != null);
        var condId = existing?.Id.ToString() ?? Ids.Make("visitapi.finish", questId);     // 没有原条件可沿用时造一个稳定的 id
        var count = quest.Conditions.AvailableForFinish?.Count ?? 0;
        if (count > 1)
            log.Warning($"[VisitAPI] {label}：任务 {questId} 原来有 {count} 条完成条件却被当成「对话即目标」，"
                + "只保留第一条的 id 和文案 —— 如果那些是真目标，编译器的分类错了"
                + $" / {label}: quest {questId} had {count} finish conditions but is treated as “dialogue is the objective”; only the first one's id and text are kept — if those are real objectives, the compiler classified it wrong");

        // 字段照抄原生 quests.json 里 GlobalVariableValue 条件的样子
        var cond = json.Deserialize<QuestCondition>($$"""
            {
              "id": "{{condId}}",
              "index": 0,
              "compareMethod": ">=",
              "dynamicLocale": false,
              "globalQuestCounterId": "",
              "visibilityConditions": [],
              "parentId": "",
              "target": "{{variableId}}",
              "value": 1,
              "conditionType": "GlobalVariableValue",
              "showCounter": false
            }
            """);
        if (cond == null) { log.Error($"[VisitAPI] {label}：任务 {questId} 的变量条件造不出来 / {label}: couldn't build the variable condition of quest {questId}"); return; }
        cond.QuestNoteId = existing?.QuestNoteId;     // 目标上的日记跟着这个目标 id 走
        quest.Conditions.AvailableForFinish = new List<QuestCondition> { cond };
        quest.InstantComplete = true;
    }

    /// handIn 型：保留原目标，关掉 instantComplete
    void MarkHandIn(string questId, string label)
    {
        if (!TryQuest(questId, label, out var id, out var quest)) return;
        handIn.Add(id);
        quest.InstantComplete = false;
    }

    /// 取任务；只认内容包里的任务，原版 / 别的模组的不碰
    bool TryQuest(string questId, string label, out MongoId id, out Quest quest)
    {
        id = default; quest = null!;
        if (!MongoId.IsValidMongoId(questId)) { log.Error($"[VisitAPI] {label}：{questId} 不是 24 位十六进制的任务 id，跳过 / {label}: {questId} isn't a 24-hex-digit quest id; skipped"); return false; }
        id = new MongoId(questId);
        if (!templates.Quests.TryGetValue(id, out quest!))
        {
            log.Warning($"[VisitAPI] {label}：任务 {questId} 不在任务表里（对话 complete 了一个不存在的任务？），跳过"
                + $" / {label}: quest {questId} isn't in the quest table (does a dialogue complete a quest that doesn't exist?); skipped");
            return false;
        }
        if (QuestInjector.PackQuestIds.Contains(id)) return true;
        log.Warning($"[VisitAPI] {label}：任务 {questId} 不是内容包里的任务（原版 / 别的模组的），对话完成不改它的目标和 instantComplete，跳过"
            + $" / {label}: quest {questId} isn't from a content pack (stock / another mod's), so finishing it in dialogue doesn't change its objectives or instantComplete; skipped");
        return false;
    }
}
