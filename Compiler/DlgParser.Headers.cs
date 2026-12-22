using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 文件头 first / when / tab / actor / scene（怎么编见 NativeEmitter.Entry.cs 的 when / first、Build.Outputs 的 tab / scene）：
///   first   hello                            ← 只在「-> @start」的对话点第一次把人带进来时走这个节点
///   when    level>=2  standing>=0.2  -> vip  ← 按玩家等级 / 这家商人的好感换入口，写在前面的先匹配
///   tab     if 测试一=Success                 ← 任务在这些状态时商人页的「访问」才能点（不满足变灰）
///   actor   占位                              ← 不支持，只存着（读到给警告）
///   scene   visitapi_test_room                ← 作者自制的 3D 场景（auto = 按商人 id 找）
public partial class DlgParser
{
    /// `level` / `standing` 加 `>=` / `<=` 加数，可以写几个（同一行全部满足）
    static readonly Regex WhenCond = new(@"(level|standing)\s*(>=|<=)\s*([-+]?[\d.]+)", RegexOptions.Compiled);

    bool TakeExtraHeader(string key, string rest, int lineNo)
    {
        switch (key)
        {
            case "first": SetOnce(ref doc.First, rest.Trim(), lineNo, "first"); doc.FirstLine = lineNo; return true;
            case "actor":
                SetOnce(ref doc.Actor, rest.Trim(), lineNo, "actor");
                doc.ActorLine = lineNo;
                Warnings.Add(L($"第 {lineNo} 行：`actor` 5.0 不支持，已忽略", $"Line {lineNo}: `actor` isn't supported in 5.0; ignored"));
                return true;
            case "scene": SetOnce(ref doc.Scene, Unquote(rest.Trim()), lineNo, "scene"); doc.SceneLine = lineNo; return true;
            case "tab": TakeTab(rest.Trim(), lineNo); return true;
            case "when": TakeWhen(rest, lineNo); return true;
            default: return false;
        }
    }

    void SetOnce(ref string? field, string value, int lineNo, string key)
    {
        if (field != null) Errors.Add(L($"第 {lineNo} 行：`{key}` 只能写一行", $"Line {lineNo}: only one `{key}` line is allowed"));
        field = value;
    }

    /// 只认 `tab if 任务=状态[/状态]`
    void TakeTab(string rest, int lineNo)
    {
        if (doc.Tab != null) Errors.Add(L($"第 {lineNo} 行：`tab` 只能写一行", $"Line {lineNo}: only one `tab` line is allowed"));
        doc.TabLine = lineNo;
        if (!rest.StartsWith("if ")) { Errors.Add(L($"第 {lineNo} 行：`tab` 只认 `tab if 任务=状态[/状态]`", $"Line {lineNo}: `tab` only takes `tab if quest=status[/status]`")); return; }
        var (quest, statuses) = QuestStatuses.Split(rest[3..].Trim());
        doc.Tab = new DlgTab(quest, statuses ?? "Started");
    }

    /// `when <条件…> -> <节点>`
    void TakeWhen(string rest, int lineNo)
    {
        var arrow = rest.LastIndexOf("->", System.StringComparison.Ordinal);
        var target = arrow < 0 ? string.Empty : rest[(arrow + 2)..].Trim();
        if (arrow < 0 || target.Length == 0 || target.Contains(' ')) { Errors.Add(L($"第 {lineNo} 行：`when` 要写成 `when 条件… -> 节点`",
            $"Line {lineNo}: write `when` as `when condition… -> node`")); return; }

        var rule = new DlgWhen { Node = target, SourceLine = lineNo };
        var left = rest[..arrow];
        foreach (Match m in WhenCond.Matches(left))
        {
            var ok = double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v);
            if (!ok) { Errors.Add(L($"第 {lineNo} 行：`when` 的数「{m.Groups[3].Value}」不对", $"Line {lineNo}: the number “{m.Groups[3].Value}” in `when` is invalid")); return; }
            if (m.Groups[1].Value == "level" && v != System.Math.Floor(v)) { Errors.Add(L($"第 {lineNo} 行：等级要写整数 -> {m.Value}",
                $"Line {lineNo}: the level must be a whole number -> {m.Value}")); return; }
            // 等级编进条件时转成整数（NativeEmitter.Entry），超出范围会变成乱数
            if (m.Groups[1].Value == "level" && System.Math.Abs(v) > int.MaxValue) { Errors.Add(L($"第 {lineNo} 行：等级的数太大 -> {m.Value}",
                $"Line {lineNo}: the level is too large -> {m.Value}")); return; }
            rule.Conds.Add(new DlgWhenCond(m.Groups[1].Value, m.Groups[2].Value, v));
        }
        if (WhenCond.Replace(left, "").Trim().Length > 0 || rule.Conds.Count == 0)
        {
            Errors.Add(L($"第 {lineNo} 行：`when` 只认 `level>=N` / `level<=N` / `standing>=X` / `standing<=X` -> {left.Trim()}",
                $"Line {lineNo}: `when` only takes `level>=N` / `level<=N` / `standing>=X` / `standing<=X` -> {left.Trim()}"));
            return;
        }
        doc.WhenRules.Add(rule);
    }

    /// 文件头里指节点的几样、tab 的任务和状态
    void ValidateHeaders(HashSet<string> names)
    {
        if (doc.First != null && !names.Contains(doc.First)) Errors.Add(L($"第 {doc.FirstLine} 行：`first {doc.First}` 指向的节点不存在",
            $"Line {doc.FirstLine}: `first {doc.First}` points to a node that doesn't exist"));
        foreach (var w in doc.WhenRules)
            if (!names.Contains(w.Node)) Errors.Add(L($"第 {w.SourceLine} 行：`when` 指向的节点 <{w.Node}> 不存在", $"Line {w.SourceLine}: node <{w.Node}> that `when` points to doesn't exist"));
        if (doc.Tab == null) return;
        CheckQuest(doc.Tab.Quest, doc.TabLine, "tab");
        if (!QuestStatuses.TryParse(doc.Tab.Statuses, out _, out var bad))
            Errors.Add(L($"第 {doc.TabLine} 行：`tab` 的任务状态「{bad}」不认识（认 {string.Join(" / ", QuestStatuses.Names)} 或 0～10）",
                $"Line {doc.TabLine}: unknown quest status “{bad}” in `tab` (known: {string.Join(" / ", QuestStatuses.Names)} or 0–10)"));
    }
}
