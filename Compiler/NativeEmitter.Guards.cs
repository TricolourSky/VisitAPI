using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 动作守卫：⚠️ 原生没有「执行失败继续」—— AcceptQuest / FinishQuest / HandoverItem 被客户端拒，这一行后面的动作全不执行、对话卡住。
/// 可见门已经保证合法的动作照常编；没保证的，这条选项编成几份同字、同号、同去向的行，每份带互斥的守卫条件、只执行此刻合法的那部分
/// （用补集写「不合法」那一份）；`set` / `standing` / `once` / 提示记号每份都带。第 0 份沿用原来的行 id / 种子（存档、media、抉择窗都对得上），其余加 `.vN`。
public partial class NativeEmitter
{
    /// 守卫的一种情形：这份要加的条件 + 这份执行的动作（按种子造，每份的动作 id 不同）
    sealed class GuardCase
    {
        /// 这种情形任务处在哪些状态（拿来剪掉互相矛盾的组合）
        public List<int> Statuses = new();
        public List<object> Conds = new();
        public Func<string, IEnumerable<object>> Actions = _ => [];
    }

    /// 一个会被客户端校验的动作在什么情形下合法（几种情形互斥、合起来盖满所有状态）
    sealed class Guard
    {
        public string Quest = string.Empty;
        public List<GuardCase> Cases = new();
    }

    /// 动作的一段：不受守卫（每份都做）或某个守卫（每份按它选中的情形做）
    sealed class Step
    {
        public Guard? Guard;
        public Func<string, IEnumerable<object>> Fixed = _ => [];
    }

    sealed class Plan
    {
        public List<Step> Steps = new();
        public List<Guard> Guards => Steps.Where(s => s.Guard != null).Select(s => s.Guard!).ToList();
    }

    /// 一句台词编出来的一份
    sealed class Row
    {
        public string Id = string.Empty;
        public string Seed = string.Empty;
        public int Index;
        public List<object> Conds = new();
        public Dictionary<Guard, GuardCase> Picked = new();
    }

    readonly Dictionary<DlgLine, Plan> plans = new();
    readonly Dictionary<Slot, List<Row>> rowsBySlot = new();

    IEnumerable<object> StepActions(Step step, Row r) =>
        step.Guard == null ? step.Fixed(r.Seed)
        : r.Picked.TryGetValue(step.Guard, out var k) ? k.Actions(r.Seed) : [];

    /// 一句最多拆成几份、入口路由一句最多几组条件：再多编出来的对话文件动辄几十上百 MB，保存会卡住
    const int MaxSplit = 256;

    /// 这一句要拆成几份（没有守卫就一份）。抉择窗要按份登记，所以记下来
    List<Row> Rows(Slot s)
    {
        if (rowsBySlot.TryGetValue(s, out var rows)) return rows;
        var guards = PlanOf(s).Guards;
        if (TooManyRows(s.Line, guards)) return rowsBySlot[s] = new List<Row> { new() { Id = s.Id, Seed = s.Seed } };
        var visible = VisibleStatuses(s.Line);
        var combos = new List<List<GuardCase>> { new() };
        foreach (var g in guards) combos = combos.SelectMany(c => g.Cases.Select(k => c.Append(k).ToList())).ToList();
        rows = new List<Row>();
        foreach (var combo in combos.Where(c => Possible(guards, c, visible)))
            rows.Add(MakeRow(s, guards, combo, rows.Count));
        if (rows.Count == 0) rows.Add(new Row { Id = s.Id, Seed = s.Seed });
        return rowsBySlot[s] = rows;
    }

    /// 展开前先数份数（各守卫的情形数相乘，剪掉不可能的组合之前，也就是展开时要占的内存）：超过上限报错、回 true（不展开）
    bool TooManyRows(DlgLine l, List<Guard> guards)
    {
        var n = guards.Aggregate(BigInteger.One, (p, g) => p * g.Cases.Count);
        if (n <= MaxSplit) return false;
        Errors.Add(L($"第 {l.SourceLine} 行：这一句的任务动作要拆成 {n} 份才能每份都合法（上限 {MaxSplit}）—— "
            + "一行的 accept / complete / handover / setstatus 太多，分成几个选项写",
            $"Line {l.SourceLine}: this line's quest actions would have to be split into {n} copies to keep each one valid (limit {MaxSplit}) — too many accept / complete / handover / setstatus on one line; spread them over several options"));
        return true;
    }

