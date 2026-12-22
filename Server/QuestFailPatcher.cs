using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 「让任务失败」（对话 setstatus X=Fail、触发点 -> fail X）。编译器写 fail\*.json：{ "任务id": "失败变量id" }。
/// 这里给任务的 conditions.Fail 追加一条 GlobalVariableValue(变量 >= 1)（不替换：章节隐藏任务原来就有失败条件）。
/// 对话 / 触发点把变量写成 1 后，客户端自己判中失败条件、自己报服务端（SPT 的 FailStoryQuest：The client evaluates fail conditions itself），原版「门票」章就这么写。
/// 排在 PackLoader 后面（PostLoad + 1，SPT 按 typePriority 先后调 IOnLoad）：任务要先进表。已有同一个变量的失败条件就不再加。
[Injectable(typePriority: OnLoadOrder.PostLoad + 1)]
public class QuestFailPatcher(ISptLogger<QuestFailPatcher> log, TemplateTable templates, JsonUtil json) : IOnLoad
{
    /// ⚠️ 整个包一层 try：SPT 逐个 await IOnLoad、不接异常，这里抛出去整个服务端起不来（同 PackLoader.Step）
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var pack in ContentPacks.All(log))
                foreach (var file in ContentPacks.DataFiles(pack, "fail"))
                    ApplyFile(pack, file);
        }
        catch (Exception e) { log.Error($"[VisitAPI] 补读变量的失败条件出错，后面的没补 / Adding variable-based fail conditions failed; the rest weren't added: {e}"); }
        return Task.CompletedTask;
    }

    /// 读一份 fail 文件；坏了只跳这一份
    void ApplyFile(PackInfo pack, string file)
    {
        var label = $"{pack.Name}/{Path.GetFileName(file)}";
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { log.Error($"[VisitAPI] fail {label} 最外层不是对象，跳过 / fail {label}: the top level isn't an object; skipped"); return; }
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) Patch(p.Name, p.Value.GetString()!, label);
        }
        catch (Exception e) { log.Error($"[VisitAPI] fail {label} 读不动，跳过 / fail {label} can't be read; skipped: {e.Message}"); }
    }

    /// 给内容包里的这条任务加失败条件；只给包里的任务加，原版 / 别的模组的不碰
    void Patch(string questId, string variableId, string label)
    {
        if (!MongoId.IsValidMongoId(questId) || !MongoId.IsValidMongoId(variableId)) { log.Error($"[VisitAPI] {label}：{questId} / {variableId} 不是 24 位 id，跳过"
            + $" / {label}: {questId} / {variableId} isn't a 24-character id; skipped"); return; }
        if (!templates.Quests.TryGetValue(new MongoId(questId), out var quest) || quest.Conditions == null)
        {
            log.Warning($"[VisitAPI] {label}：任务 {questId} 不在任务表里（或没有 conditions），失败条件加不上"
                + $" / {label}: quest {questId} isn't in the quest table (or has no conditions), so the fail condition can't be added");
            return;
        }
        if (!QuestInjector.PackQuestIds.Contains(new MongoId(questId)))
        {
            log.Warning($"[VisitAPI] {label}：任务 {questId} 不是内容包里的任务（原版 / 别的模组的），不给它加失败条件，跳过"
                + $" / {label}: quest {questId} isn't from a content pack (stock / another mod's), so no fail condition is added to it; skipped");
            return;
        }
        quest.Conditions.Fail ??=new List<QuestCondition>();
        if (quest.Conditions.Fail.Any(c => c?.ConditionType == "GlobalVariableValue" && c.Target?.Item == variableId)) return;

        // 字段照抄原版样本（quests.json 里 67bc801c… 的那条失败条件）；条件 id 用稳定哈希，每次开服一样
        var cond = json.Deserialize<QuestCondition>($$"""
            {
              "id": "{{Ids.Make("visitapi.fail", questId)}}",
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
        if (cond == null) { log.Error($"[VisitAPI] {label}：任务 {questId} 的失败条件造不出来 / {label}: couldn't build the fail condition of quest {questId}"); return; }
        quest.Conditions.Fail.Add(cond);
    }
}
