using System;
using System.Collections.Generic;
using System.Linq;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;

namespace VisitAPI.Server;

/// 章节数据的收尾处理：章节里的任务补 isStoryQuest / instantComplete，给章节本身和第一个任务加「启动器要 Success」前置。
/// 只改内容包里的任务：章节清单里点了原版 / 别的模组的任务，记一条警告、不动它。
/// ⚠️ 第一个任务的启动器前置生效、不能删：有任务前置时 SPT 走「前置满足」那条分支，对话里接取的第一个任务才回「可接」，没有就不出现。
/// 章节本身那条是空操作（SPT 对非原版章节不读条件，章节跟着第一个任务开），留着不碍事。
[Injectable]
public class ChapterGate(ISptLogger<ChapterGate> log, TemplateTable templates, JsonUtil json)
{
    /// 处理所有章节；handIn 是先做目标、再由对话交付的任务（DialogueFinishPatcher.HandIn），不补 instantComplete。
    public void Apply(IReadOnlyList<QuestInjector.InjectedFile> files, IReadOnlySet<MongoId> handIn)
    {
        var chapters = files.Where(f => f.Chapter != null).Select(f => f.Chapter!.Value).ToList();
        var allInjected = files.SelectMany(f => f.Quests).ToList();
        foreach (var chapter in chapters)
            GateChapter(chapter, allInjected, handIn);
        DemoteStrays(allInjected, chapters);
    }

    /// 不属于任何章节的任务去掉 isStoryQuest；章节本身、章节里的任务、章节启动器（FindStarter）不动。
    /// ⚠️ 客户端把 isStoryQuest 的任务建成 MainQuest 去找章节，找不到就每帧报错，在对话里接它时客户端的接任务也走不完（服务端接上了、客户端一直是「可接」）。
    /// 不属于章节的隐藏任务也存在，所以不能拿「隐藏」当启动器的判据。
    void DemoteStrays(List<MongoId> injected, List<MongoId> chapters)
    {
        var keep = new HashSet<MongoId>(chapters);
        foreach (var chapter in chapters)
        {
            foreach (var task in TasksOf(chapter)) keep.Add(task);
            if (FindStarter(chapter, injected) is { } starter) keep.Add(starter);
        }
        foreach (var id in injected)
        {
            if (keep.Contains(id) || !templates.Quests.TryGetValue(id, out var q) || q.IsStoryQuest != true) continue;
            q.IsStoryQuest = false;
        }
    }

    /// 处理一章：补 instantComplete / isStoryQuest，给章节本身和第一个任务加启动器前置。
    void GateChapter(MongoId chapter, List<MongoId> injected, IReadOnlySet<MongoId> handIn)
    {
        MakeTasksInstantComplete(chapter, injected, handIn);

        var starter = FindStarter(chapter, injected);
        if (starter == null)
        {
            // SPT 靠「Fail 指向本章」反查启动器，查不到就当没启动。但第一个任务有任务前置时，章节会跟着它开，不需要启动器。
            var head = FindFirstTask(chapter);
            var hasPrereq = head != null && templates.Quests.TryGetValue(head.Value, out var headQuest)
                && headQuest.Conditions?.AvailableForStart?.Any(c => c?.ConditionType == "Quest") == true;
            if (!hasPrereq)
                log.Warning($"[VisitAPI] 章节 {chapter} 找不到启动器（没有「隐藏 ＋ Fail 指向本章」的任务），"
                    + "第一个任务也没有任务前置，SPT 认不出这一章怎么开始"
                    + $" / Chapter {chapter} has no starter (no quest that is hidden and whose Fail points at this chapter), and its first quest has no quest prerequisite either, so SPT can't tell how this chapter starts");
            return;
        }

        // 章节本身那条是空操作；第一个任务那条生效、不能删（见类头）
        AddStarterRequirement(chapter, starter.Value, chapter);

        var first = FindFirstTask(chapter);
        if (first == null)
        {
            log.Warning($"[VisitAPI] 章节 {chapter} 的 AvailableForFinish 里没有任务条件，找不到第一个任务 / The AvailableForFinish of chapter {chapter} has no quest conditions, so its first quest can't be found");
            return;
        }

        AddStarterRequirement(first.Value, starter.Value, chapter);
    }

    /// 找启动器：隐藏任务，且 Fail 里有一条 Quest 条件指向这个章节（SPT 认启动器的特征）。
    MongoId? FindStarter(MongoId chapter, List<MongoId> injected)
    {
        foreach (var id in injected)
        {
            if (!templates.Quests.TryGetValue(id, out var q)) continue;
            if (q.NotDisplayedQuest != true) continue;
            var fail = q.Conditions?.Fail;
            if (fail == null) continue;
            if (fail.Any(c => c?.ConditionType == "Quest" && TargetsQuest(c, chapter))) return id;
        }
        return null;
    }

