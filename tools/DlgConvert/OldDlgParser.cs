using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.DlgConvert;

/// 读 4.1.6 的 `.dlg`（文件头 first / when / tab / actor / scene / `quest 别名 = id` 在 OldDlgParser.Headers.cs）。
/// 原则：不认识的一律原样留着（存进 Trigger.Unparsed 或当普通文本）—— 宁可输出一行看着别扭的，也不偷偷吃掉剧情。
public partial class OldDlgParser
{
    public List<string> Warnings { get; } = new();
    /// 5.0 做不到、不能悄悄丢的写法（触发器的 radius / hit / free / door、不写状态的 setstatus）：有错就不转（dlgconvert 退出码 3，编辑器的转换也不写文件）
    public List<string> Errors { get; } = new();

    /// 译文行：4.1.6 认的 17 种语言码（含 es-mx），匹配 Trim 后的整行、不要求缩进
    static readonly Regex LocLine = new(@"^(ch|cz|en|es|es-mx|fr|ge|hu|it|jp|kr|pl|po|ro|ru|sk|tu):\s?(.*)$", RegexOptions.Compiled);
    static readonly Regex NodeLine = new(@"^<([^>]+)>\s*(.*)$", RegexOptions.Compiled);
    static readonly Regex TraderLine = new(@"^trader:\s*(\S+)\s*(?:""([^""]*)"")?", RegexOptions.Compiled);
    static readonly Regex BgPart = new(@"^(.+?)(\s+once)?$", RegexOptions.Compiled);

    Document doc = new();
    Node? node;
    Localized? pendingLoc;   // 上一条可本地化的东西，译文行往它身上挂
    int locCounter;

    public Document Parse(IReadOnlyList<string> lines)
    {
        doc = new Document();
        node = null;
        pendingLoc = null;
        locCounter = 0;

        for (var i = 0; i < lines.Count; i++) ParseLine(lines[i], i + 1);
        foreach (var n in doc.Nodes) PlaceJump(n);
        return doc;
    }

    /// 认一行（同 4.1.6）：整行先 Trim 再认，缩进不影响行型；`#` 和 `//` 在哪都是注释、不占句子编号（不然后面 `.loc` 的键整体错位）。
    /// 节点里的空行、注释不截断译文的归属；文件头里截断（4.1.6 文件头的空行 / 注释是「原样行」）。
    void ParseLine(string raw, int lineNo)
    {
        var line = raw.Trim();
        if (line.Length == 0) { if (node == null) pendingLoc = null; return; }
        if (line[0] == '#' || line.StartsWith("//")) { TakeComment(line); return; }

        var loc = LocLine.Match(line);
        if (loc.Success) { TakeLoc(loc.Groups[1].Value, loc.Groups[2].Value.Trim(), lineNo); return; }

        if (line.StartsWith("trader:")) { TakeTrader(line, lineNo); return; }
        if (line.StartsWith("start:")) { doc.StartNode = line[6..].Trim(); pendingLoc = null; return; }
        if (line.StartsWith("trigger:")) { TakeTrigger(line[8..].Trim(), lineNo); return; }
        if (node == null && TakeHeader(line, lineNo)) { pendingLoc = null; return; }

        var nd = NodeLine.Match(line);
        if (nd.Success) { TakeNode(nd.Groups[1].Value.Trim(), nd.Groups[2].Value.Trim(), lineNo); return; }

        TakeText(line, lineNo);
    }

    void TakeLoc(string lang, string text, int lineNo)
    {
        if (pendingLoc == null) { Warnings.Add(L($"第 {lineNo} 行：译文行前面没有可挂的文本，已丢弃 -> {text}", $"Line {lineNo}: a translation line with no text before it to attach to; dropped -> {text}")); return; }
        // 空译文不算（4.1.6 游戏里也退回原文），不写进 .loc
        if (text.Length == 0) { Warnings.Add(L($"第 {lineNo} 行：{lang} 译文是空的，已跳过（游戏里这句用英文 / 原文）",
            $"Line {lineNo}: the {lang} translation is empty; skipped (the game shows this line in English / the original)")); return; }
        pendingLoc.Loc[lang] = text;
        if (!doc.Languages.Contains(lang)) doc.Languages.Add(lang);
    }

