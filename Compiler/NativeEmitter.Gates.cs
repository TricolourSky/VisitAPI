using System;
using System.Collections.Generic;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 可见门：这条选项（台词）什么时候出现。作者写的 `if` / `ifnot` / `ifvar` / `done` 都能写几条，全部 AND（原生同一子组就是 AND）；
/// `ifnot` 编成状态的补集，`done 目标` 编成原生 QuestConditionStatus（不算任务门、不挡自动门）；`once` = 档案变量 == 0 才显示、点了写 1。
/// 自动门见 AutoGates；可见门不保证接 / 交合法时，动作另外拆行守卫（NativeEmitter.Guards.cs）。
public partial class NativeEmitter
{
    /// 状态号之外的可见条件，顺序 if → ifnot → ifvar → done → once → 自动门 → ifitems（顺序一动，编出来的文件就变）
    List<object> VisibleConds(DlgNode node, DlgLine l)
    {
        var conds = new List<object>();
        foreach (var g in l.Ifs) conds.Add(StatusCond(Quest(DlgParser.IfLeft(g)), QuestStatuses.ToNames(QuestStatuses.OfGate(g))));
        foreach (var g in l.IfNots)
            conds.Add(StatusCond(Quest(DlgParser.IfLeft(g)), QuestStatuses.ToNames(QuestStatuses.Complement(QuestStatuses.OfGate(g)))));
        foreach (var v in l.IfVars) conds.Add(VarCond(v));
        // `done 目标`：原生「这个目标做完了」，任务按任务库里谁有这个目标定；找不到的编译已报错
        foreach (var d in l.IfDones)
            if (QuestKinds.ObjectiveOwner(doc, d) is { } owner) conds.Add(ConditionDone(owner.Quest, owner.Condition, true));
        if (l.Once) conds.Add(VarIs(OnceVar(node, l), "==", 0));
        foreach (var (q, s) in AutoGates(l)) conds.Add(StatusCond(q, QuestStatuses.ToNames(s)));
        conds.AddRange(ItemConds(l));
        return conds;
    }

    static bool HasQuestGate(DlgLine l) => l.Ifs.Count > 0 || l.IfNots.Count > 0;

    /// 自动门（写了 `always` 或 `if` / `ifnot` 的一条都不加；complete / accept 写了 ifvar 照样加，不然任务做完了选项还挂着）：
    /// `complete`：任务得在手上（任务不在时客户端生成不出这条选项，整步一条可见的都没有，游戏只好兜底弹「返回」）；交任务型只在 AvailableForFinish
    /// （Started 时点 FinishQuest 客户端会拒，后面的退出 / 推状态机全不执行，玩家卡住）。
    /// `accept`（同一行没有 complete；有的话要接的任务得等这一下交完才开始，按它卡这条选项永远出不来）：可接时显示；不发 AcceptQuest 的章节任务（会自动开始）
    /// 和开着聊天邀请的章节任务是「还没做完」就显示（邀请的只在「可接」那一份真发，玩家中途关掉对话回来还能接着说）。`handover`：任务进行中，写了 ifvar 的不加
    IEnumerable<(string Quest, List<int> Statuses)> AutoGates(DlgLine l)
    {
        if (l.Always || HasQuestGate(l)) yield break;
        foreach (var alias in l.Completes)
        {
            var q = Quest(alias);
            yield return (q, IsHandIn(q) ? [QuestStatuses.AvailableForFinish] : [QuestStatuses.Started, QuestStatuses.AvailableForFinish]);
        }
        if (l.Completes.Count == 0)
            foreach (var alias in l.Accepts)
            {
                var q = Quest(alias);
                yield return (q, SendsAccept(q) && !(IsChapterTask(q) && ChatInvite(q))
                    ? [QuestStatuses.AvailableForStart]
                    : [QuestStatuses.AvailableForStart, QuestStatuses.Started, QuestStatuses.AvailableForFinish]);
            }
        if (l.HandoverQuest != null && l.IfVars.Count == 0) yield return (Quest(l.HandoverQuest), [QuestStatuses.Started]);
    }

    /// 可见门把每个任务限制在哪些状态（if ∩ ifnot 的补集 ∩ 自动门）。没限制的任务不在表里。动作守卫拿它判断要不要拆行
    Dictionary<string, HashSet<int>> VisibleStatuses(DlgLine l)
    {
        var map = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        void Narrow(string q, IEnumerable<int> allowed)
        {
            if (!map.TryGetValue(q, out var set)) map[q] = set = QuestStatuses.All().ToHashSet();
            set.IntersectWith(allowed);
        }
        foreach (var g in l.Ifs) Narrow(Quest(DlgParser.IfLeft(g)), QuestStatuses.OfGate(g));
        foreach (var g in l.IfNots) Narrow(Quest(DlgParser.IfLeft(g)), QuestStatuses.Complement(QuestStatuses.OfGate(g)));
        foreach (var (q, s) in AutoGates(l)) Narrow(q, s);
        return map;
    }

