using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 台词语音 `audio` 和节点 BGM `bgm`：原生用不上（原生语音靠 3D 商人身上的口型数据、按原版商人类型查；原生 music 只在事件对话屏放），
/// 所以和背景一样写进 media\*.json 交给客户端插件播：`"<台词id>": { …背景那几个键…, "voice": "第 1 句.wav", "bgm": "bgm_a.wav" }`。
/// voice / bgm 是原文件名，服务端 MediaRouter 按它在包的 audio\ 里找、加上带包名的 voiceUrl / bgmUrl 后转发；BGM 挂在节点第一句上（同提示记号）。
public partial class NativeEmitter
{
    readonly HashSet<string> checkedAudio = new(StringComparer.OrdinalIgnoreCase);

    /// 这一句 media 条目要加的语音 / BGM 键（没有就是空的）
    List<(string Key, object? Value)> SoundFields(Slot s, DlgLine l)
    {
        var list = new List<(string, object?)>();
        if (s.Kind == SlotKind.Say && l.Audio != null)
        {
            CheckAudio(l.Audio, l.SourceLine, L("语音", "voice"));
            list.Add(("voice", l.Audio));
        }
        if (s.Node.Bgm is { } bgm && firstSay.TryGetValue(s.Node.Name, out var first) && first == s)
        {
            CheckAudio(bgm, s.Node.SourceLine, "BGM");
            list.Add(("bgm", bgm));
        }
        return list;
    }

    /// 文件不在包的 `audio\` 里（路径跑出了 `audio\` 的也算）：警告、照编 —— 游戏里声音只从包的 `audio\` 发，没有就不响
    void CheckAudio(string file, int lineNo, string what)
    {
        if (doc.AudioDir == null || !checkedAudio.Add(file)) return;
        if (!InsideAudio(doc.AudioDir, file))
            Warnings.Add(L($"第 {lineNo} 行：{what}文件 `{file}` 不在包的 audio\\ 里，游戏里不会响", $"Line {lineNo}: {what} file `{file}` is not in the pack's audio\\ folder, so it won't play in game"));
    }

    /// 拼出来还在 audio\ 里、文件也在。写的是绝对路径（含 `C:x.wav` 这种盘符相对的）一律算不在：就算正好指着 audio\ 里的文件，
    /// 编辑器也不拷（拼出来还是源文件自己），玩家机器上更没有这个路径
    static bool InsideAudio(string dir, string file)
    {
        if (Path.IsPathRooted(file)) return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(dir, file));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// 写了 bgm、一句台词都没有的节点：永远不会响
    void WarnSilentBgm()
    {
        foreach (var n in doc.Nodes.Where(n => n.Bgm != null && !n.Lines.Any(Speakable)))
            Warnings.Add(L($"第 {n.SourceLine} 行：节点 <{n.Name}> 写了 bgm 却一句台词都没有，BGM 不会响", $"Line {n.SourceLine}: node <{n.Name}> has a bgm but no lines at all, so the BGM never plays"));
    }
}