    /// 同一个任务上几个守卫选的情形（再加可见门）有没有交集：没有的组合永远不会出现，不编
    static bool Possible(List<Guard> guards, List<GuardCase> combo, Dictionary<string, HashSet<int>> visible)
    {
        var narrowed = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        for (var i = 0; i < guards.Count; i++)
        {
            var q = guards[i].Quest;
            if (!narrowed.TryGetValue(q, out var set))
                narrowed[q] = set = visible.TryGetValue(q, out var v) ? v.ToHashSet() : QuestStatuses.All().ToHashSet();
            set.IntersectWith(combo[i].Statuses);
            if (set.Count == 0) return false;
        }
        return true;
    }

    Row MakeRow(Slot s, List<Guard> guards, List<GuardCase> combo, int k)
    {
        var r = new Row
        {
            Index = k,
            Id = k == 0 ? s.Id : Ids.Make("line", doc.IdName, s.Node.Name, $"{s.Tag}.v{k}"),
            Seed = k == 0 ? s.Seed : $"{s.Seed}:v{k}"
        };
        for (var i = 0; i < guards.Count; i++)
        {
            r.Picked[guards[i]] = combo[i];
            r.Conds.AddRange(combo[i].Conds);
        }
        return r;
    }

    Plan PlanOf(Slot s)
    {
        if (!plans.TryGetValue(s.Line, out var plan)) plans[s.Line] = plan = PlanFor(s.Node, s.Line);
        return plan;
    }

    /// 一行的动作计划，顺序：接 → 交 → 改状态 → 写变量 → 只出一次 → 上交 → 好感（顺序一动，编出来的文件就变）。
    /// 分类（写变量 / 交任务、失败变量）在这里登记，一行只登记一次
    Plan PlanFor(DlgNode node, DlgLine l)
    {
        var visible = VisibleStatuses(l);
        var plan = new Plan();
        void Add(Guard? g) { if (g != null) plan.Steps.Add(Reduce(g, visible)); }
        // 一个选项最多接一个、交一个（多写的解析时已经报错）
        if (l.AcceptQuest is { } accept) { CheckChapterAccept(l, $"accept {accept}", accept); Add(AcceptGuard(Quest(accept), ["accept"])); }
        if (l.CompleteQuest is { } complete) { CheckChapterFinish(l, complete); Add(CompleteGuard(Quest(complete))); }
        foreach (var (alias, st) in l.SetStatuses)
        {
            if (StatusStep(l, alias, st) is { } step) plan.Steps.Add(step.Guard is { } g ? Reduce(g, visible) : step);
        }
        plan.Steps.Add(new Step { Fixed = seed => SetEffects(l, seed) });
        if (l.Once) plan.Steps.Add(new Step { Fixed = seed => [SetVar(OnceVar(node, l), 1, "Profile", seed, "once")] });
        Add(HandoverGuard(l, visible));
        plan.Steps.Add(new Step { Fixed = seed => StandingEffects(node, l, seed) });
        return plan;
    }

    /// 可见门已经把任务限制住的情形去掉；只剩一种 = 不用拆，这种情形的动作照常编（条件也不用另加，可见门里有）
    static Step Reduce(Guard g, Dictionary<string, HashSet<int>> visible)
    {
        if (visible.TryGetValue(g.Quest, out var allowed))
            g.Cases = g.Cases.Where(c => c.Statuses.Any(allowed.Contains)).ToList();
        return g.Cases.Count switch
        {
            0 => new Step(),
            1 => new Step { Fixed = g.Cases[0].Actions },
            _ => new Step { Guard = g }
        };
    }

    /// 按任务状态分的守卫：给的几种情形 + 「都不合法」那一种（什么都不做）
    static Guard StatusGuard(string q, params (List<int> Statuses, Func<string, IEnumerable<object>> Actions)[] cases)
    {
        var g = new Guard { Quest = q };
        foreach (var (statuses, actions) in cases)
            g.Cases.Add(new GuardCase { Statuses = statuses, Conds = [StatusCond(q, QuestStatuses.ToNames(statuses))], Actions = actions });
        var bad = QuestStatuses.Complement(cases.SelectMany(c => c.Statuses));
        if (bad.Count > 0) g.Cases.Add(new GuardCase { Statuses = bad, Conds = [StatusCond(q, QuestStatuses.ToNames(bad))] });
        return g;
    }

    /// `accept 任务`：原生 AcceptQuest，只在「可接」时合法。章节任务不发（会自动开始，再发客户端拒、对话卡死；真要接的情况见 SendsAccept）
    Guard? AcceptGuard(string q, string[] tag) =>
        SendsAccept(q) ? StatusGuard(q, ([QuestStatuses.AvailableForStart], seed => [AcceptAction(q, seed, tag)])) : null;

