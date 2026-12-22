using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.DlgConvert;

/// 把 4.1.6 的 `.dlg` 转成 5.0 新语法：母语一个 `.dlg` ＋ 每种译文一个 `.loc`。
/// 用法：dlgconvert <旧.dlg> -o <输出目录> [--quests <任务.json>]... [--native ch] [--lines N-M] [--lang zh|en]
/// `--quests` 可给多次，把 24 位任务 id 换成任务名（不给就留原始 id）；`--lines` 只转某几行（如 `--lines 1-177`），用来一段一段验；
/// `--lang` 报错和警告用中文还是英文，不写 = 系统界面语言（同 dlgc，见 Compiler\Lang.cs）。
/// 退出码：0 = 没警告；1 = 有警告（写法没认出来，原文留在输出里）；2 = 用法不对；3 = 有 5.0 做不到的写法，没写文件。
public static class Program
{
    public static int Main(string[] argv)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var opt = Options.Parse(argv);
        if (opt == null) { PrintUsage(); return 2; }

        var lines = File.ReadAllLines(opt.Input, new UTF8Encoding(false)).ToList();
        var total = lines.Count;
        if (opt.Range is { } r) lines = Slice(lines, r.From, r.To);

        var quests = new QuestAliases();
        foreach (var q in opt.QuestFiles) quests.Load(q);

        var parser = new OldDlgParser();
        var doc = parser.Parse(lines);
        if (parser.Errors.Count > 0) return Refuse(opt.Input, parser);

        Directory.CreateDirectory(opt.OutDir);
        var stem = Path.GetFileNameWithoutExtension(opt.Input);
        var writer = new NewDlgWriter(quests);

        var dlgPath = Path.Combine(opt.OutDir, stem + ".dlg");
        Write(dlgPath, writer.WriteDlg(doc));

        var written = new List<string> { dlgPath };
        foreach (var lang in doc.Languages.Where(l => l != opt.NativeLang))
        {
            var p = Path.Combine(opt.OutDir, $"{stem}.{lang}.loc");
            Write(p, writer.WriteLoc(doc, lang));
            written.Add(p);
        }