    /// 章节里的每个任务补 isStoryQuest 和 instantComplete；不是内容包里的任务（injected 以外）不动，记一条警告。
    /// ⚠️ instantComplete 关着，目标打勾后状态停在 AvailableForFinish，没人去「交」，下一个目标永远不出现。「对话即目标」的任务也要 true。
    /// 唯一例外是 handIn 任务（先做目标、再回来对话交）：它们必须停在 AvailableForFinish 等对话的 FinishQuest，补了会跳过那场对话（见 DialogueFinishPatcher）。
    void MakeTasksInstantComplete(MongoId chapter, List<MongoId> injected, IReadOnlySet<MongoId> handIn)
    {
        foreach (var task in TasksOf(chapter))
        {
            if (!templates.Quests.TryGetValue(task, out var q)) continue;
            if (!injected.Contains(task))
            {
                log.Warning($"[VisitAPI] 章节 {chapter} 列了不是内容包里的任务 {task}（原版 / 别的模组的），不改它的 isStoryQuest / instantComplete"
                    + $" / Chapter {chapter} lists {task}, which isn't a quest from a content pack (stock / another mod's), so its isStoryQuest / instantComplete aren't changed");
                continue;
            }

            // ⚠️ 章节任务必须 isStoryQuest: true：客户端只按这个字段决定把它建成章节任务（MainQuest）还是支线（SideQuest），
            // 建成支线则剧情页的「主要目标」永远不列它的目标。同时去掉 secretQuest（任务开始前对客户端不可见）。
            if (q.IsStoryQuest != true || q.SecretQuest == true || q.CanShowNotificationsInGame != true)
            {
                q.IsStoryQuest = true;
                q.SecretQuest = false;
                q.CanShowNotificationsInGame = true;
            }

            if (handIn.Contains(task)) continue;
            q.InstantComplete = true;
        }
    }

    /// 章节的任务列表＝它 `AvailableForFinish` 里的 `Quest` 条件，按 `index` 排。
    IEnumerable<MongoId> TasksOf(MongoId chapter)
    {
        if (!templates.Quests.TryGetValue(chapter, out var q)) yield break;
        var list = q.Conditions?.AvailableForFinish;
        if (list == null) yield break;

        foreach (var c in list.Where(x => x?.ConditionType == "Quest").OrderBy(x => x.Index ?? int.MaxValue))
        {
            var target = Shared.FirstTarget(c);
            if (target != null && MongoId.IsValidMongoId(target)) yield return new MongoId(target);   // 坏 id 跳过，别让开服抛
        }
    }

    /// 章节的第一个任务（开篇任务）。
    MongoId? FindFirstTask(MongoId chapter)
    {
        foreach (var task in TasksOf(chapter)) return task;
        return null;
    }

    /// 给任务加一条「启动器要 Success」的接取条件（已经有就不加）
    void AddStarterRequirement(MongoId task, MongoId starter, MongoId chapter)
    {
        if (!templates.Quests.TryGetValue(task, out var quest)) return;
        // QuestConditionTypes 有必填成员，造不出空的；任务本来就该带 conditions，没有就是数据有问题
        if (quest.Conditions == null)
        {
            log.Error($"[VisitAPI] 任务 {task} 没有 conditions 段，挡不住它 / Quest {task} has no conditions section, so it can't be gated behind the starter");
            return;
        }
        quest.Conditions.AvailableForStart ??= new List<QuestCondition>();

        // 已经挡过就别重复加（服务端可能被重载）
        if (quest.Conditions.AvailableForStart.Any(c => c?.ConditionType == "Quest" && TargetsQuest(c, starter)))
            return;

        // 用 JSON 反序列化来造条件：`target` 在模型里是个联合类型，手搓容易出错。条件 id 用稳定哈希，每次开服一样
        var id = Ids.Make("visitapi.gate", starter.ToString(), task.ToString());
        var cond = json.Deserialize<QuestCondition>($$"""
            {
              "conditionType": "Quest",
              "id": "{{id}}",
              "index": 0,
              "dynamicLocale": false,
              "visibilityConditions": [],
              "parentId": "",
              "globalQuestCounterId": "",
              "target": "{{starter}}",
              "status": [4],
              "availableAfter": 0,
              "isFinisher": false
            }
            """);
        if (cond == null) { log.Error($"[VisitAPI] 章节 {chapter} 的启动器条件造不出来 / Couldn't build the starter condition for chapter {chapter}"); return; }

        quest.Conditions.AvailableForStart.Add(cond);
    }

    /// 条件的第一个目标是不是这条任务。
    static bool TargetsQuest(QuestCondition c, MongoId quest)
    {
        var t = Shared.FirstTarget(c);
        return t != null && string.Equals(t, quest.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
