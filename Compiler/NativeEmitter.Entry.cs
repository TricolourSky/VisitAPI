using System.Collections.Generic;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 入口路由：文件头 `when` / `first`。照原版的分流法：状态号上挂几句无字 NPC 行当路由（原版 81 句，动作只有 SetVariable；原生 NPC 行不等玩家、一闪而过），
/// 条件可以是好感（原生 TraderReputation，看本剧本商人）或等级（原生对话没有玩家等级条件，读 LevelVariable，客户端每次开对话前写成玩家等级）。
/// when 占 0 号（主菜单访问、`@start`、没登记起点的对话点都从 0 号进，所以都走路由）；first 排在所有号后面，只对 `-> @start` 的对话点生效。
public partial class NativeEmitter
{
    /// 入口：主菜单访问、`@start`、没登记起点的对话点都从这里进（start 节点；写了 when 就是 when 的路由）
    const int EntryState = 0;
    int firstState = -1;

    bool HasWhen => doc.WhenRules.Count > 0;

    /// 路由那几句无字 NPC 行共用一条字幕，各语言都是空串（原版 66 句无字行就是 ""）
    string RouterTextId => Ids.Make("text", doc.IdName, "__router");

    /// `when level…` 读的变量：客户端开对话前写成玩家等级（Profile 档，所有剧本共用这一个）
    public static string LevelVariable => Ids.Make("var", "visitapi", "playerLevel");

    string FirstVariable => Ids.Make("var", "first", doc.IdName);

    /// 没写 when 时的入口节点（`start`，没写 start 就是编号排第一的那个）
    string StartNodeName => NumberingOrder().First().Name;

    /// when 的路由：0 号上几句无字 NPC 行，第 k 句 = 第 k 条成立、前面的都不成立 → 去它的节点；最后一句 = 都不成立 → 去 start（几句的条件互斥）
    IEnumerable<Dictionary<string, object?>> RouterLines()
    {
        if (!HasWhen || TooManyWhenGroups()) yield break;
        // 「前面各条都不成立」：OR 展开成几个子组（每个子组从前面每条规则里各挑一个不成立的条件）
        var negations = new List<List<object>> { new() };
        for (var k = 0; k <= doc.WhenRules.Count; k++)
        {
            var last = k == doc.WhenRules.Count;
            var target = last ? StartNodeName : doc.WhenRules[k].Node;
            var own = last ? new List<object>() : doc.WhenRules[k].Conds.Select(c => (object)WhenCond(c, false)).ToList();
            var groups = negations.Select(n => new List<object> { StateCond(EntryState) }.Concat(n).Concat(own).ToList());
            var seed = $"{doc.IdName}:when:{k}";
            yield return RouterLine($"__when.{k}", Groups(groups), [Goto(seed, nodeStart[target])]);
            if (!last) negations = negations.SelectMany(n => doc.WhenRules[k].Conds.Select(c => n.Append((object)WhenCond(c, true)).ToList())).ToList();
        }
    }

    /// 入口路由展开前先数组数：第 k 条 when 后面那句路由要「前面各条都不成立」，组数 = 前面各条的条件数相乘。超过上限报错、回 true（不展开）
    bool TooManyWhenGroups()
    {
        long groups = 1;
        foreach (var w in doc.WhenRules)
        {
            groups *= w.Conds.Count;
            if (groups <= MaxSplit) continue;
            Errors.Add(L($"第 {w.SourceLine} 行：写到这条 `when`，入口要展开成 {groups} 组条件（上限 {MaxSplit}）—— "
                + "原生条件没有「或」，每条带几个条件的 `when` 都让后面翻倍；少写几条，或每条只写一个条件",
                $"Line {w.SourceLine}: up to this `when`, the entry has to expand into {groups} condition groups (limit {MaxSplit}) — stock conditions have no “or”, so every `when` with several conditions doubles what follows; write fewer of them, or one condition each"));
            return true;
        }
        return false;
    }

    /// first 的路由：F 号上两句无字 NPC 行，这份档案没来过 → 记一笔、去 first 节点；来过 → 去 0 号（入口）
    IEnumerable<Dictionary<string, object?>> FirstLines()
    {
        if (firstState < 0) yield break;
        if (!doc.Triggers.Any(t => t.TargetNode == "@start"))
            Warnings.Add(L($"第 {doc.FirstLine} 行：`first {doc.First}` 没有用处：它只对 `-> @start` 的对话点生效，这份剧本里没有",
                $"Line {doc.FirstLine}: `first {doc.First}` does nothing: it only applies to `-> @start` dialogue trigger points, and this script has none"));
        var v = FirstVariable;
        var seed = $"{doc.IdName}:first";
        yield return RouterLine("__first.new", Group([StateCond(firstState), VarIs(v, "==", 0)]),
            [SetVar(v, 1, "Profile", seed, "first"), Goto(seed + ":new", nodeStart[doc.First!])]);
        yield return RouterLine("__first.seen", Group([StateCond(firstState), VarIs(v, "!=", 0)]), [Goto(seed + ":seen", EntryState)]);
    }

    /// 一句无字 NPC 行（照原版 81 句的样子：说话人是本商人、字幕空串、只有跳转动作）
    Dictionary<string, object?> RouterLine(string tag, Dictionary<string, object?> trigger, List<object> actions) => new()
    {
        ["Id"] = Ids.Make("line", doc.IdName, tag),
        ["DialogSide"] = "Npc",
        ["IconType"] = "DialogBubble",
        ["ConfirmationKey"] = null,
        ["AnimationData"] = Silent(RouterTextId),
        ["Actions"] = actions,
        ["Trigger"] = trigger,
        ["TraderId"] = doc.TraderId
    };

    /// `level>=N` / `standing<=X` → 原生条件；negate = 取它的反（>= 反 <，<= 反 >）
    Dictionary<string, object?> WhenCond(DlgWhenCond c, bool negate)
    {
        var op = negate ? (c.Op == ">=" ? "<" : ">") : c.Op;
        if (c.Field == "level") return VarIs(LevelVariable, op, (int)c.Value);
        return new Dictionary<string, object?>
        {
            ["TraderId"] = doc.TraderId,
            ["Operator"] = op,
            ["ReputationValue"] = c.Value,
            ["type"] = "TraderReputation"
        };
    }
}
