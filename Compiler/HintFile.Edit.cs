using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 一门语言的标题 / 正文（`  en: 标题 | 正文` 那一行）
public sealed class HintText
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
}

/// 一条提示，给编辑器的提示窗页看和改的样子（HintFile.Read 读出来，HintFile.Format 写回去）。
/// 任务（Gate / Quest）是文件里写的那个词：任务名或 24 位 id，不在这里换。
public sealed class HintEntry
{
    /// enter 进图 / place 走到某处 / quest 任务状态 / done 目标打勾 / talk 对话走到
    public string Kind { get; set; } = "enter";
    public List<string> Maps { get; set; } = new();
    public double? X { get; set; }
    public double? Y { get; set; }
    public double? Z { get; set; }
    /// place：多近（米）
    public double? Radius { get; set; }
    /// enter：能动了以后再等几秒（没写 / 0 = 不等）
    public double? Delay { get; set; }
    /// `if 任务=状态`：还要这条任务处在这些状态
    public string? Gate { get; set; }
    public List<string> GateStatus { get; set; } = new();
    public string? Quest { get; set; }
    public List<string> QuestStatus { get; set; } = new();
    public string? Condition { get; set; }
    public string? Trader { get; set; }
    public string? Node { get; set; }
    public bool Once { get; set; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    /// 别的语言：语言码 → 标题 / 正文
    public Dictionary<string, HintText> Tr { get; set; } = new();
}

/// .hints 文件里的一段：一条提示（hint，带着它的译文行）、看不懂的一条（bad，原文 + 哪里不对）、或者两条提示之间的备注和空行（text）。
/// Raw 是这一段的原文，一行一个；没改过的提示存盘时照抄它。
public sealed class HintBlock
{
    public string Type { get; set; } = "text";
    public List<string> Raw { get; set; } = new();
    public HintEntry? Hint { get; set; }
    public string? Error { get; set; }
    /// 这一段第一行在文件里的行号（从 1 数）
    public int Line { get; set; }
}

public sealed partial class HintFile
{
    /// 把一份 .hints 读成一段一段（编辑器的提示窗页用）。认法就是编译那一份（同一个 ParseHint），只是任务名不查任务库、原样留着；
    /// 一条提示里有任何一处写错（连同它的译文行）整条算 bad，原文不动
    public static List<HintBlock> Read(IReadOnlyList<string> lines) => new HintFile(lenient: true).Blocks(lines);