    /// `ifitems`：身上有能交的东西才显示（原生 HasItemForHandover，partial = true）。任务只有一个交物条件时就是一条；
    /// 有几个的：同一行 handover 同一个任务 → 每份各带自己那个条件（守卫，见 ChainGuard）；只写 ifitems → 见 ItemAlternatives
    IEnumerable<object> ItemConds(DlgLine l)
    {
        if (!l.IfItems) yield break;
        var q = Quest(l.IfItemsQuest ?? l.HandoverQuest!);
        var cs = QuestKinds.HandoverConditions(doc, q);
        if (cs.Count == 0) WarnOnce(l, L($"第 {l.SourceLine} 行：任务 {q} 里没有交东西的条件，这条 handover / ifitems 编不出来",
            $"Line {l.SourceLine}: quest {q} has no hand-over condition, so this handover / ifitems can't be built"));
        if (cs.Count == 1) yield return HasItem(q, cs[0]);
    }

    /// 只写 `ifitems 任务`（同一行没有 handover 这个任务）、任务有 n≥2 个交物条件：看「第一个还没交完的」那个条件，
    /// 编成 n 个子组（OR）：子组 i = 前面的条件都交完了 + 第 i 个没交完 + 身上有它要的东西
    List<List<object>>? ItemAlternatives(DlgLine l)
    {
        if (!l.IfItems) return null;
        var q = Quest(l.IfItemsQuest ?? l.HandoverQuest!);
        if (l.HandoverQuest != null && Quest(l.HandoverQuest) == q) return null;
        var cs = QuestKinds.HandoverConditions(doc, q);
        if (cs.Count < 2) return null;
        return cs.Select((c, i) => Chain(q, cs, i).Append(HasItem(q, c)).ToList()).ToList();
    }

    /// 第 i 个交物条件是「第一个还没交完的」：前面的都交完了、它自己没交完（原版「电池 / 电路板 / 工具」三连同款，QuestConditionStatus）
    static IEnumerable<object> Chain(string q, List<string> cs, int i) =>
        cs.Take(i).Select(c => (object)ConditionDone(q, c, true)).Append(ConditionDone(q, cs[i], false));

    static Dictionary<string, object?> ConditionDone(string q, string conditionId, bool done) => new()
    {
        ["QuestId"] = q,
        ["ConditionId"] = conditionId,
        ["Status"] = done,
        ["type"] = "QuestConditionStatus"
    };

    static Dictionary<string, object?> HasItem(string q, string conditionId) => new()
    {
        ["questId"] = q,
        ["conditionId"] = conditionId,
        ["partial"] = true,
        ["type"] = "HasItemForHandover"
    };

    static Dictionary<string, object?> StatusCond(string questId, List<object> status) => new()
    {
        ["QuestId"] = questId,
        ["Status"] = status,
        ["type"] = "QuestStatus"
    };

    /// `once` 的档案变量（算法同好感变量，见 OptionVar）
    string OnceVar(DlgNode node, DlgLine l) => OptionVar("once", node, l);

    /// `once` / 好感变量的 id：按「节点里第几个选项」算（0 起，只数选项）。⚠️ 别改成按第几句算（LocIndex，旁白 / 台词也数）：
    /// 作者在选项上面加一句台词，档案里已有的「点过了 / 好感加过了」就对到别的选项上。行 id、`.loc` 的键还是按第几句
    string OptionVar(string kind, DlgNode node, DlgLine l)
    {
        var index = node.Lines.Where(x => x.Kind == DlgKind.Choice).ToList().IndexOf(l);
        return Ids.Make("var", kind, doc.IdName, node.Name, "option", index.ToString());
    }

    /// 这一行接 / 交 / 上交了哪个任务、选项出现时任务要处于什么状态，给 TalkEmitter 算金色访问用。默认状态同自动门
    /// （只差开着聊天邀请的章节任务：自动门可接 / 进行中 / 可交都显示，这里只算可接，和原生邀请的金色一致）；不发 AcceptQuest 的章节任务的 accept 不算。
    /// 行上的 `if` 指着同一个任务就按它写的状态；指着别的任务照默认（别的条件不看）
    public IEnumerable<(string Quest, IReadOnlyList<string> Status)> QuestGates(DlgLine l)
    {
        foreach (var alias in l.Completes)
        {
            var q = Quest(alias);
            yield return (q, OwnIf(l, q) ?? (IsHandIn(q) ? ["AvailableForFinish"] : ["Started", "AvailableForFinish"]));
        }
        if (l.Completes.Count == 0)
            foreach (var q in l.Accepts.Select(Quest).Where(SendsAccept))
                yield return (q, OwnIf(l, q) ?? ["AvailableForStart"]);
        if (l.HandoverQuest != null)
        {
            var q = Quest(l.HandoverQuest);
            yield return (q, OwnIf(l, q) ?? ["Started"]);
        }
    }

    /// 行上的 `if` 指着这个任务的话，它写的状态；没写状态就是 Started。一律写成名字（客户端按名字比，`if X=3` 原样写出去永远对不上）
    IReadOnlyList<string>? OwnIf(DlgLine l, string questId)
    {
        var own = l.Ifs.FirstOrDefault(g => Quest(DlgParser.IfLeft(g)) == questId);
        return own == null ? null : QuestStatuses.OfGate(own).Select(i => QuestStatuses.Names[i]).ToList();
    }
}