    /// ⚠️ `complete 任务` 不一定是 FinishQuest：FinishQuest 是「在商人处交任务」，客户端发请求前先校验，任务不在 AvailableForFinish 就直接拒、对话卡死。
    /// 原生章节任务的做法：对话 SetVariable(某个 id, 1, Profile)，任务的 AvailableForFinish = GlobalVariableValue(同一个 id ≥ 1) ＋ instantComplete，
    /// 变量一写任务自己完成（服务端 DialogueFinishPatcher 按 finish\*.json 改）；「先做目标再回来交」的任务才用 FinishQuest（分类见 QuestKinds.IsHandIn）。
    /// 写变量型只在任务进行中 / 可交时写（变量早写了的话任务一接就当场完成）
    Guard CompleteGuard(string q)
    {
        string[] tag = ["finish"];
        if (IsHandIn(q))
        {
            HandIn.Add(q);
            return StatusGuard(q, ([QuestStatuses.AvailableForFinish], seed => [FinishAction(q, seed, tag)]));
        }
        var v = Ids.FinishVariable(q);
        DialogueFinished[q] = v;
        return StatusGuard(q, ([QuestStatuses.Started, QuestStatuses.AvailableForFinish], seed => [SetVar(v, 1, "Profile", seed, tag)]));
    }

    /// `setstatus 任务=Started|Success|Fail`：不加可见门，动作全走守卫。Started = 接（同 accept）；Success = 交（同 complete：交任务型只在可交时交、
    /// 不硬交，写变量型还没接的先接再写）；Fail = 写失败变量，服务端给任务补「读这个变量」的失败条件、客户端自己判失败（变量随时写都安全，不守）
    Step? StatusStep(DlgLine l, string alias, string status)
    {
        var q = Quest(alias);
        var kind = DlgParser.SetStatusKind(status);
        if (kind == QuestStatuses.Started)
        {
            CheckChapterAccept(l, $"setstatus {alias}={status}", alias);
            if (AcceptGuard(q, ["status", q, "accept"]) is { } g) return new Step { Guard = g };
            Warnings.Add(L($"第 {l.SourceLine} 行：`setstatus {alias}=Started` —— 章节任务由服务端按顺序自动开始，对话里不发 AcceptQuest（同 accept）",
                $"Line {l.SourceLine}: `setstatus {alias}=Started` — chapter quests are started by the server in order, so the dialogue sends no AcceptQuest (same as accept)"));
            return null;
        }
        if (kind == QuestStatuses.Success) { CheckChapterFinish(l, alias); return new Step { Guard = SuccessGuard(l, alias, q) }; }
        if (kind != QuestStatuses.Fail) return null;
        var v = Ids.FailVariable(q);
        Failed[q] = v;
        if (IsChapterTask(q) || QuestKinds.IsChapter(doc, q))
            Warnings.Add(L($"第 {l.SourceLine} 行：`setstatus {alias}=Fail` 让章节任务失败 —— 这条章节线会断在这里（允许，但要确定是剧情要的）",
                $"Line {l.SourceLine}: `setstatus {alias}=Fail` fails a chapter quest — this chapter line will break here (allowed, but make sure the story wants it)"));
        return new Step { Fixed = seed => [SetVar(v, 1, "Profile", seed, "status", q, "fail")] };
    }

    /// 对话把一整章直接完成（`complete 章节` / `setstatus 章节=Success`）：章节的完成条件就是它的章节任务清单，
    /// 编成写变量会被服务端 DialogueFinishPatcher 整个换掉、整章坏掉。编译报错，不让进游戏
    void CheckChapterFinish(DlgLine l, string alias)
    {
        if (QuestKinds.IsChapter(doc, Quest(alias)))
            Errors.Add(L($"第 {l.SourceLine} 行：`{alias}` 是一整章，不能在对话里直接完成 —— 章节由它自己的章节任务带着走，完成最后一个任务它就完成",
                $"Line {l.SourceLine}: `{alias}` is a whole chapter and can't be completed straight from dialogue — a chapter moves along with its own chapter quests and completes when the last one is done"));
    }

    /// 对话把一整章接下来（`accept 章节` / `setstatus 章节=Started`）：章节靠启动器开，这句要么永远不执行、要么被客户端拒、对话卡住。编译报错（同触发点的 `-> accept 章节`）
    void CheckChapterAccept(DlgLine l, string written, string alias)
    {
        if (QuestKinds.IsChapter(doc, Quest(alias)))
            Errors.Add(L($"第 {l.SourceLine} 行：`{written}` 接的是一整章 —— 对话里接不了章节，章节用触发点 `-> start {alias}`（原生启动器）开",
                $"Line {l.SourceLine}: `{written}` accepts a whole chapter — dialogue can't accept a chapter; start chapters with a trigger point `-> start {alias}` (the stock starter)"));
    }

