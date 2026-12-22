using System;
using System.Collections.Generic;
using System.Linq;

namespace VisitAPI.Compiler;

/// 任务状态的名字和集合运算。原生 EFT.Quests.EQuestStatus 一共 11 个（0～10）；原生对话条件 QuestStatus.Status 名字、数字混写都认，
/// 我们一律写名字，拼错的编译时就报。「补集」给 `ifnot`（任务不在这些状态）和动作守卫的「不合法那一份」用：
/// 写全 11 个（语义就是「不在」；原版数据常少写 6 / 7 / 10）。
public static class QuestStatuses
{
    public static readonly string[] Names =
    [
        "Locked", "AvailableForStart", "Started", "AvailableForFinish", "Success", "Fail",
        "FailRestartable", "MarkedAsFailed", "Expired", "AvailableAfter", "AutoStart"
    ];

    public const int AvailableForStart = 1, Started = 2, AvailableForFinish = 3, Success = 4, Fail = 5;

    /// 名字（不分大小写）或 0～10 的数字 → 下标；认不出返回 -1
    public static int Index(string token)
    {
        var s = token.Trim();
        if (int.TryParse(s, out var n)) return n >= 0 && n < Names.Length ? n : -1;
        return Array.FindIndex(Names, x => x.Equals(s, StringComparison.OrdinalIgnoreCase));
    }

    /// `Started/AvailableForFinish` → 下标（照写的顺序、去重）。有认不出的返回 false，bad 是第一个
    public static bool TryParse(string list, out List<int> statuses, out string bad)
    {
        statuses = new List<int>();
        bad = string.Empty;
        foreach (var part in list.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = Index(part);
            if (i < 0) { bad = part; return false; }
            if (!statuses.Contains(i)) statuses.Add(i);
        }
        if (statuses.Count == 0) bad = list;
        return statuses.Count > 0;
    }

    /// `任务=状态/状态` → (任务别名, 状态那一截)。没写 `=` 时状态是 null（调用方按 Started 算）
    public static (string Quest, string? Statuses) Split(string expr)
    {
        var eq = expr.IndexOf('=');
        return eq < 0 ? (expr, null) : (expr[..eq], expr[(eq + 1)..]);
    }

    /// 门的状态集合：没写状态 = 进行中；写错的不在这里报（解析时已经报过），按认得出的算
    public static List<int> OfGate(string expr)
    {
        var (_, list) = Split(expr);
        if (list == null) return [Started];
        TryParse(list, out var statuses, out _);
        return statuses;
    }

    public static List<object> ToNames(IEnumerable<int> statuses) => statuses.Select(i => (object)Names[i]).ToList();

    public static List<int> Complement(IEnumerable<int> statuses)
    {
        var set = statuses.ToHashSet();
        return Enumerable.Range(0, Names.Length).Where(i => !set.Contains(i)).ToList();
    }

    public static List<int> All() => Enumerable.Range(0, Names.Length).ToList();
}
