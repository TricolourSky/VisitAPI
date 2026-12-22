using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VisitAPI.Compiler;

/// 「点访问走得到」的任务选项，写成 `talk\<名字>.json`，给客户端点亮商人卡上的金色电话和金色「访问」，Build 调。
/// 从剧本入口（start 和各条 when 的节点）顺着选项去向、抉择窗「否」的去处、跨剧本跳转走（跳过去的算在进门这家头上），收集接 / 交 / 上交的选项和
/// 选项出现时任务要处于的状态（NativeEmitter.QuestGates）；触发点后面的选项从访问走不到、不算，选项上别的条件不看。金色只亮 Counts 那几种，别的也收进表、标 `"badge": false`（剧情页的「对话」按钮要用）。
public class TalkEmitter(DlgDocument doc, NativeEmitter native, Func<string, (DlgDocument Doc, NativeEmitter Native)?> loadOther)
{
    sealed class Entry
    {
        public SortedSet<string> Status = new(StringComparer.Ordinal);
        public bool Badge;
    }

    /// 任务 id → 选项要求的状态（几条选项取并集）、亮不亮金色
    readonly SortedDictionary<string, Entry> found = new(StringComparer.Ordinal);
    readonly Dictionary<string, (DlgDocument Doc, NativeEmitter Native)?> others = new();

    /// 亮金色的任务数（报告里那行「金色访问」）
    public int Count => found.Count(kv => kv.Value.Badge);

    public List<object> Emit()
    {
        found.Clear();
        var seen = new HashSet<string>();
        var queue = new Queue<(DlgDocument Doc, NativeEmitter Native, string Node)>();
        // 没写 start 时入口是编号排第一的节点（= 文件里第一个，同 NativeEmitter.NumberingOrder）
        if ((doc.StartNode ?? doc.Nodes.FirstOrDefault()?.Name) is { } start) queue.Enqueue((doc, native, start));
        foreach (var w in doc.WhenRules) queue.Enqueue((doc, native, w.Node));
        while (queue.Count > 0)
        {
            var (d, n, name) = queue.Dequeue();
            var node = d.Nodes.FirstOrDefault(x => x.Name == name);
            if (node == null || !seen.Add(d.TraderId + ":" + name)) continue;
            foreach (var l in node.Lines) Visit(d, n, l, queue);
        }
        return found.Select(kv => (object)Row(kv.Key, kv.Value)).ToList();
    }

    static Dictionary<string, object?> Row(string quest, Entry e)
    {
        var row = new Dictionary<string, object?> { ["quest"] = quest, ["status"] = e.Status.ToList() };
        if (!e.Badge) row["badge"] = false;
        return row;
    }

    /// 一句：收下它接 / 交 / 上交的任务，再把它通向的节点（去向、抉择窗「否」、跨剧本跳转）排进队
    void Visit(DlgDocument d, NativeEmitter n, DlgLine l, Queue<(DlgDocument, NativeEmitter, string)> queue)
    {
        foreach (var (quest, status) in n.QuestGates(l))
        {
            if (!found.TryGetValue(quest, out var e)) found[quest] = e = new Entry();
            e.Status.UnionWith(status);
            e.Badge |= Counts(d, quest);
        }
        if (l.ConfirmNo != null) queue.Enqueue((d, n, l.ConfirmNo));
        if (l.Target == null || l.Target.StartsWith('@')) return;
        if (!DlgDocument.TryCrossScript(l.Target, out var trader, out var node)) { queue.Enqueue((d, n, l.Target)); return; }
        if (trader == d.TraderId) { queue.Enqueue((d, n, node)); return; }
        if (!others.TryGetValue(trader, out var other)) others[trader] = other = loadOther(trader);
        if (other is { } o) queue.Enqueue((o.Doc, o.Native, node));
    }

    /// 亮不亮金色：只有「只能在对话里接 / 交」的任务（`visitapi.dialogOnly`）和定时任务（AvailableForStart 带 availableAfter > 0）才亮。
    /// 定时任务到点由客户端 TimedTasks 直接开始，所以按它在对话里的选项状态（进行中）亮。别的不亮：比如选项在一整段对话中间的隐藏任务，
    /// 中途退出的话从访问根本回不去，亮了反而误导
    static bool Counts(DlgDocument d, string questId)
    {
        if (!d.QuestData.TryGetValue(questId, out var q)) return false;
        if (q.TryGetProperty("visitapi", out var v) && v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("dialogOnly", out var only) && only.ValueKind == JsonValueKind.True) return true;
        // 形状不对的任务（conditions 不是对象、条目不是对象）当没有，不抛异常
        if (!q.TryGetProperty("conditions", out var conds) || conds.ValueKind != JsonValueKind.Object
            || !conds.TryGetProperty("AvailableForStart", out var start) || start.ValueKind != JsonValueKind.Array) return false;
        return start.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("availableAfter", out var after)
            && after.ValueKind == JsonValueKind.Number && after.GetDouble() > 0);
    }
}