    Guard SuccessGuard(DlgLine l, string alias, string q)
    {
        string[] tag = ["status", q, "finish"];
        if (IsHandIn(q))
        {
            HandIn.Add(q);
            Warnings.Add(L($"第 {l.SourceLine} 行：`setstatus {alias}=Success` 交的是有真目标的任务：只在目标做完（可交）时交，"
                + "目标没做完不硬交",
                $"Line {l.SourceLine}: `setstatus {alias}=Success` hands in a quest with real objectives: it's handed in only once the objectives are done (ready to hand in), never forced before that"));
            return StatusGuard(q, ([QuestStatuses.AvailableForFinish], seed => [FinishAction(q, seed, tag)]));
        }
        var v = Ids.FinishVariable(q);
        DialogueFinished[q] = v;
        if (!SendsAccept(q))
            return StatusGuard(q, ([QuestStatuses.AvailableForStart, QuestStatuses.Started, QuestStatuses.AvailableForFinish],
                seed => [SetVar(v, 1, "Profile", seed, tag)]));
        string[] acceptTag = ["status", q, "accept"];
        return StatusGuard(q,
            ([QuestStatuses.AvailableForStart], seed => [AcceptAction(q, seed, acceptTag), SetVar(v, 1, "Profile", seed, tag)]),
            ([QuestStatuses.Started, QuestStatuses.AvailableForFinish], seed => [SetVar(v, 1, "Profile", seed, tag)]));
    }

    /// `handover 任务` → 原生 HandoverItem，客户端弹原生的交物品窗口（partialHandover = true，可以分几次交），只在任务进行中合法。
    /// 任务有 n≥2 个交物条件：交「第一个还没交完的」，编成 n 份，第 i 份只在前面的都交完、第 i 个没交完时出现
    /// （同一时刻只出现一份；一行仍只有一个任务动作）；只有一个条件的不加 QuestConditionStatus
    Guard? HandoverGuard(DlgLine l, Dictionary<string, HashSet<int>> visible)
    {
        if (l.HandoverQuest == null) return null;
        var q = Quest(l.HandoverQuest);
        var cs = QuestKinds.HandoverConditions(doc, q);
        if (cs.Count == 0) { WarnOnce(l, L($"第 {l.SourceLine} 行：任务 {q} 里没有交东西的条件，这条 handover / ifitems 编不出来",
            $"Line {l.SourceLine}: quest {q} has no hand-over condition, so this handover / ifitems can't be built")); return null; }
        if (cs.Count == 1) return StatusGuard(q, ([QuestStatuses.Started], seed => [HandoverAction(q, cs[0], seed, ["handover"])]));
        return ChainGuard(l, q, cs, visible.TryGetValue(q, out var v) && v.All(x => x == QuestStatuses.Started));
    }

    Guard ChainGuard(DlgLine l, string q, List<string> cs, bool started)
    {
        var items = l.IfItems && Quest(l.IfItemsQuest ?? l.HandoverQuest!) == q;
        var g = new Guard { Quest = q };
        for (var i = 0; i < cs.Count; i++)
        {
            var c = cs[i];
            var k = new GuardCase { Statuses = [QuestStatuses.Started], Actions = seed => [HandoverAction(q, c, seed, ["handover", c])] };
            if (!started) k.Conds.Add(StatusCond(q, QuestStatuses.ToNames([QuestStatuses.Started])));
            k.Conds.AddRange(Chain(q, cs, i));
            if (items) k.Conds.Add(HasItem(q, c));
            g.Cases.Add(k);
        }
        if (!started)
        {
            var bad = QuestStatuses.Complement([QuestStatuses.Started]);
            g.Cases.Add(new GuardCase { Statuses = bad, Conds = [StatusCond(q, QuestStatuses.ToNames(bad))] });
        }
        return g;
    }

    static Dictionary<string, object?> AcceptAction(string q, string seed, string[] tag) => new()
    {
        ["type"] = "AcceptQuest",
        ["questId"] = q,
        ["needNotification"] = true,
        ["id"] = ActionId(seed, tag)
    };

    static Dictionary<string, object?> FinishAction(string q, string seed, string[] tag) => new()
    {
        ["type"] = "FinishQuest",
        ["questId"] = q,
        ["needNotification"] = true,
        ["id"] = ActionId(seed, tag)
    };

    static Dictionary<string, object?> HandoverAction(string q, string conditionId, string seed, string[] tag) => new()
    {
        ["type"] = "HandoverItem",
        ["questId"] = q,
        ["needNotification"] = true,
        ["conditionId"] = conditionId,
        ["partialHandover"] = true,
        ["id"] = ActionId(seed, tag)
    };
}