    /// 5.0 只认 `#` 注释：`// 注释` 写出去时换成 `# 注释`（原样写出去 dlgc 会当成一句台词）
    void TakeComment(string line)
    {
        var text = line.StartsWith("//") ? "#" + line[2..] : line;
        if (node == null) { doc.HeaderComments.Add(text); pendingLoc = null; return; }
        node.Lines.Add(new Line { Kind = LineKind.Comment, Text = new Localized { Text = text } });
    }

    void TakeTrader(string raw, int lineNo)
    {
        var m = TraderLine.Match(raw);
        // 看不懂的 trader 行不进输出（写出去的 trader 行是空的），警告照实说「已丢弃」
        if (!m.Success) { Warnings.Add(L($"第 {lineNo} 行：trader 行看不懂，已丢弃 -> {raw}", $"Line {lineNo}: can't read the trader line; dropped -> {raw}")); pendingLoc = null; return; }
        doc.TraderId = m.Groups[1].Value;
        doc.TraderName = new Localized { Text = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value };
        pendingLoc = doc.TraderName;
    }

    /// 节点头 `<节点> bg: X.png | bgm: theme.ogg | anim: y`：几个键用 ` | ` 隔开（`<节点> | bg: x` 也认）；`anim` 4.1.6 也只解析不生效，丢掉并警告。
    void TakeNode(string name, string rest, int lineNo)
    {
        node = new Node { Name = name };
        doc.Nodes.Add(node);
        locCounter = 0;
        pendingLoc = null;
        foreach (var seg in rest.TrimStart('|', ' ').Split(" | ", StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()))
        {
            var colon = seg.IndexOf(':');
            var key = colon < 0 ? seg : seg[..colon].Trim();
            var value = colon < 0 ? string.Empty : seg[(colon + 1)..].Trim();
            if (key == "bg" && value.Length > 0)
            {
                var bg = BgPart.Match(value);
                node.Bg = bg.Groups[1].Value.Trim();
                node.BgOnce = bg.Groups[2].Success;
            }
            else if (key == "bgm" && value.Length > 0) node.Bgm = value;
            else if (key == "anim") Warnings.Add(L($"第 {lineNo} 行：节点 <{name}> 的 `anim:` 4.1.6 也只解析不生效，5.0 不支持，已丢弃",
                $"Line {lineNo}: `anim:` on node <{name}> was only parsed in 4.1.6 and never took effect, and 5.0 doesn't support it; dropped"));
            // 看不懂的那一截不写进节点头（也不留成注释），警告照实说「已丢弃」
            else Warnings.Add(L($"第 {lineNo} 行：节点 <{name}> 后面跟了看不懂的东西，已丢弃 -> {seg}", $"Line {lineNo}: node <{name}> is followed by something that can't be read; dropped -> {seg}"));
        }
    }

    /// 台词行：`> 旁白` / `NPC 台词` / `- 选项 -> 目标`，后面可跟 `| 修饰符, 修饰符`；单独一行 `-> X` 是节点末尾跳转。
    void TakeText(string raw, int lineNo)
    {
        if (node == null) { Warnings.Add(L($"第 {lineNo} 行：节点之外出现文本，已丢弃 -> {raw}", $"Line {lineNo}: text outside any node; dropped -> {raw}")); return; }
        // 先认 `->` 再认选项：4.1.6 里 `-> X` 不是选项，是「这一屏播完自动切到 X」
        if (raw.StartsWith("->")) { TakeJump(raw[2..].Trim(), lineNo); return; }

        var kind = raw.StartsWith('>') ? LineKind.Narration
                 : raw.StartsWith('-') ? LineKind.Choice
                 : LineKind.Npc;
        var body = kind == LineKind.Npc ? raw : raw[1..].Trim();

        var (text, mods) = SplitModifiers(body);
        foreach (var m in mods) StatuslessSetStatus(m, lineNo);
        var line = new Line { Kind = kind, Modifiers = mods, LocIndex = ++locCounter };

        if (kind == LineKind.Choice)
        {
            var (choiceText, target) = SplitTarget(text);
            line.Text.Text = choiceText;
            line.Target = target;
        }
        else line.Text.Text = text;

        node.Lines.Add(line);
        pendingLoc = line.Text;
    }

