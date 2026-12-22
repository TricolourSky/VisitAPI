using System.Collections.Generic;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 触发点自己做的任务动作 `-> accept / finish / fail 任务`：按任务类型走原生写法，能让任务自己完成 / 失败就让它自己来。区域上加一个 `quest` 字段给客户端：
///   "quest": { "action": "accept", "id": "<任务>" }                    ← 客户端原生 AcceptQuest（只在可接时）
///   "quest": { "action": "finish", "id": "<任务>", "var": "<变量>" }    ← 客户端写变量，任务自己完成（对话即目标型）
///   "quest": { "action": "finish", "id": "<任务>", "handIn": true }     ← 客户端原生 FinishQuest（只在可交时，不硬交）
///   "quest": { "action": "fail",   "id": "<任务>", "var": "<变量>" }    ← 客户端写变量，服务端补的失败条件让任务自己失败
/// `-> finish X` 而 X 的 VisitPlace 目标正好指着这个区域（`zone 名字`）：原生到达就打勾，不加字段。变量和对话里 complete / setstatus 用的是同一个
/// （Ids.FinishVariable / Ids.FailVariable），并进同一张表。接章节 / 章节任务一律编译报错（改用 `-> start`）；让章节任务失败允许，但警告。
public partial class ZoneEmitter
{
    /// 触发点完成的「对话即目标」型任务 → 变量。并进 `finish\*.json` 的 variable 表（服务端把任务完成条件换成读变量）
    public Dictionary<string, string> Finished { get; } = new();
    /// 触发点判失败的任务 → 变量。并进 `fail\*.json`（服务端给任务补失败条件）
    public Dictionary<string, string> Failed { get; } = new();
    /// 触发点替玩家交的「交任务」型任务。并进 `finish\*.json` 的 handIn 表（服务端不给它们补 instantComplete，同对话交的）
    public HashSet<string> HandIn { get; } = new(System.StringComparer.OrdinalIgnoreCase);
    /// 编不出来的（接章节 / 章节任务）：有错就整份剧本没有产出
    public List<string> Errors { get; } = new();
    public int QuestActions { get; private set; }

    /// 走进就算的触发点：按 accept / finish / fail 填区域的 `quest` 字段（格式见类注释）
    void QuestField(Dictionary<string, object?> zone, DlgTrigger t)
    {
        if (t.QuestAction is not ("accept" or "finish" or "fail")) return;
        var q = doc.Quests.GetValueOrDefault(t.QuestAlias!, t.QuestAlias!);
        var field = t.QuestAction switch
        {
            "accept" => AcceptField(t, q),
            "finish" => FinishField(t, q),
            _ => FailField(t, q)
        };
        if (field == null) return;
        zone["quest"] = field;
        // 藏身处：写了 auto = 走到区域就做，没写 = 并进那块区域的原生菜单、点了才做
        if (t.Auto) zone["auto"] = true;
        QuestActions++;
    }

    Dictionary<string, object?>? AcceptField(DlgTrigger t, string q)
    {
        if (QuestKinds.IsChapter(doc, q))
        {
            Errors.Add(L($"第 {t.SourceLine} 行：`-> accept {t.QuestAlias}` 接的是章节 —— 章节用 `-> start {t.QuestAlias}`（原生启动器）",
                $"Line {t.SourceLine}: `-> accept {t.QuestAlias}` accepts a chapter — chapters use `-> start {t.QuestAlias}` (the stock starter)"));
            return null;
        }
        if (QuestKinds.IsChapterTask(doc, q))
        {
            Errors.Add(L($"第 {t.SourceLine} 行：`-> accept {t.QuestAlias}` 接的是章节任务 —— 章节任务由服务端按顺序自动开始，"
                + "触发点接不了（客户端会拒）；要开章节用 `-> start 章节`",
                $"Line {t.SourceLine}: `-> accept {t.QuestAlias}` accepts a chapter quest — chapter quests are started by the server in order and a trigger point can't accept them (the client refuses); to start a chapter use `-> start chapter`"));
            return null;
        }
        return new Dictionary<string, object?> { ["action"] = "accept", ["id"] = q };
    }

    Dictionary<string, object?>? FinishField(DlgTrigger t, string q)
    {
        // 一整章：它的完成条件就是章节任务清单，编成写变量会被服务端整个换掉、整章坏掉
        if (QuestKinds.IsChapter(doc, q))
        {
            Errors.Add(L($"第 {t.SourceLine} 行：`-> finish {t.QuestAlias}` 完成的是一整章 —— 章节由它自己的章节任务带着走（最后一个做完它就完成），"
                + "直接完成会把章节的任务清单换掉、整章坏掉。要开章节用 `-> start`，要推剧情就完成那一章里的任务",
                $"Line {t.SourceLine}: `-> finish {t.QuestAlias}` completes a whole chapter — a chapter moves along with its own chapter quests (it completes when the last one is done); completing it directly replaces its quest list and breaks the whole chapter. To start a chapter use `-> start`; to move the story on, complete the quests in that chapter"));
            return null;
        }
        if (QuestKinds.VisitTargets(doc, q).Contains(ZoneId(doc, t))) return null;
        if (!QuestKinds.IsHandIn(doc, q))
        {
            var v = Ids.FinishVariable(q);
            Finished[q] = v;
            return new Dictionary<string, object?> { ["action"] = "finish", ["id"] = q, ["var"] = v };
        }
        Warnings.Add(L($"第 {t.SourceLine} 行：`-> finish {t.QuestAlias}` 是有真目标的任务：只在目标做完（可交）时替玩家交，"
            + "目标没做完不硬交",
            $"Line {t.SourceLine}: `-> finish {t.QuestAlias}` is a quest with real objectives: it's handed in for the player only once the objectives are done (ready to hand in), never forced before that"));
        HandIn.Add(q);
        return new Dictionary<string, object?> { ["action"] = "finish", ["id"] = q, ["handIn"] = true };
    }

    Dictionary<string, object?> FailField(DlgTrigger t, string q)
    {
        if (QuestKinds.IsChapter(doc, q) || QuestKinds.IsChapterTask(doc, q))
            Warnings.Add(L($"第 {t.SourceLine} 行：`-> fail {t.QuestAlias}` 让章节任务失败 —— 这条章节线会断在这里（允许，但要确定是剧情要的）",
                $"Line {t.SourceLine}: `-> fail {t.QuestAlias}` fails a chapter quest — this chapter line will break here (allowed, but make sure the story wants it)"));
        var v = Ids.FailVariable(q);
        Failed[q] = v;
        return new Dictionary<string, object?> { ["action"] = "fail", ["id"] = q, ["var"] = v };
    }
}
