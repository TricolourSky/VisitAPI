using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace VisitAPI.Server;

/// 剧情页章节的先后：章节顺序就是 `/client/quest/getMainQuestsList` 清单（`MainQuests.Chapters`）的顺序。
/// 把内容包的章节也放进这张表，整张表按位次重排；原版章节固定位次，内容包章节用章节任务的 `visitapi.order`（数字，没写排在原版后面）。
/// 这张表只在发清单时读，改顺序不碰章节判定（那只看 mainQuestNotes）。
[Injectable]
public class ChapterOrder(TemplateTable templates)
{
    /// 原版章节的位次
    static readonly Dictionary<string, double> Official = new(StringComparer.OrdinalIgnoreCase)
    {
        ["68cbd33676fe74b1e80bfd91"] = 1,     // 塔科夫之旅 Tour
        ["68cbcdc4c964ab83cc0c928e"] = 2,     // 陨落星辰 Falling Skies
        ["68da33fe00868edcb6025ac4"] = 3,     // 门票 The Ticket
        ["68da36cf7cff54fc6109874a"] = 4,     // Batya
        ["6900927ab7d28358f80b9421"] = 5,     // 无名者 The Unheard
        ["68e784b7fa3f1fa3770094ba"] = 5.5,   // 神秘蓝焰 Blue Fire
        ["6903d779fdfc4078740a4bd0"] = 6,     // 他们已经来了 They Are Already Here
        ["69052e18e680c2d3e3034d3a"] = 7,     // 意外证人 Accidental Witness
        ["68e3a35002661eb2d30ce387"] = 8,     // 探秘「迷宫」The Labyrinth
        ["69d38381cea4b428690ea1d9"] = 9,     // Boreas
    };

    /// 内容包章节没写 visitapi.order 时的位次
    const double DefaultOrder = 100;

    /// 重排章节清单。要在日记建好之后调（内容包的章节要先进 mainQuestNotes 才算章节）。
    public void Apply(IReadOnlyList<QuestInjector.InjectedFile> files)
    {
        var ranked = new List<(MongoId Id, double Rank)>();
        double last = 0;
        foreach (var chapter in templates.MainQuests.Chapters ?? [])
        {
            // 表里没有的新原版章节：跟在前一章后面，保持原版相对顺序
            last = Official.TryGetValue(chapter.ChapterId.ToString(), out var rank) ? rank : last + 0.001;
            ranked.Add((chapter.ChapterId, last));
        }
        foreach (var chapter in files.Where(f => f.Chapter != null).Select(f => f.Chapter!.Value))
            if (!ranked.Any(r => r.Id == chapter)) ranked.Add((chapter, OrderOf(chapter)));

        // OrderBy 是稳定排序：位次一样的按原来的先后
        templates.MainQuests.Chapters = ranked.OrderBy(r => r.Rank).Select(r => new MainQuestChapterId { ChapterId = r.Id }).ToList();
    }

    /// 章节任务上的 visitapi.order（数字），没写用 DefaultOrder
    double OrderOf(MongoId chapter)
    {
        if (templates.Quests.TryGetValue(chapter, out var quest) && quest != null && Shared.Visit(quest) is { } v
            && v.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Number)
            return order.GetDouble();
        return DefaultOrder;
    }
}