    /// 4.1.6 节点体里单独一行 `-> X`（这一屏播完自动切到 X）：先记在节点上，整份读完再挂到句子上（PlaceJump）；写两个用后一个（同 4.1.6）。
    void TakeJump(string target, int lineNo)
    {
        if (node!.JumpTo != null) Warnings.Add(L($"第 {lineNo} 行：节点 <{node.Name}> 写了两个末尾跳转，用后面这个（4.1.6 同）",
            $"Line {lineNo}: node <{node.Name}> has two end jumps; the later one is used (as in 4.1.6)"));
        node.JumpTo = target;
        node.JumpLine = lineNo;
        pendingLoc = null;   // `->` 之后没东西可翻
    }

    /// 末尾跳转挂到哪一句（5.0 旁白 / 台词带去向 = 说完自动跳）：没选项 = 最后一句旁白 / 台词；有选项 = 最后一句台词
    /// （台词后面的旁白是选完才播的尾声，挂上去会被选项的去向盖掉），这时选项和 4.1.6 一样不出现，警告一句；一句都没有就补一句「……」。
    /// 不是本剧本真节点的（`@xxx`、跨剧本、不存在的）4.1.6 当没写，这里同样丢掉并警告。
    void PlaceJump(Node n)
    {
        if (n.JumpTo == null) return;
        if (doc.Nodes.All(x => x.Name != n.JumpTo))
        {
            Warnings.Add(L($"第 {n.JumpLine} 行：节点 <{n.Name}> 的末尾跳转 `-> {n.JumpTo}` 不是本剧本的节点，4.1.6 游戏里也当没写，已丢弃",
                $"Line {n.JumpLine}: the end jump `-> {n.JumpTo}` of node <{n.Name}> isn't a node of this script; 4.1.6 ignored it in game as well; dropped"));
            return;
        }
        var choices = n.Lines.Any(l => l.Kind == LineKind.Choice);
        var holder = choices ? n.Lines.LastOrDefault(l => l.Kind == LineKind.Npc)
                             : n.Lines.LastOrDefault(l => l.Kind is LineKind.Npc or LineKind.Narration);
        holder ??= AddEllipsis(n, choices);
        holder.Target = n.JumpTo;
        if (choices)
            Warnings.Add(L($"第 {n.JumpLine} 行：节点 <{n.Name}> 既有末尾跳转又有选项 —— 4.1.6 播完就跳、选项不会出现；"
                + "转出来跳转挂在最后一句台词上，选项照样不出现（台词后面的旁白也不播了），对一下是不是要这样",
                $"Line {n.JumpLine}: node <{n.Name}> has both an end jump and options — 4.1.6 jumps once it has played, so the options never show; "
                + "converted, the jump goes on the last trader line, so the options still don't show (and narration after that line no longer plays); check that this is what you want"));
    }

    /// 补一句「……」台词（放在选项前面），再把节点里的句子重新编号 —— `.loc` 的键按编译器数句子的顺序来，插在中间不重编就错位
    static Line AddEllipsis(Node n, bool choices)
    {
        var line = new Line { Kind = LineKind.Npc, Text = new Localized { Text = "……" } };
        n.Lines.Insert(choices ? n.Lines.FindIndex(l => l.Kind == LineKind.Choice) : n.Lines.Count, line);
        var k = 0;
        foreach (var l in n.Lines.Where(l => l.Kind != LineKind.Comment)) l.LocIndex = ++k;
        return line;
    }

    /// `文本 | a: 1, b: 2, always` → (文本, [a=1, b=2, always])：第一个 `|` 后面是修饰符，几个键用 `,` 或 ` | ` 隔开都认（`> 文字 | bg: a.png | audio: b.ogg`）。
    static (string Text, List<Modifier> Mods) SplitModifiers(string body)
    {
        var bar = body.IndexOf('|');
        if (bar < 0) return (body.Trim(), new List<Modifier>());

        var text = body[..bar].Trim();
        var mods = new List<Modifier>();
        foreach (var part in body[(bar + 1)..].Split('|', ',').Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            var colon = part.IndexOf(':');
            if (colon < 0) { mods.Add(new Modifier(part, null)); continue; }
            mods.Add(new Modifier(part[..colon].Trim(), part[(colon + 1)..].Trim()));
        }
        return (text, mods);
    }

