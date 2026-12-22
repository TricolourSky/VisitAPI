using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace VisitAPI.Compiler;

/// 报错出中文还是英文：编辑器每个请求按网页界面语言设 Request，命令行按 `--lang` 设 Default，都没设就看系统界面语言（中文系统出中文，别的出英文）。
/// 编译器、转换器、编辑器后台共用这一份（转换器的 csproj 链它）。
public static class Lang
{
    static readonly AsyncLocal<bool?> request = new();

    /// 这一个请求要不要英文（编辑器后台按网页带来的 X-Lang 设，只管这一个请求）；null = 跟 Default。
    public static bool? Request { get => request.Value; set => request.Value = value; }

    /// 没有请求语言时用的（命令行的 `--lang`）；null = 跟系统界面语言。
    public static bool? Default { get; set; }

    /// 现在出英文。
    public static bool En => Request ?? Default ?? !SystemZh.Value;

    /// 按现在的语言挑一句：中文原文、英文。
    public static string L(string zh, string en) => En ? en : zh;

    /// 报错开头的行号：「第 N 行：」/「Line N: 」。
    public static string At(int line) => En ? $"Line {line}: " : $"第 {line} 行：";

    static readonly Regex Head = new(@"^(?:第 (\d+) 行：|Line (\d+): )", RegexOptions.Compiled);

    /// 报错开头的行号（中英两种都认）；没有回 0。
    public static int LineOf(string msg)
    {
        var m = Head.Match(msg);
        return m.Success && int.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, out var n) ? n : 0;
    }

    /// 去掉报错开头的行号（中英两种都认）。
    public static string NoLine(string msg) => Head.Replace(msg, "", 1);

    /// 系统界面语言是不是中文：Windows 问系统（dlgc / 编辑器都是 InvariantGlobalization，CultureInfo 拿不到），别的系统看 LC_ALL / LC_MESSAGES / LANG。
    static readonly Lazy<bool> SystemZh = new(() => OperatingSystem.IsWindows()
        ? (GetUserDefaultUILanguage() & 0x3FF) == 0x04
        : FirstEnv("LC_ALL", "LC_MESSAGES", "LANG").StartsWith("zh", StringComparison.OrdinalIgnoreCase));

    static string FirstEnv(params string[] names)
    {
        foreach (var n in names)
            if (Environment.GetEnvironmentVariable(n) is { Length: > 0 } v) return v;
        return "";
    }

    [DllImport("kernel32.dll")]
    static extern ushort GetUserDefaultUILanguage();
}