        // 比体积要拿实际读进来的那几行算，不能拿整个文件的大小 —— 否则 --lines 一截就全错
        var inBytes = Encoding.UTF8.GetByteCount(string.Join('\n', lines));
        // 写的时候发现的（anim 丢了之类）和读的时候的一起报，退出码一样算「有警告」
        parser.Warnings.AddRange(writer.Warnings);
        Report(opt, doc, parser, lines.Count, total, inBytes, written);
        return parser.Warnings.Count == 0 ? 0 : 1;
    }

    /// 有 5.0 做不到的写法（OldDlgParser.Errors）：一个文件都不写，退出码 3 —— 宁可不转，也不给一份悄悄变了样的剧本。
    static int Refuse(string input, OldDlgParser parser)
    {
        Console.WriteLine(L($"读入  {input}", $"read  {input}"));
        Console.WriteLine(L($"\n{parser.Errors.Count} 个错误，没有写文件：", $"\n{parser.Errors.Count} error(s), no files written:"));
        foreach (var e in parser.Errors) Console.WriteLine($"  ✗ {e}");
        foreach (var w in parser.Warnings) Console.WriteLine($"  ! {w}");
        return 3;
    }

    static List<string> Slice(List<string> lines, int from, int to) =>
        lines.Skip(Math.Max(0, from - 1)).Take(Math.Max(0, to - from + 1)).ToList();

    static void Write(string path, string text) =>
        File.WriteAllText(path, text.Replace("\r\n", "\n"), new UTF8Encoding(false));

    static void Report(Options opt, Document doc, OldDlgParser parser, int read, int total, long inBytes, List<string> written)
    {
        var outDlg = new FileInfo(written[0]).Length;
        Console.WriteLine(L($"读入  {opt.Input}", $"read  {opt.Input}"));
        Console.WriteLine(L($"      {read} 行（文件共 {total} 行），{KB(inBytes)}", $"      {read} lines (of {total} in the file), {KB(inBytes)}"));
        Console.WriteLine(L($"解析  商人 {doc.TraderName.Text} ({doc.TraderId}) · 入口 {doc.StartNode ?? "(无)"}"
            + $" · 触发器 {doc.Triggers.Count} 条 · 节点 {doc.Nodes.Count} 个"
            + $" · 台词 {doc.Nodes.Sum(n => n.Lines.Count(l => l.Kind != LineKind.Comment))} 句"
            + $" · 语言 {string.Join('/', doc.Languages)}",
            $"parsed  trader {doc.TraderName.Text} ({doc.TraderId}) · entry {doc.StartNode ?? "(none)"}"
            + $" · triggers {doc.Triggers.Count} · nodes {doc.Nodes.Count}"
            + $" · lines {doc.Nodes.Sum(n => n.Lines.Count(l => l.Kind != LineKind.Comment))}"
            + $" · languages {string.Join('/', doc.Languages)}"));
        Console.WriteLine(L($"写出  {written[0]}  {KB(outDlg)}   ← 母语源文件", $"wrote {written[0]}  {KB(outDlg)}   ← native-language source"));
        foreach (var p in written.Skip(1))
            Console.WriteLine($"      {p}  {KB(new FileInfo(p).Length)}");

        var shrink = inBytes == 0 ? 0 : 100 - 100.0 * outDlg / inBytes;
        Console.WriteLine(L($"源文件瘦了 {shrink:0}%（{KB(inBytes)} → {KB(outDlg)}）", $"source {shrink:0}% smaller ({KB(inBytes)} → {KB(outDlg)})"));

        if (parser.Warnings.Count == 0) { Console.WriteLine(L("没有警告。", "No warnings.")); return; }
        Console.WriteLine(L($"\n{parser.Warnings.Count} 条警告：", $"\n{parser.Warnings.Count} warning(s):"));
        foreach (var w in parser.Warnings) Console.WriteLine($"  ! {w}");
    }

    static string KB(long bytes) => $"{bytes / 1024.0:0.0} KB";

    static void PrintUsage() => Console.WriteLine(L(
        "用法: dlgconvert <旧.dlg> -o <输出目录> [--quests <任务.json>]... [--native ch] [--lines N-M] [--lang zh|en]",
        "Usage: dlgconvert <old.dlg> -o <output folder> [--quests <quests.json>]... [--native ch] [--lines N-M] [--lang zh|en]"));

    class Options
    {
        public string Input = string.Empty;
        public string OutDir = string.Empty;
        public List<string> QuestFiles = new();
        public string NativeLang = "ch";
        public (int From, int To)? Range;

        public static Options? Parse(string[] a)
        {
            var o = new Options();
            for (var i = 0; i < a.Length; i++)
                switch (a[i])
                {
                    case "-o" or "--out" when i + 1 < a.Length: o.OutDir = a[++i]; break;
                    case "--quests" when i + 1 < a.Length: o.QuestFiles.Add(a[++i]); break;
                    case "--native" when i + 1 < a.Length: o.NativeLang = a[++i]; break;
                    case "--lines" when i + 1 < a.Length: o.Range = ParseRange(a[++i]); break;
                    case "--lang" when i + 1 < a.Length && a[i + 1] is "zh" or "en": VisitAPI.Compiler.Lang.Default = a[++i] == "en"; break;
                    default:
                        if (o.Input.Length > 0 || a[i].StartsWith('-')) return null;
                        o.Input = a[i];
                        break;
                }
            if (o.Input.Length == 0 || o.OutDir.Length == 0 || !File.Exists(o.Input)) return null;
            return o;
        }

        static (int, int)? ParseRange(string s)
        {
            var p = s.Split('-', 2);
            if (p.Length == 2 && int.TryParse(p[0], out var f) && int.TryParse(p[1], out var t)) return (f, t);
            return int.TryParse(s, out var one) ? (one, one) : null;
        }
    }
}