    /// `文本 -> 目标` → (文本, 目标)
    static (string Text, string? Target) SplitTarget(string text)
    {
        var arrow = text.IndexOf("->", StringComparison.Ordinal);
        if (arrow < 0) return (text.Trim(), null);
        return (text[..arrow].Trim(), text[(arrow + 2)..].Trim());
    }

    /// 触发器：旧语法把一堆可选词按空格堆在一行，逐词吃，吃不掉的塞进 Unparsed。形如
    /// `raid Sandbox enter 15 accept <id>` · `raid Sandbox (x,y,z) node X dist 3 once auto if <id>=Started` · `hideout 区域 (x,y,z) node X if <id>=AvailableForFinish "按钮文字"`
    void TakeTrigger(string raw, int lineNo)
    {
        var t = new Trigger();
        var rest = raw;

        // 先把带引号的按钮文字摘出来。
        // ⚠️ 不能锚在行尾：按钮文字可以写在最后，也可以夹在中间（`… (x,y,z) "按钮" node F dist 3 if …`），锚了 `$` 中间那种连同译文一起丢。
        var q = Regex.Match(rest, @"""([^""]*)""");
        if (q.Success)
        {
            t.Label = new Localized { Text = q.Groups[1].Value };
            rest = rest.Remove(q.Index, q.Length);
        }

        // 再把坐标摘出来（数看不懂的整段原样留进 Unparsed）
        var pos = Regex.Match(rest, @"\(\s*(-?[\d.]+)\s*,\s*(-?[\d.]+)\s*,\s*(-?[\d.]+)\s*\)");
        var leftovers = new List<string>();
        if (pos.Success)
        {
            if (Num(pos.Groups[1].Value) is { } x && Num(pos.Groups[2].Value) is { } y && Num(pos.Groups[3].Value) is { } z) t.Position = (x, y, z);
            else leftovers.Add(pos.Value);
            rest = rest.Remove(pos.Index, pos.Length);
        }

        var actions = new List<(string Action, string Id)>();
        leftovers.AddRange(EatWords(t, rest, lineNo, actions));
        if (leftovers.Count > 0) t.Unparsed = string.Join(' ', leftovers);
        if (t.Position != null && t.Radius == null) t.Radius = 3;   // 4.1.6 不写 dist = 3 米，5.0 不写是 0.5 米

        doc.Triggers.AddRange(Expand(t, actions, lineNo));
        pendingLoc = t.Label;   // 按钮文字后面可能跟译文行（拆出来的几条共用同一个文字对象，译文一起挂上）
    }

    /// 4.1.6 一条线的几个任务动作 → 5.0 一条线一个：拆成几条同坐标的线。4.1.6 写了任务动作就只做动作、不开对话，所以同时写的 `node` 丢掉并警告；
    /// 既没写节点也没写动作的 = 打开剧本入口（`first` 只对它生效），写成 `-> @start`。
    List<Trigger> Expand(Trigger t, List<(string Action, string Id)> actions, int lineNo)
    {
        if (actions.Count == 0)
        {
            t.TargetNode ??= "@start";
            return [t];
        }
        if (t.TargetNode != null)
        {
            Warnings.Add(L($"第 {lineNo} 行：触发器同时写了 node 和任务动作 —— 4.1.6 这种只做任务动作、不开对话，node {t.TargetNode} 已丢弃",
                $"Line {lineNo}: the trigger has both node and a quest action — 4.1.6 then only does the quest action and opens no dialogue; node {t.TargetNode} dropped"));
            t.TargetNode = null;
        }
        if (actions.Count > 1)
            Warnings.Add(L($"第 {lineNo} 行：一条触发器写了 {actions.Count} 个任务动作，5.0 一条线一个，拆成了 {actions.Count} 条同坐标的线",
                $"Line {lineNo}: one trigger has {actions.Count} quest actions; 5.0 does one per line, so it was split into {actions.Count} lines with the same coordinates"));
        return actions.Select(a => Copy(t, a.Action, a.Id)).ToList();
    }

