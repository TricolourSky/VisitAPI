using System.Linq;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.DlgConvert;

/// 读 4.1.6 的文件头 `first:` / `when:` / `tab:` / `actor:` / `scene:` / `quest 别名 = id`。
public partial class OldDlgParser
{
    static readonly Regex HeaderKey = new(@"^(first|when|tab|actor|scene):\s*(.*)$", RegexOptions.Compiled);
    static readonly Regex QuestAlias = new(@"^quest\s+(\S+)\s*=\s*(\S+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    /// when 的一个条件：`level` / `standing` 加 `>=` / `<=` 加数
    static readonly Regex WhenCond = new(@"(level|standing)\s*(>=|<=)\s*([-+\d.]+)", RegexOptions.Compiled);

    /// 第一个节点之前的这几种头。认出来返回 true
    bool TakeHeader(string raw, int lineNo)
    {
        var qa = QuestAlias.Match(raw.Trim());
        if (qa.Success) { doc.LocalQuests[qa.Groups[1].Value] = qa.Groups[2].Value; return true; }
        var m = HeaderKey.Match(raw.Trim());
        if (!m.Success) return false;
        var value = m.Groups[2].Value.Trim();
        switch (m.Groups[1].Value)
        {
            case "first": doc.First = value; break;
            case "scene": doc.Scene = value; break;
            case "actor": Warnings.Add(L($"第 {lineNo} 行：`actor:` 4.1.6 也只解析不生效，5.0 不支持，已丢弃",
                $"Line {lineNo}: `actor:` was only parsed in 4.1.6 and never took effect, and 5.0 doesn't support it; dropped")); break;
            case "tab": TakeTab(value, lineNo); break;
            case "when": TakeWhen(value, lineNo); break;
        }
        return true;
    }

    /// 只认 `tab: if <任务>=<状态>`（4.1.6 也只认这一种）；别的写法原样留成注释，不悄悄丢
    void TakeTab(string value, int lineNo)
    {
        if (value.StartsWith("if ")) { doc.Tab = value[3..].Trim(); return; }
        Warnings.Add(L($"第 {lineNo} 行：tab 只认 `tab: if <任务>=<状态>`，这行原样留成注释 -> {value}", $"Line {lineNo}: tab only takes `tab: if <quest>=<status>`; this line is kept as a comment -> {value}"));
        doc.HeaderComments.Add($"# 没认出来，原样保留: tab: {value}");
    }

    /// `when: level>=4 standing>=0.2 -> X` → 新语法 `level>=4  standing>=0.2  -> X`
    void TakeWhen(string value, int lineNo)
    {
        var w = Regex.Match(value, @"^(.*?)\s*->\s*(\S+)$");
        var conds = w.Success ? WhenCond.Matches(w.Groups[1].Value).Select(c => c.Groups[1].Value + c.Groups[2].Value + c.Groups[3].Value).ToList() : new();
        if (!w.Success || conds.Count == 0 || WhenCond.Replace(w.Groups[1].Value, "").Trim().Length > 0)
        {
            Warnings.Add(L($"第 {lineNo} 行：when 看不懂，原样留成注释 -> {value}", $"Line {lineNo}: can't read the when line; kept as a comment -> {value}"));
            doc.HeaderComments.Add($"# 没认出来，原样保留: when: {value}");
            return;
        }
        doc.When.Add($"{string.Join("  ", conds)}  -> {w.Groups[2].Value}");
    }
}