    List<HintBlock> Blocks(IReadOnlyList<string> lines)
    {
        var all = new List<HintBlock>();
        var loose = new List<string>();
        HintBlock? open = null;
        Def? def = null;
        var before = 0;
        void Close()
        {
            if (open != null) Finish(open, def, before);
            if (loose.Count > 0) all.Add(new HintBlock { Raw = loose.ToList() });
            loose.Clear();
        }
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i].TrimEnd();
            var t = raw.Trim();
            if (t.Length == 0 || t.StartsWith('#')) { loose.Add(lines[i]); continue; }
            var tr = TrLine.Match(raw);
            if (tr.Success && open != null)
            {
                // 夹在提示和它的译文之间的备注 / 空行跟着这条提示走
                open.Raw.AddRange(loose); loose.Clear(); open.Raw.Add(lines[i]);
                if (def != null) AddTranslation(def, tr.Groups[1].Value, tr.Groups[2].Value.Trim(), i + 1);
                continue;
            }
            Close();
            before = Errors.Count;
            open = new HintBlock { Type = "hint", Line = i + 1, Raw = { lines[i] } };
            all.Add(open);
            def = Begin(t, tr.Success, i + 1);
        }
        Close();
        return all;
    }

    /// 一段的第一行：`hint:` 行就解析；没处挂的译文行、别的看不懂的行记一条错（话同编译时）
    Def? Begin(string t, bool translation, int ln)
    {
        if (translation) return Error("", ln, L("这条译文前面没有能挂上的 hint: 行", "there's no hint: line above for this translation to belong to"));
        if (t.StartsWith("hint:", StringComparison.OrdinalIgnoreCase)) return ParseHint(t[5..].Trim(), "", ln);
        return Error("", ln, L("看不懂，要以 hint: 开头（译文行要缩进）", "can't read this; lines start with hint: (translation lines are indented)"));
    }

    void Finish(HintBlock block, Def? def, int errorsBefore)
    {
        if (def != null && Errors.Count == errorsBefore) { block.Hint = ToEntry(def); return; }
        block.Type = "bad";
        block.Error = string.Join(L("；", "; "), Errors.Skip(errorsBefore).Select(e => At(e.Line) + e.Why));
    }

    static HintEntry ToEntry(Def h) => new()
    {
        Kind = h.Kind == "raid" ? (h.Pos == null ? "enter" : "place") : h.Kind,
        Maps = h.Maps.ToList(),
        X = h.Pos?[0], Y = h.Pos?[1], Z = h.Pos?[2],
        Radius = h.Pos != null ? h.Radius : null,
        Delay = h.Enter > 0 ? h.Enter : null,
        Gate = h.GateQuest, GateStatus = h.GateStatus.ToList(),
        Quest = h.Quest, QuestStatus = h.QuestStatus.ToList(),
        Condition = h.Condition, Trader = h.Trader, Node = h.Node,
        Once = h.Once, Title = h.Title, Text = h.Text,
        Tr = h.Tr.ToDictionary(p => p.Key, p => new HintText { Title = p.Value.Title, Text = p.Value.Text })
    };

    /// 一条提示的标准写法：`hint:` 那一行 + 每门译文一行。能不能原样读回来不在这里保证（标题里带英文双引号之类），调用方写之前要再 Read 一遍核对
    public static List<string> Format(HintEntry e)
    {
        var text = Flat(e.Text);
        var lines = new List<string> { $"hint: {Head(e)} \"{Flat(e.Title)}\"" + (text.Length > 0 ? $" \"{text}\"" : "") };
        foreach (var (lang, t) in e.Tr)
        {
            var (title, body) = (Flat(t.Title), Flat(t.Text));
            if (title.Length == 0 && (body.Length == 0 || text.Length == 0)) continue;
            lines.Add($"  {lang.Trim().ToLowerInvariant()}: {title}" + (text.Length > 0 ? $" | {body}" : ""));
        }
        return lines;
    }

    static string Head(HintEntry e)
    {
        var maps = string.Join(',', e.Maps.Select(m => m.Trim()).Where(m => m.Length > 0));
        var gate = Word(e.Gate) is { Length: > 0 } g ? $" if {g}={States(e.GateStatus)}" : "";
        var once = e.Once ? " once" : "";
        return e.Kind switch
        {
            "enter" => $"raid {maps} enter{(e.Delay > 0 ? " " + Num(e.Delay) : "")}{gate}{once}",
            "place" => $"raid {maps} ({Num(e.X)}, {Num(e.Y)}, {Num(e.Z)}) dist {Num(e.Radius)}{gate}{once}",
            "quest" => $"quest {Word(e.Quest)}={States(e.QuestStatus)}{gate}",
            "done" => $"done {Word(e.Condition)}{gate}",
            _ => $"talk {Word(e.Trader)} {Word(e.Node)}{gate}"
        };
    }

    /// 一行按空格切词：任务名 / 商人 / 节点里的空白换成下划线（同 HintInputs.NameKey）
    static string Word(string? s) => string.IsNullOrWhiteSpace(s) ? "" : HintInputs.NameKey(s);
    static string States(List<string> s) => s.Count == 0 ? "Started" : string.Join('/', s);
    static string Num(double? v) => (v ?? 0).ToString("R", CultureInfo.InvariantCulture);
    /// 标题 / 正文写在一行里：换行写成 \n
    static string Flat(string? s) => (s ?? "").Trim().Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\n");
}
