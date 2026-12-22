using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 读新语法的 `.dlg`（写法见 README（中英）和编辑器的「使用说明」）：看不懂的一律报错指出行号，不猜、不静悄悄跳过。
/// 和转换器里读 4.1 旧语法的那个解析器故意分开，新语法独立演进。文件头 first / when / tab / actor / scene 在 DlgParser.Headers.cs，
/// 写错地方 / 漏进台词的检查在 DlgParser.Checks.cs，加话剧本在 DlgParser.Addon.cs。
public partial class DlgParser
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();

    static readonly Regex NodeLine = new(@"^<([^>]+)>\s*(.*)$", RegexOptions.Compiled);
    static readonly Regex Header = new(@"^(trader|start|quest|first|when|tab|actor|scene)\s+(.+)$", RegexOptions.Compiled);
    static readonly Regex TriggerLine = new(@"^(raid|hideout)\s+(.+)$", RegexOptions.Compiled);
    static readonly Regex Hex24 = new(@"^[0-9a-f]{24}$", RegexOptions.Compiled);

    DlgDocument doc = new();
    DlgNode? node;
    int locCounter;

    public DlgDocument Parse(string name, IReadOnlyList<string> lines)
    {
        doc = new DlgDocument { Name = name };
        node = null;
        locCounter = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i].TrimEnd();
            if (raw.Trim().Length == 0) continue;
            ParseLine(raw, i + 1);
        }

        Validate();
        return doc;
    }

    void ParseLine(string raw, int lineNo)
    {
        if (raw.TrimStart().StartsWith('#'))
        {
            node?.Lines.Add(new DlgLine { Kind = DlgKind.Comment, Text = raw, SourceLine = lineNo });
            return;
        }

        var nd = NodeLine.Match(raw);
        if (nd.Success) { TakeNode(nd.Groups[1].Value.Trim(), NoComment(nd.Groups[2].Value), lineNo); return; }

        // 头部和触发器只认行首没有缩进的，免得把台词里刚好以 raid 开头的句子当成触发器
        if (!char.IsWhiteSpace(raw[0]))
        {
            var h = Header.Match(raw);
            if (h.Success && node == null) { TakeHeader(h.Groups[1].Value, NoComment(h.Groups[2].Value), lineNo); return; }
            // `addon` 不带参数，Header 的正则认不到（DlgParser.Addon.cs）
            var ad = AddonHead.Match(raw);
            if (ad.Success && node == null) { TakeAddon(NoComment(ad.Groups[1].Value), lineNo); return; }

            var tg = TriggerLine.Match(raw);
            if (tg.Success && node == null) { TakeTrigger(tg.Groups[1].Value, NoComment(tg.Groups[2].Value), lineNo); return; }
            if (node != null) CheckHeadInNode(h.Success ? h.Groups[1].Value : ad.Success ? "addon" : tg.Success ? tg.Groups[1].Value : null, lineNo);
        }
        else CheckIndented(raw, lineNo);

        TakeText(raw, lineNo);
    }

    /// 节点里顶格写了文件头 / 触发器：只在第一个节点之前才认，写在节点里会悄悄变成一句台词（「raid Sandbox (4, 5, 6) r3」进了游戏、触发区少一个）。`actor` 本来就不生效，不管
    void CheckHeadInNode(string? key, int lineNo)
    {
        if (key == null || key == "actor") return;
        Errors.Add(L($"第 {lineNo} 行：节点里顶格写了 `{key} …` —— 文件头和触发器要写在第一个节点之前，写在这里会变成一句台词"
            + "（要是它本来就是台词，句首换个字）",
            $"Line {lineNo}: `{key} …` starts a line inside a node — header lines and trigger points go before the first node; here it becomes a line of dialogue (if it really is a line, start it with a different word)"));
    }

    /// 缩进后以 `-` / `>` / `<` 开头：选项、旁白、节点都要顶格，缩进了会被当成一句台词（「- 缩进的选项」原样进游戏）
    void CheckIndented(string raw, int lineNo)
    {
        var first = raw.TrimStart()[0];
        if (first is '-' or '>' or '<')
            Errors.Add(L($"第 {lineNo} 行：这一行缩进了，又以 `{first}` 开头 —— 选项（-）、旁白（>）、节点（<…>）都要顶格写，缩进了会被当成一句台词",
                $"Line {lineNo}: this line is indented and starts with `{first}` — options (-), narration (>) and nodes (<…>) must start at the very beginning of the line; indented, it's read as a line of dialogue"));
    }

    // ───────────────────────── 头部 ─────────────────────────

    void TakeHeader(string key, string rest, int lineNo)
    {
        // first / when / tab / actor / scene（DlgParser.Headers.cs）
        if (TakeExtraHeader(key, rest, lineNo)) return;
        var parts = SplitTokens(rest);
        switch (key)
        {
            // trader / start 写两行报错，不让后写的悄悄盖掉前面的
            case "trader" when parts.Count >= 2:
                if (doc.TraderLine != 0) Errors.Add(L($"第 {lineNo} 行：`trader` 只能写一行（第 {doc.TraderLine} 行已经写过）",
                    $"Line {lineNo}: only one `trader` line is allowed (line {doc.TraderLine} already has one)"));
                doc.TraderName = parts[0];
                doc.TraderId = parts[1];
                doc.TraderLine = lineNo;
                if (!Hex24.IsMatch(doc.TraderId)) Errors.Add(L($"第 {lineNo} 行：商人 id「{doc.TraderId}」不是 24 位小写十六进制", $"Line {lineNo}: trader id “{doc.TraderId}” is not 24 lower-case hex characters"));
                break;
            case "start" when parts.Count >= 1:
                if (doc.StartLine != 0) Errors.Add(L($"第 {lineNo} 行：`start` 只能写一行（第 {doc.StartLine} 行已经写过）",
                    $"Line {lineNo}: only one `start` line is allowed (line {doc.StartLine} already has one)"));
                doc.StartNode = parts[0];
                doc.StartLine = lineNo;
                break;
            case "quest" when parts.Count >= 2:
                if (!Hex24.IsMatch(parts[1])) { Errors.Add(L($"第 {lineNo} 行：任务 id「{parts[1]}」不是 24 位小写十六进制", $"Line {lineNo}: quest id “{parts[1]}” is not 24 lower-case hex characters")); break; }
                if (doc.Quests.ContainsKey(parts[0])) { Errors.Add(L($"第 {lineNo} 行：任务别名「{parts[0]}」声明了两次", $"Line {lineNo}: quest alias “{parts[0]}” is declared twice")); break; }
                doc.Quests[parts[0]] = parts[1];
                doc.QuestLines[parts[0]] = lineNo;
                break;
            default:
                Errors.Add(L($"第 {lineNo} 行：`{key}` 这行缺参数 -> {rest}", $"Line {lineNo}: the `{key}` line is missing arguments -> {rest}"));
                break;
        }
    }

    // ───────────────────────── 触发器 ─────────────────────────

    void TakeTrigger(string scope, string rest, int lineNo)
    {
        var t = new DlgTrigger { Scope = scope, SourceLine = lineNo, LocIndex = doc.Triggers.Count + 1 };

        var q = Regex.Match(rest, @"""([^""]*)""");
        if (q.Success) { t.Label = q.Groups[1].Value; rest = rest.Remove(q.Index, q.Length); }
        rest = TakePosition(t, rest, lineNo);

        // 空格、制表符都算分隔
        var leftovers = TakeWords(t, rest.Split(Blanks, StringSplitOptions.RemoveEmptyEntries), lineNo);

        if (t.Places.Count == 0) Errors.Add(L($"第 {lineNo} 行：触发器没写地图/区域名", $"Line {lineNo}: the trigger point has no map / area name"));
        if (leftovers.Count > 0) Errors.Add(L($"第 {lineNo} 行：触发器里有看不懂的词 -> {string.Join(' ', leftovers)}",
            $"Line {lineNo}: the trigger point has words that can't be read -> {string.Join(' ', leftovers)}"));
        t.Leftovers.AddRange(leftovers);
        doc.Triggers.Add(t);
    }

    /// 触发器行摘掉提示语和坐标以后的每个词，返回看不懂的词。同一种部件写两次（两个 if / done / zone / enter / 半径 / 去向 / 任务动作）、
    /// 开对话（`-> 节点`）和任务动作（`-> accept / finish / fail / start 任务`）写在同一行（一条线只做一件事）都报错：模型里留先写的，
    /// 后写的读进一个用完就扔的空壳、原文整截记进 Leftovers（编辑器见到它就整份只能看，ScriptRead.ReadHead）；撞了的那截也记进 seen，再写同种的照样报。auto / once 写两次不算
    List<string> TakeWords(DlgTrigger t, string[] words, int lineNo)
    {
        var leftovers = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);   // 部件 → 第一次写的原文
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            // 第一个认不出来的词就是地图名。逗号分隔可以写多张图（Sandbox,Sandbox_start）
            if (t.Places.Count == 0 && !w.StartsWith("->") && !Known(w))
            {
                t.Places.AddRange(w.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
                continue;
            }
            var at = i;
            var part = SinglePart(words, i);
            var again = part != null && seen.ContainsKey(part);
            // 另一种已经写过：开对话的点上又写任务动作，或者反过来
            var clash = !again && ((part == NodePart && seen.ContainsKey(QuestPart)) || (part == QuestPart && seen.ContainsKey(NodePart)));
            if (!TakeWord(again || clash ? new DlgTrigger() : t, words, ref i, lineNo)) { leftovers.Add(w); continue; }
            if (part == null) continue;
            var text = string.Join(' ', words[at..(i + 1)]);
            if (!again) seen[part] = text;
            if (!again && !clash) continue;
            Errors.Add(again ? L($"第 {lineNo} 行：触发器只能写一个 {part}（已经有「{seen[part]}」，又写了「{text}」）—— 删掉多的那个",
                $"Line {lineNo}: a trigger point can only have one {part} (it already has “{seen[part]}” and also “{text}”) — remove the extra one")
                : L($"第 {lineNo} 行：一条触发点只能做一件事 —— 开对话（`-> 节点`）和任务动作（`-> accept / finish / fail / start 任务`）"
                  + "不能写在同一行，分成两行写（坐标照抄就是同一个地方）",
                  $"Line {lineNo}: a trigger point can only do one thing — opening a dialogue (`-> node`) and a quest action (`-> accept / finish / fail / start quest`) can't share a line; write them as two lines (copy the coordinates and it's the same spot)"));
            t.Leftovers.Add(text);
        }
        return leftovers;
    }

    /// 认一个词，带参数的连参数一起吃掉（i 跟着往后挪）；认不出来返回 false
    bool TakeWord(DlgTrigger t, string[] words, ref int i, int lineNo)
    {
        switch (words[i])
        {
            case "->" when i + 1 < words.Length: TakeArrow(t, words, ref i); return true;
            case "auto": t.Auto = true; return true;
            case "once": t.Once = true; return true;
            case "if" when i + 1 < words.Length: t.If = words[++i]; return true;
            case "done" when i + 1 < words.Length: t.IfDone = words[++i]; return true;
            case "zone" when i + 1 < words.Length: t.ZoneName = words[++i]; return true;
            default: return TakeTimingOrRadius(t, words, ref i, lineNo);
        }
    }

    /// 节点去向、任务动作这两种部件在报错里的叫法（报重复时原样用）；TakeWords 也拿它们认「两种写在同一行」
    static string NodePart => L("去向 `-> 节点`", "destination `-> node`");
    static string QuestPart => L("任务动作 `-> accept / finish / fail / start`", "quest action `-> accept / finish / fail / start`");

    /// 这个词开头的是哪一种「一条触发器只认一个」的部件，返回报错里的叫法；地图、auto / once、看不懂的词返回 null。节点去向和任务动作各算一种
    /// （两种写在同一行由 TakeWords 另报）。⚠️ 认词的条件和 TakeWord / TakeArrow / TakeTimingOrRadius 一一对应，改那边要跟着改
    static string? SinglePart(string[] words, int i)
    {
        var w = words[i];
        var more = i + 1 < words.Length;
        if (w == "->" && more)
            return words[i + 1] is "accept" or "finish" or "fail" or "start" && i + 2 < words.Length ? QuestPart : NodePart;
        if (w is "if" or "done" or "zone" && more) return $"`{w}`";
        if (w.StartsWith("enter") && (w.Length > 5 || more)) return "`enter`";
        if (w.Length > 1 && w[0] == 'r' && double.TryParse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return L("半径 `r`", "radius `r`");
        return null;
    }

    static readonly char[] Blanks = [' ', '\t'];
    static readonly Regex PositionPart = new(@"\(\s*(-?[\d.]+)\s*,\s*(-?[\d.]+)\s*,\s*(-?[\d.]+)\s*\)", RegexOptions.Compiled);

    /// 半径 / 秒数的上限：再大就是写错了（`r1e308` 乘 2 当边长溢出成 ∞、整次编译抛异常；秒数写进 JSON 要转整数）。编辑器存盘前用同一个数先拦（ScriptSave）
    public const double MaxNumber = 1_000_000;

    /// `(x, y, z)`：摘出来记坐标，返回剩下的部分。数看不懂（`1..2`）报错、不抛异常，那一截记进 Leftovers —— 模型里没有坐标，编辑器改这一行会把它悄悄删掉
    string TakePosition(DlgTrigger t, string rest, int lineNo)
    {
        var pos = PositionPart.Match(rest);
        if (!pos.Success) return rest;
        var xyz = new[] { 1, 2, 3 }.Select(k => Num(pos.Groups[k].Value, lineNo)).ToList();
        if (xyz.All(v => v != null)) t.Position = (xyz[0]!.Value, xyz[1]!.Value, xyz[2]!.Value);
        else t.Leftovers.Add(pos.Value);
        return rest.Remove(pos.Index, pos.Length);
    }

    /// `enter 15s` / `enter15s` / `enter 2.5s` / `enter 0s` / `r3`，认出来返回 true。认出来、但数不收的（半径负数、秒数负数……）报错，
    /// 原文记进 Leftovers：模型里是空的，编辑器改这一行会把它悄悄删掉、错误也跟着没了
    bool TakeTimingOrRadius(DlgTrigger t, string[] words, ref int i, int lineNo)
    {
        var w = words[i];
        if (w.StartsWith("enter") && w.Length > 5) { t.EnterSeconds = Seconds(t, w, w[5..], lineNo); return true; }
        if (w == "enter" && i + 1 < words.Length) { t.EnterSeconds = Seconds(t, w + " " + words[i + 1], words[++i], lineNo); return true; }
        if (w.Length > 1 && w[0] == 'r' && double.TryParse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
        {
            // 负数编出负尺寸的盒子，NaN / ∞ 写不进 JSON、整次编译抛异常；太大的乘 2 溢出成 ∞
            if (double.IsFinite(r) && r >= 0 && r <= MaxNumber) t.Radius = r;
            else
            {
                Errors.Add(r > MaxNumber ? L($"第 {lineNo} 行：半径太大（最大 {MaxNumber}） -> {w}", $"Line {lineNo}: radius too large (max {MaxNumber}) -> {w}") : L($"第 {lineNo} 行：半径要写 0 以上的数 -> {w}",
                    $"Line {lineNo}: the radius must be a number of 0 or more -> {w}"));
                t.Leftovers.Add(w);
            }
            return true;
        }
        return false;
    }

    /// `enter` 的秒数：带不带 `s` 都行、可以带小数（`2.5s`）、可以是 0（`enter 0s` = 一开打就算），不能是负数。
    /// 不收的时候 raw（`enter -5s` 整截）记进 Leftovers，同 TakeTimingOrRadius
    double? Seconds(DlgTrigger t, string raw, string s, int lineNo)
    {
        var v = Num(s.EndsWith('s') ? s[..^1] : s, lineNo);
        if (v is < 0) Errors.Add(L($"第 {lineNo} 行：`enter` 的秒数不能是负数 -> {s}", $"Line {lineNo}: `enter` seconds can't be negative -> {s}"));
        else if (v is > MaxNumber) Errors.Add(L($"第 {lineNo} 行：`enter` 的秒数太大（最大 {MaxNumber}） -> {s}", $"Line {lineNo}: `enter` seconds too large (max {MaxNumber}) -> {s}"));
        if (v is >= 0 and <= MaxNumber) return v;
        t.Leftovers.Add(raw);
        return null;
    }

    /// 触发器里的数看不懂：报错带行号，不抛异常
    double? Num(string s, int lineNo)
    {
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)) return v;
        Errors.Add(L($"第 {lineNo} 行：数字看不懂 -> {s}", $"Line {lineNo}: can't read the number -> {s}"));
        return null;
    }

    static bool Known(string w) =>
        w is "auto" or "once" or "if" or "done" or "zone" or "enter" or "->" || w.StartsWith("enter") ||
        (w.Length > 1 && w[0] == 'r' && double.TryParse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out _));

    /// `-> start <章节>` / `-> accept <任务>` / `-> finish <任务>` / `-> fail <任务>` / `-> <节点>` / `-> @start`。
    /// `start` 是章节启动器：走进这个区域章节开始，编成一条原生的隐藏启动器任务（StarterEmitter），不是客户端强行接任务；
    /// accept / finish / fail 是触发点自己做的任务动作（ZoneEmitter.Quests.cs），一条线一个，和 `-> 节点` 不能写在同一行（见 TakeWords）
    static void TakeArrow(DlgTrigger t, string[] words, ref int i)
    {
        var next = words[++i];
        if (next is "accept" or "finish" or "fail" or "start" && i + 1 < words.Length)
        {
            t.QuestAction = next;
            t.QuestAlias = words[++i];
        }
        else t.TargetNode = next;
    }

    // ───────────────────────── 节点与台词 ─────────────────────────

    void TakeNode(string name, string rest, int lineNo)
    {
        if (doc.Nodes.Any(n => n.Name == name)) Errors.Add(L($"第 {lineNo} 行：节点 <{name}> 定义了两次", $"Line {lineNo}: node <{name}> is defined twice"));
        // 触发点提示语的译文在 .loc 里叫 `trigger.N`，节点的叫 `节点名.N`：节点叫 trigger 两边就撞在一起
        if (name == "trigger") Errors.Add(L($"第 {lineNo} 行：节点不能叫 `trigger` —— .loc 里 `trigger.N` 是触发点提示语的译文，换个名字",
            $"Line {lineNo}: a node can't be called `trigger` — in .loc files `trigger.N` holds the translations of trigger point prompts; pick another name"));
        node = new DlgNode { Name = name, SourceLine = lineNo };
        doc.Nodes.Add(node);
        locCounter = 0;
        if (rest.Length == 0) return;

        var mods = ReadModifiers(rest, out var leftover);
        if (leftover.Length > 0) Errors.Add(OldHead(name, leftover, lineNo) ?? L($"第 {lineNo} 行：节点 <{name}> 后面有看不懂的东西 -> {leftover}",
            $"Line {lineNo}: something after node <{name}> can't be read -> {leftover}"));
        if (mods.HasLineOnly) Errors.Add(L($"第 {lineNo} 行：节点 <{name}> 后面只认 `bg` / `bgm`，别的写在台词或选项上",
            $"Line {lineNo}: only `bg` / `bgm` can follow node <{name}>; put the rest on a line or an option"));
        CheckTwice(mods.Dups, lineNo, L($"节点 <{name}> 后面", $"the header of node <{name}>"));   // 两个 bg 之类（DlgParser.Checks.cs）
        CheckHeadMotion(mods, name, lineNo);   // 节点头写了 anim / voice（DlgParser.Checks.cs）
        // 写了两次的也算：模型里只放得下一个，编辑器改一下节点头另一个就没了；voice 模型里没地方放，同理
        node.HeadUnread = leftover.Length > 0 || mods.HasLineOnly || mods.Dups.Count > 0 || mods.Voice != null;
        node.Bg = mods.Bg;
        node.BgOnce = mods.BgOnce;
        node.Bgm = mods.Bgm;
        node.Anims = mods.Anims;
        if (mods.Bgm != null && NotWav(mods.Bgm, "BGM") is { } wav) Warnings.Add(L($"第 {lineNo} 行：{wav}", $"Line {lineNo}: {wav}"));
    }

    void TakeText(string raw, int lineNo)
    {
        if (node == null) { Errors.Add(OldHeader(raw, lineNo) ?? L($"第 {lineNo} 行：节点之外出现台词 -> {Trim(raw)}", $"Line {lineNo}: a line of dialogue outside any node -> {Trim(raw)}")); return; }

        var kind = raw.StartsWith('>') ? DlgKind.Narration
                 : raw.StartsWith('-') ? DlgKind.Choice
                 : DlgKind.Npc;
        var body = kind == DlgKind.Npc ? raw.Trim() : raw[1..].Trim();
        CheckLineStart(raw, lineNo);   // 单独一行 `-> 节点`、行首全角的 － ＞ ＜（DlgParser.Checks.cs）

        var line = new DlgLine { Kind = kind, SourceLine = lineNo, LocIndex = ++locCounter };
        var mods = ReadModifiers(body, out var text);
        line.Text = text.Trim();
        Fill(line, mods);
        // 选项上 `bg 图.png once`：once 先被当成「视频只播一次」吃掉了；图片（和 none）没有播一次，这个 once 是选项的「只出一次」
        if (kind == DlgKind.Choice && line.BgOnce && line.Bg != null && !NativeEmitter.IsVideo(line.Bg)) { line.BgOnce = false; line.Once = true; }

        if (line.Text.Length == 0)
            Errors.Add(L($"第 {lineNo} 行：这行没有文本", $"Line {lineNo}: this line has no text"));
        CheckTwice(line.Twice, lineNo, L("一行", "a line"));   // 同一种只认一个的修饰符写了两次（DlgParser.Checks.cs）
        CheckPlacement(line, mods);   // once / audio / bgm、条件和任务动作写错地方（DlgParser.Checks.cs）
        CheckMotion(line);            // anim / voice 写错地方、写多了、秒数不对（DlgParser.Checks.cs）
        // 旧版（4.1）的冒号 / 竖线写法；报了就不再叠报「没吃掉的指令词漏进台词」
        if (!CheckOldSyntax(line, line.Text.Length < body.Length)) CheckLeftover(line, mods);
        CheckWideEquals(line);        // 指令里写了全角等号
        CheckVarValues(line);         // set / ifvar 的值要是整数

        node.Lines.Add(line);
    }

    static void Fill(DlgLine line, Mods m)
    {
        line.Target = m.Target;
        line.Bg = m.Bg;
        line.BgOnce = m.BgOnce;
        line.Sets = m.Sets;
        line.Ifs = m.Ifs;
        line.IfNots = m.IfNots;
        line.IfVars = m.IfVars;
        line.IfDones = m.IfDones;
        line.Accepts = m.Accepts;
        line.Completes = m.Completes;
        line.SetStatuses = m.SetStatuses.Select(SplitStatus).ToList();
        line.Once = m.Once;
        line.Always = m.Always;
        line.Audio = m.Audio;
        line.Anims = m.Anims;
        line.Voice = m.Voice;
        line.VoiceSeconds = m.VoiceSeconds;
        line.Bgm = m.Bgm;
        line.Standing = m.Standing;
        line.HandoverQuest = m.Handover;
        line.IfItems = m.IfItems;
        line.IfItemsQuest = m.IfItemsQuest;
        line.ConfirmKey = m.ConfirmKey;
        line.ConfirmNo = m.ConfirmNo;
        line.Twice = m.Dups;
    }

    /// `任务=Fail` → (任务, "Fail")；没写 `=` 时状态是空串（核对时报错，见 CheckSetStatus）
    static (string, string) SplitStatus(string expr)
    {
        var (quest, status) = QuestStatuses.Split(expr);
        return (quest, status ?? string.Empty);
    }

    // ───────────────────────── 修饰符 ─────────────────────────

    sealed class Mods
    {
        public string? Target, Bg, Standing, Handover, IfItemsQuest, ConfirmKey, ConfirmNo, Audio, Bgm, Voice, VoiceSeconds;
        public bool BgOnce, IfItems, Once, Always;
        public List<(string, string)> Sets = new();
        public List<string> Ifs = new(), IfNots = new(), IfVars = new(), IfDones = new(), Accepts = new(), Completes = new(), SetStatuses = new(), Anims = new();
        /// 吃到的第一个（最靠近正文的）是单词指令、和正文之间只隔一个空格：英文台词结尾正好是 once / always 时会被误吃（见 CheckLeftover）
        public string? TightFlag;
        /// 只认一个的修饰符又吃到一个（见 One）：每多一个记一次关键字，报错用
        public List<string> Dups = new();

        /// 只能写在台词 / 选项上的（节点头写了要报错）
        public bool HasLineOnly =>
            Target != null || Standing != null || Handover != null || IfItems || ConfirmKey != null || Audio != null || Once || Always
            || Sets.Count + Ifs.Count + IfNots.Count + IfVars.Count + IfDones.Count + Accepts.Count + Completes.Count + SetStatuses.Count > 0;
    }

    /// 从行尾往前吃修饰符，剩下的就是文本。⚠️ 必须从后往前：台词里完全可能出现 `set` `if` 这种词，从前往后扫会把台词切断
    Mods ReadModifiers(string body, out string text)
    {
        var mods = new Mods();
        var tokens = Tokenize(body, out var starts);
        var end = tokens.Count;   // [0, end) 还没被吃掉
        while (end > 0 && TryEatOne(tokens, ref end, mods)) { }
        if (end > 0 && end < tokens.Count && tokens[end] is "once" or "always" or "ifitems"
            && starts[end] - (starts[end - 1] + tokens[end - 1].Length) == 1)
            mods.TightFlag = tokens[end];

        // ⚠️ 用原文的字符位置切出正文，不要把剩下的 token 拼回去 ——
        // 拼回去会把正文里的连续空格压成一个，等于偷偷改了台词。
        text = end >= tokens.Count ? body : body[..starts[end]].TrimEnd();
        return mods;
    }

    /// 按空格（和制表符）切词，starts 是每个词在原文里的起始下标（用来按字符位置切出正文）。⚠️ 两个坑：
    /// ① 引号内的空格不算分隔（不然 `bg "Hands up.png"` 被切成两半、整行报看不懂）；
    /// ② 不产生空词（连续两个空格出空词，倒序吃修饰符一撞上就停，`… 。  -> A  set route=1` 里的 `-> A` 原样留进台词）
    static List<string> Tokenize(string body, out List<int> starts)
    {
        var list = new List<string>();
        starts = new List<int>();
        var sb = new System.Text.StringBuilder();
        var inQuote = false;
        var tokenStart = -1;

        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '"') { inQuote = !inQuote; if (tokenStart < 0) tokenStart = i; sb.Append(c); continue; }
            // 制表符和空格一样算分隔
            if ((c == ' ' || c == '\t') && !inQuote)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); starts.Add(tokenStart); sb.Clear(); tokenStart = -1; }
                continue;
            }
            if (tokenStart < 0) tokenStart = i;
            sb.Append(c);
        }
        if (sb.Length > 0) { list.Add(sb.ToString()); starts.Add(tokenStart); }
        return list;
    }

    static bool TryEatOne(List<string> t, ref int end, Mods m)
    {
        if (end <= 0) return false;
        if (EatTimedVoice(t, ref end, m)) return true;
        if (EatFlag(t, ref end, m)) return true;
        return end >= 2 && EatPair(t, ref end, m);
    }

    /// 三段式 `voice 名字 秒数`（自己录的语音写明多长）：要先于两词指令认，不然秒数被当成名字、名字漏进台词。秒数存原文，范围在 CheckMotion 核
    static bool EatTimedVoice(List<string> t, ref int end, Mods m)
    {
        if (end < 3 || t[end - 3] != "voice" || !double.TryParse(t[end - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return false;
        m.Voice = One(m, m.Voice, "voice", Unquote(t[end - 2]));
        m.VoiceSeconds = t[end - 1];
        end -= 3;
        return true;
    }

    /// 单词指令：`once` / `always` / `ifitems`
    static bool EatFlag(List<string> t, ref int end, Mods m)
    {
        switch (t[end - 1])
        {
            // 尾巴上的 `once`：前面隔一个词是 bg 才是视频只播一次（`bg X.mp4 once`）；否则是选项只出一次
            case "once" when end >= 3 && t[end - 3] == "bg": m.BgOnce = true; break;
            case "once": m.Once = true; break;
            case "always": m.Always = true; break;
            // `ifitems` 可以不带任务，这时看同一行的 handover
            case "ifitems": m.IfItems = true; break;
            default: return false;
        }
        end--;
        return true;
    }

    /// 两词指令。if / ifnot / ifvar / done / set / setstatus / accept / complete / anim 收进列表、插到头上（从后往前吃，插头上才保持书写顺序）；
    /// accept / complete 一个选项各只能一个（多写的由 CheckSingle 报），anim 一句一个（CheckMotion 报）；
    /// 其余只认一个的（bg / audio / bgm / voice / standing / handover / ifitems 任务 / confirm / ->）走 One：写两个报错
    static bool EatPair(List<string> t, ref int end, Mods m)
    {
        var last = t[end - 1];
        switch (t[end - 2])
        {
            case "bg": m.Bg = One(m, m.Bg, "bg", Unquote(last)); break;
            case "audio": m.Audio = One(m, m.Audio, "audio", Unquote(last)); break;
            case "bgm": m.Bgm = One(m, m.Bgm, "bgm", Unquote(last)); break;
            case "voice": m.Voice = One(m, m.Voice, "voice", Unquote(last)); m.VoiceSeconds = null; break;
            case "anim": m.Anims.Insert(0, last); break;
            case "if": m.Ifs.Insert(0, last); break;
            case "ifnot": m.IfNots.Insert(0, last); break;
            case "ifvar": m.IfVars.Insert(0, last); break;
            case "done": m.IfDones.Insert(0, last); break;
            case "accept": m.Accepts.Insert(0, last); break;
            case "complete": m.Completes.Insert(0, last); break;
            case "setstatus": m.SetStatuses.Insert(0, last); break;
            case "standing": m.Standing = One(m, m.Standing, "standing", last); break;
            case "handover": m.Handover = One(m, m.Handover, "handover", last); break;
            case "ifitems": m.IfItems = true; m.IfItemsQuest = One(m, m.IfItemsQuest, "ifitems", last); break;
            case "->": m.Target = One(m, m.Target, "->", last); break;
            // 从后往前吃：`-> 是的去向  confirm 键 -> 否的去向`，走到这里时吃到的 Target 其实是「否」的去向。
            // 吃完把 Target 清掉，所以中间夹着 confirm 的两个 `->` 不算重复
            case "confirm": m.ConfirmKey = One(m, m.ConfirmKey, "confirm", last); m.ConfirmNo = m.Target; m.Target = null; break;
            case "set":
                var eq = last.IndexOf('=');
                if (eq <= 0) return false;
                m.Sets.Insert(0, (last[..eq], last[(eq + 1)..]));
                break;
            default: return false;
        }
        end -= 2;
        return true;
    }

    /// 只认一个的修饰符：这一行已经吃到过一个（写在后面的那个）又吃到一个，记进 Dups，解析完报错（CheckTwice）；值给新吃到的（写在前面的那个）
    static string One(Mods m, string? had, string key, string value)
    {
        if (had != null) m.Dups.Add(key);
        return value;
    }

    // ───────────────────────── 杂项 ─────────────────────────

    void Validate()
    {
        if (doc.TraderId.Length == 0) Errors.Add(L("文件里没有 `trader` 行", "The file has no `trader` line"));
        if (doc.Nodes.Count == 0) Errors.Add(L("文件里一个节点都没有", "The file has no nodes at all"));

        var names = new HashSet<string>(doc.Nodes.Select(n => n.Name));
        if (doc.StartNode != null && !names.Contains(doc.StartNode))
            Errors.Add(L($"第 {doc.StartLine} 行：`start {doc.StartNode}` 指向的节点不存在", $"Line {doc.StartLine}: `start {doc.StartNode}` points to a node that doesn't exist"));
        ValidateHeaders(names);

        foreach (var n in doc.Nodes)
            foreach (var l in n.Lines)
                ValidateLine(l, names);

        foreach (var t in doc.Triggers)
            ValidateTrigger(t, names);
        CheckEmptyTargets();   // 跳到一句台词都没有的节点（DlgParser.Checks.cs）
        CheckNpcLoops();       // NPC 台词互相跳成环
        ValidateAddon();       // 加话剧本（文件头 addon）的规矩（DlgParser.Addon.cs）
    }

    void ValidateTrigger(DlgTrigger t, HashSet<string> names)
    {
        // `-> @start` = 打开剧本入口；别的 @ 触发点不认
        if (t.TargetNode == "@start") { }
        else if (t.TargetNode != null && t.TargetNode.StartsWith('@'))
            Errors.Add(L($"第 {t.SourceLine} 行：触发器只认 `-> @start`（打开剧本入口），不认 `-> {t.TargetNode}`",
                $"Line {t.SourceLine}: a trigger point only takes `-> @start` (open the script's entry), not `-> {t.TargetNode}`"));
        else if (t.TargetNode != null && !names.Contains(t.TargetNode))
            Errors.Add(L($"第 {t.SourceLine} 行：触发器指向的节点 <{t.TargetNode}> 不存在", $"Line {t.SourceLine}: the trigger point's node <{t.TargetNode}> doesn't exist"));
        CheckQuest(t.QuestAlias, t.SourceLine, t.QuestAction ?? "quest");
        // 章节启动器靠「走到某处」完成：没坐标这一章永远开不了
        if (t.QuestAction == "start" && t.Position == null)
            Errors.Add(L($"第 {t.SourceLine} 行：`-> start` 的触发器必须有坐标 —— 章节启动器靠「走到某处」完成，没坐标这一章永远开不了",
                $"Line {t.SourceLine}: a `-> start` trigger point needs coordinates — a chapter starter completes by “walking to a spot”; without coordinates the chapter can never start"));
        CheckSameZone(t);   // 两个对话点同一个 zone、开的节点不一样（DlgParser.Checks.cs）
        CheckMaps(t);       // 地图名不在名单里
        if (t.If != null) CheckGate(t.If, t.SourceLine, "if");
        if (t.IfDone != null && t.If == null) Errors.Add(L($"第 {t.SourceLine} 行：触发器写了 `done` 却没写 `if`，不知道是哪条任务的目标",
            $"Line {t.SourceLine}: the trigger point has `done` but no `if`, so there's no telling which quest the objective belongs to"));
        // ⚠️ 开对话的点的区域 id 会进对话的起点表当键（NativeEmitter.StartPoints），SPT 要求键是 24 位十六进制：
        // 写了别的名字，服务端整份对话文件读不进来、这个商人的对话全没。接 / 完成 / 失败的点不进那张表，照样能写
        if (t.TargetNode != null && t.ZoneName != null && !Hex24.IsMatch(t.ZoneName))
            Errors.Add(L($"第 {t.SourceLine} 行：开对话的点不能写区域名 `zone {t.ZoneName}` —— 它会被当成对话的起点编号，服务端要 24 位十六进制，"
                + "不是的话这个商人整份对话都读不进来。开对话的点不用起名字，把 `zone …` 删掉",
                $"Line {t.SourceLine}: a dialogue trigger point can't have the zone name `zone {t.ZoneName}` — it's used as the dialogue's start point id, which the server needs as 24 hex characters, or this trader's whole dialogue fails to load. Dialogue trigger points don't need a name; remove `zone …`"));
    }

    /// 跨剧本跳转的目标在别的文件里，这里看不到，读进来以后 Build.CheckCrossScripts 再核对
    void ValidateLine(DlgLine l, HashSet<string> names)
    {
        if (l.Target != null && l.Target.StartsWith('@'))
        {
            if (!Builtins.Contains(l.Target))
                Errors.Add(L($"第 {l.SourceLine} 行：不认识的内置去向 `{l.Target}`（认 {string.Join(" / ", Builtins)}）",
                    $"Line {l.SourceLine}: unknown built-in destination `{l.Target}` (known: {string.Join(" / ", Builtins)})"));
        }
        else if (l.Target != null && !DlgDocument.TryCrossScript(l.Target, out _, out _) && !names.Contains(l.Target))
            Errors.Add(L($"第 {l.SourceLine} 行：跳转目标 <{l.Target}> 不存在", $"Line {l.SourceLine}: jump target <{l.Target}> doesn't exist"));
        if (l.ConfirmNo != null && !names.Contains(l.ConfirmNo))
            Errors.Add(L($"第 {l.SourceLine} 行：`confirm` 的「否」去向 <{l.ConfirmNo}> 不存在", $"Line {l.SourceLine}: the `confirm` “No” destination <{l.ConfirmNo}> doesn't exist"));
        if (l.IfItems && l.IfItemsQuest == null && l.HandoverQuest == null)
            Errors.Add(L($"第 {l.SourceLine} 行：`ifitems` 没写任务，同一行也没有 `handover`", $"Line {l.SourceLine}: `ifitems` names no quest and the line has no `handover` either"));
        CheckLineQuests(l);   // DlgParser.Checks.cs
    }

    /// 内置去向。`@tasks` 是 4.1.6 的写法，当 `@quests`
    public static readonly string[] Builtins = ["@close", "@leave", "@start", "@visit", "@trade", "@quests", "@tasks", "@services"];

    void CheckQuest(string? alias, int lineNo, string what)
    {
        if (alias == null) return;
        if (doc.Quests.ContainsKey(alias) || Hex24.IsMatch(alias)) return;
        Errors.Add(L($"第 {lineNo} 行：`{what} {alias}` 用了没声明的任务别名 —— 在文件头加一行 `quest {alias} <24位id>`",
            $"Line {lineNo}: `{what} {alias}` uses an undeclared quest alias — add a line `quest {alias} <24-char id>` to the header"));
    }

    public static string IfLeft(string expr)
    {
        var eq = expr.IndexOf('=');
        return eq < 0 ? expr : expr[..eq];
    }

    static List<string> SplitTokens(string s)
    {
        var list = new List<string>();
        foreach (var m in Regex.Matches(s, @"""([^""]*)""|(\S+)").Cast<Match>())
            list.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        return list;
    }

    /// 去掉行尾的注释（引号内的 `#` 不算）。⚠️ 只对头部 / 触发器 / 节点行用，台词行绝对不能用 —— 台词里完全可能出现 `#`（比如「#1 号目标」），切掉就改了剧情
    static string NoComment(string s)
    {
        var inQuote = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '"') { inQuote = !inQuote; continue; }
            if (s[i] == '#' && !inQuote) return s[..i].TrimEnd();
        }
        return s.Trim();
    }

    static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
    static string Trim(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
