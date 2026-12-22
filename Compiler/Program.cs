using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 命令行 dlgc：`.dlg` → 原生数据，打包时跑、不进运行时。编法在 Build（编辑器保存即编译也调它），这里只管命令行：任务、图都在剧本旁边找（提示记号只有编辑器给）。
/// 用法：dlgc <源.dlg>... -o <内容包目录> [--native ch] [--pack 包名] [--check] [--lang zh|en]（--pack 只有加话剧本要；--check 只检查不写文件，有错返回非 0；
/// --lang 报错用中文还是英文，不写 = 系统界面语言，见 Lang）。
/// 产出按内容包的目录结构写：<包>\dialogue\<名字>.json 原生对话（服务端灌进 templates.Dialogue）、<包>\zones\<名字>.json 触发区域（客户端取走）……全部见 Build.Outputs。
public static class Program
{
    public static int Main(string[] argv)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var opt = Options.Parse(argv);
        if (opt == null) { Usage(); return 2; }

        var failed = 0;
        foreach (var input in opt.Inputs) failed += Compile(input, opt) ? 0 : 1;

        if (failed > 0) Console.WriteLine(L($"\n{failed}/{opt.Inputs.Count} 个文件没编过。", $"\n{failed}/{opt.Inputs.Count} file(s) failed to build."));
        return failed == 0 ? 0 : 1;
    }

    static bool Compile(string input, Options opt)
    {
        Console.WriteLine($"=== {Path.GetFileName(input)}");
        var inp = BuildInputs.Beside(input, opt.NativeLang);
        inp.PackName = opt.PackName;
        var r = Build.One(input, inp);
        if (r.Errors.Count > 0)
        {
            Console.WriteLine(L($"  {r.Errors.Count} 个错误，没有产出：", $"  {r.Errors.Count} error(s), nothing written:"));
            foreach (var e in r.Errors) Console.WriteLine($"    ✗ {e}");
            return false;
        }
        foreach (var line in r.Report) Console.WriteLine(line);
        if (opt.CheckOnly) { Console.WriteLine(L("  --check：没有写文件", "  --check: no files written")); return true; }
        foreach (var (path, text) in r.Files) Write(Path.Combine(opt.OutDir, path), text);
        return true;
    }

    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        Console.WriteLine(L($"  写出 {path}  ({new FileInfo(path).Length / 1024.0:0.0} KB)", $"  wrote {path}  ({new FileInfo(path).Length / 1024.0:0.0} KB)"));
    }

    static void Usage() => Console.WriteLine(L(
        "用法: dlgc <源.dlg>... -o <内容包目录> [--native ch] [--pack 包名] [--check] [--lang zh|en]",
        "Usage: dlgc <source.dlg>... -o <content pack folder> [--native ch] [--pack <pack name>] [--check] [--lang zh|en]"));

    class Options
    {
        public List<string> Inputs = new();
        public string OutDir = string.Empty;
        public string NativeLang = "ch";
        /// `--pack 包名`：加话剧本（addon）的 id 要带包名（同编辑器传的包文件夹名），别的剧本不看它
        public string PackName = string.Empty;
        public bool CheckOnly;

        public static Options? Parse(string[] a)
        {
            var o = new Options();
            for (var i = 0; i < a.Length; i++)
                switch (a[i])
                {
                    case "-o" or "--out" when i + 1 < a.Length: o.OutDir = a[++i]; break;
                    case "--native" when i + 1 < a.Length: o.NativeLang = a[++i]; break;
                    case "--pack" when i + 1 < a.Length: o.PackName = a[++i]; break;
                    case "--check": o.CheckOnly = true; break;
                    case "--lang" when i + 1 < a.Length && a[i + 1] is "zh" or "en": Lang.Default = a[++i] == "en"; break;
                    default:
                        if (a[i].StartsWith('-')) return null;
                        o.Inputs.Add(a[i]);
                        break;
                }
            if (o.Inputs.Count == 0) return null;
            if (o.OutDir.Length == 0 && !o.CheckOnly) return null;
            return o.Inputs.All(File.Exists) ? o : null;
        }
    }
}