    static Trigger Copy(Trigger t, string action, string id) => new()
    {
        Scope = t.Scope, Place = t.Place, Position = t.Position, EnterSeconds = t.EnterSeconds, Radius = t.Radius,
        Once = t.Once, Auto = t.Auto, IfExpr = t.IfExpr, Label = t.Label, Unparsed = t.Unparsed,
        QuestAction = action, QuestId = id
    };

    /// 逐词消化触发器剩下的部分，返回没认出来的词。任务动作（accept / finish / fail，可同时写）收进 actions。
    List<string> EatWords(Trigger t, string rest, int lineNo, List<(string, string)> actions)
    {
        var w = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var left = new List<string>();
        for (var i = 0; i < w.Length; i++)
        {
            switch (w[i])
            {
                case "raid" or "hideout" when t.Scope.Length == 0:
                    t.Scope = w[i];
                    if (i + 1 < w.Length) t.Place = w[++i];
                    break;
                // 数看不懂（`enter 15s`、`dist 3m`）：原样留进 Unparsed 并警告，不崩（4.1.6 是警告并跳过整条触发器）
                case "enter" when i + 1 < w.Length:
                    if (Num(w[i + 1]) is { } s) { t.EnterSeconds = s; i++; } else left.Add(w[i]);
                    break;
                case "dist" when i + 1 < w.Length:
                    if (Num(w[i + 1]) is { } d) { t.Radius = d; i++; } else left.Add(w[i]);
                    break;
                // 4.1.6 的朝向容差 / 不要求面朝：5.0 没有，悄悄丢掉会变样，报错不转
                case "radius" or "hit": Unsupported(i + 1 < w.Length ? w[i] + " " + w[++i] : w[i], lineNo); break;
                case "free" or "door": Unsupported(w[i], lineNo); break;
                case "node" when i + 1 < w.Length: t.TargetNode = w[++i]; break;
                case "accept" or "finish" or "fail" when i + 1 < w.Length:
                    actions.Add((w[i], w[i + 1]));
                    i++;
                    break;
                case "if" when i + 1 < w.Length: t.IfExpr = w[++i]; break;
                case "once": t.Once = true; break;
                case "auto": t.Auto = true; break;
                default: left.Add(w[i]); break;
            }
        }
        if (left.Count > 0) Warnings.Add(L($"第 {lineNo} 行：触发器里有没认出来的词，已原样保留 -> {string.Join(' ', left)}",
            $"Line {lineNo}: the trigger has words that weren't recognized; kept as they are -> {string.Join(' ', left)}"));
        return left;
    }

    void Unsupported(string what, int lineNo) =>
        Errors.Add(L($"第 {lineNo} 行：触发器的 `{what}` 5.0 还不支持（4.1.6 的朝向容差 / 不要求面朝）—— 转过去会悄悄变样，所以不转；"
            + "先在 4.1.6 剧本里去掉它",
            $"Line {lineNo}: the trigger's `{what}` isn't supported in 5.0 yet (4.1.6's aim tolerance / no facing required) — converting it would quietly change how it behaves, "
            + "so it isn't converted; remove it from the 4.1.6 script first"));

    /// `setstatus: 任务` 不写状态（4.1.6 默认改成「可提交」）：5.0 原生只能接 / 交 / 判失败，照抄过去编不过，报错不转；键不分大小写（同 4.1.6）
    void StatuslessSetStatus(Modifier m, int lineNo)
    {
        if (!m.Key.Equals("setstatus", StringComparison.OrdinalIgnoreCase) || m.Value is not { Length: > 0 } v || v.Contains('=')) return;
        Errors.Add(L($"第 {lineNo} 行：`{m.Key}: {v}` 没写状态（4.1.6 默认是改成「可提交」）—— 5.0 做不到（原生只能接 / 交 / 判失败），转过去编不过，所以不转；"
            + "先在 4.1.6 剧本里补上状态（Started / Success / Fail）或者去掉它",
            $"Line {lineNo}: `{m.Key}: {v}` has no status (4.1.6 defaults to “Ready to hand in”) — 5.0 can't do that (the stock game can only accept / complete / fail), "
            + "so the converted script wouldn't build and it isn't converted; add a status (Started / Success / Fail) in the 4.1.6 script first, or remove it"));
    }

    /// 看不懂（或不是有限的数）返回 null，不抛异常
    static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
}
