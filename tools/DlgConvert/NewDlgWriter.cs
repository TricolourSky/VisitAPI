using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.DlgConvert;

/// 写新语法：母语一个 `.dlg`，每种译文各一个 `.loc`；写法以 README 和编辑器「使用说明」为准。
public class NewDlgWriter(QuestAliases quests)
{
    /// 值是任务 id、要换成别名的修饰符。一个选项只能一个任务：4.1.6 空格隔开写了几个的照写成几条并警告，让编译器报错、作者拆选项。
    static readonly HashSet<string> QuestValued = new(StringComparer.OrdinalIgnoreCase) { "accept", "complete", "finish" };
    /// 值是 `任务=状态` 的修饰符：左边换别名
    static readonly HashSet<string> GateValued = new(StringComparer.OrdinalIgnoreCase) { "if", "ifnot", "setstatus" };

    /// 写的时候发现的（anim 丢了之类）。Program 一起报
    public List<string> Warnings { get; } = new();

    /// 剧本自己的 `quest 别名 = id`（先换回 id 再换任务名）
    Dictionary<string, string> local = new();

    public string WriteDlg(Document doc)
    {
        local = doc.LocalQuests;
        var sb = new StringBuilder();
        WriteHeader(sb, doc);
        WriteTriggers(sb, doc);
        foreach (var node in doc.Nodes) WriteNode(sb, node);
        return sb.ToString();
    }

    /// 4.1.6 的写法（剧本别名 / 24 位 id）→ 任务名别名；查不到就原样
    string Resolve(string raw) => quests.Resolve(local.GetValueOrDefault(raw, raw));

    string Id(string raw) => local.GetValueOrDefault(raw, raw);

    void WriteHeader(StringBuilder sb, Document doc)
    {
        foreach (var c in doc.HeaderComments) sb.AppendLine(c);
        if (doc.HeaderComments.Count > 0) sb.AppendLine();

        sb.AppendLine($"trader  {Token(doc.TraderName.Text)}  {doc.TraderId}");
        // 4.1.6 没写 `start:` 时入口是 root；5.0 没写 start 时入口是第一个节点，所以有 root 就补上 `start root`
        var start = string.IsNullOrEmpty(doc.StartNode) && doc.Nodes.Any(n => n.Name == "root") ? "root" : doc.StartNode;
        if (!string.IsNullOrEmpty(start)) sb.AppendLine($"start   {start}");
        if (doc.Scene != null) sb.AppendLine($"scene   {Token(doc.Scene)}");
        if (doc.First != null) sb.AppendLine($"first   {doc.First}");
        foreach (var w in doc.When) sb.AppendLine($"when    {w}");
        if (doc.Tab != null) sb.AppendLine($"tab     if {ResolveIf(doc.Tab)}");

        var used = quests.Used(CollectQuestIds(doc)).ToList();
        if (used.Count == 0) return;
        sb.AppendLine();
        foreach (var (id, alias) in used) sb.AppendLine($"quest   {alias}  {id}");
    }

    /// 文档里出现过的所有任务 id：触发器的、修饰符的、`if` / `ifnot` / `setstatus` / `tab` 左边的。
    IEnumerable<string> CollectQuestIds(Document doc)
    {
        foreach (var t in doc.Triggers)
        {
            if (t.QuestId != null) yield return Id(t.QuestId);
            if (t.IfExpr != null) yield return Id(IfLeft(t.IfExpr));
        }
        if (doc.Tab != null) yield return Id(IfLeft(doc.Tab));
        foreach (var m in doc.Nodes.SelectMany(n => n.Lines).SelectMany(l => l.Modifiers))
        {
            if (m.Value == null) continue;
            if (QuestValued.Contains(m.Key)) foreach (var id in Words(m.Value)) yield return Id(id);
            else if (GateValued.Contains(m.Key)) yield return Id(IfLeft(m.Value));
            else if (m.Key is "handover" or "ifitems") yield return Id(Words(m.Value).FirstOrDefault() ?? m.Value);
        }
    }

    static string IfLeft(string expr)
    {
        var eq = expr.IndexOf('=');
        return eq < 0 ? expr : expr[..eq];
    }

    static string[] Words(string v) => v.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    void WriteTriggers(StringBuilder sb, Document doc)
    {
        if (doc.Triggers.Count == 0) return;
        sb.AppendLine();
        for (var i = 0; i < doc.Triggers.Count; i++) sb.AppendLine(Trigger(doc.Triggers[i], i + 1));
    }

    string Trigger(Trigger t, int index)
    {
        var parts = new List<string> { t.Scope, t.Place };
        if (t.Position is { } p)
            parts.Add($"({N(p.X)}, {N(p.Y)}, {N(p.Z)})");
        if (t.EnterSeconds is { } s) parts.Add($"enter {N(s)}s");   // 小数照留、0 照写
        if (t.Radius is { } r) parts.Add($"r{N(r)}");
        if (t.Once) parts.Add("once");

        var head = string.Join(' ', parts);
        var tail = new List<string>();
        if (t.TargetNode != null) tail.Add($"-> {t.TargetNode}");
        if (t.QuestAction != null && t.QuestId != null) tail.Add($"-> {t.QuestAction} {Resolve(t.QuestId)}");
        if (t.Auto) tail.Add("auto");
        if (t.IfExpr != null) tail.Add($"if {ResolveIf(t.IfExpr)}");
        // 按钮文字只写文本，不补「# 文案键 trigger.N」的注释：那个键在 .loc 里本来就带着原文
        if (t.Label != null) tail.Add($"\"{t.Label.Text}\"");
        if (t.Unparsed != null) tail.Add($"# 没认出来，原样保留: {t.Unparsed}");

        return tail.Count == 0 ? head : $"{head}  {string.Join("  ", tail)}";
    }

    string ResolveIf(string expr)
    {
        var eq = expr.IndexOf('=');
        return eq < 0 ? Resolve(expr) : $"{Resolve(expr[..eq])}{expr[eq..]}";
    }

    void WriteNode(StringBuilder sb, Node node)
    {
        sb.AppendLine();
        var head = $"<{node.Name}>";
        if (node.Bg != null) head += $"  bg {Token(node.Bg)}{(node.BgOnce ? " once" : string.Empty)}";
        if (node.Bgm != null) head += $"  bgm {Token(node.Bgm)}";
        sb.AppendLine(head);

        foreach (var line in node.Lines) sb.AppendLine(TextLine(line));
    }

    string TextLine(Line line)
    {
        if (line.Kind == LineKind.Comment) return line.Text.Text;

        var prefix = line.Kind switch { LineKind.Narration => "> ", LineKind.Choice => "- ", _ => string.Empty };
        var body = new StringBuilder(prefix + line.Text.Text);
        // 选项的去向；旁白 / 台词上的是 4.1.6 节点末尾的 `-> X`（说完自动跳，OldDlgParser.PlaceJump 挂上的）。
        // 4.1.6 的 `@tasks` 就是 5.0 的 `@quests`（编译器两个都认，这里统一写新名字）
        if (line.Target != null) body.Append($"  -> {(line.Target == "@tasks" ? "@quests" : line.Target)}");
        foreach (var text in line.Modifiers.SelectMany(Mod)) body.Append("  ").Append(text);
        return body.ToString();
    }

    /// 旧 `key: value` → 新 `key value`，任务 id 换别名；`always` 照写，`anim` 丢掉并警告（4.1.6 也只解析不生效）。
    /// `accept: a b`（一个选项几个任务）照写成 `accept 甲  accept 乙` 并警告（编译器报错、作者拆选项），不悄悄只留一个（会丢剧情）。
    IEnumerable<string> Mod(Modifier m)
    {
        var key = m.Key.ToLowerInvariant();   // 4.1.6 的键不分大小写（它的解析器也是先转小写）
        if (key == "anim")
        {
            Warnings.Add(L($"`anim: {m.Value}` 4.1.6 也只解析不生效，5.0 不支持，已丢弃", $"`anim: {m.Value}` was only parsed in 4.1.6 and never took effect, and 5.0 doesn't support it; dropped"));
            yield break;
        }
        if (m.Value == null) { yield return key; yield break; }
        if (QuestValued.Contains(key))
        {
            var ids = Words(m.Value);
            if (ids.Length > 1)
                Warnings.Add(L($"`{key}: {m.Value}` 一个选项写了 {ids.Length} 个任务 —— 5.0 不支持（原版一个选项只放一个任务动作），编译会报错，请在剧本里拆成几个选项",
                    $"`{key}: {m.Value}` puts {ids.Length} quests on one option — 5.0 doesn't support that (the stock game has one quest action per option) and the build will report an error; split it into several options in the script"));
            foreach (var id in ids) yield return $"{key} {Resolve(id)}";
            yield break;
        }
        yield return key switch
        {
            "if" or "ifnot" or "setstatus" => $"{key} {ResolveIf(m.Value)}",
            // 4.1.6 handover 后面那句说明不要（游戏里从来不显示），只留任务
            "handover" or "ifitems" => $"{key} {Resolve(Words(m.Value).FirstOrDefault() ?? m.Value)}",
            "bg" => BgMod(m.Value),
            "audio" or "bgm" => $"{key} {Token(m.Value)}",
            _ => $"{key} {m.Value}"
        };
    }

    static string BgMod(string value)
    {
        var once = value.EndsWith(" once", StringComparison.OrdinalIgnoreCase);
        var file = once ? value[..^5].Trim() : value.Trim();
        return $"bg {Token(file)}{(once ? " once" : string.Empty)}";
    }

    /// 带空格的要加引号，否则会被当成两个词。
    static string Token(string s) => Regex.IsMatch(s, @"\s") ? $"\"{s}\"" : s;

    static string N(double d) => d.ToString("0.####", CultureInfo.InvariantCulture);

    // ───────────────────────── 译文文件 ─────────────────────────

    /// 一种语言一个 `.loc`：键是「节点名.本节点内第几句」，头部那几条用 `trader.name` / `trigger.N`；原文以注释写在每条上面，译者不用两边对着看。
    public string WriteLoc(Document doc, string lang)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {lang} 译文 —— dlgconvert 生成。左边的键不要改，改了就对不上原文。");
        sb.AppendLine($"# 一行一句；`#` 开头是原文参考，不是译文。");
        sb.AppendLine();

        Emit(sb, "trader.name", doc.TraderName, lang);
        for (var i = 0; i < doc.Triggers.Count; i++)
            if (doc.Triggers[i].Label is { } label) Emit(sb, $"trigger.{i + 1}", label, lang);

        foreach (var node in doc.Nodes)
        {
            var rows = node.Lines.Where(l => l.Kind != LineKind.Comment && l.Text.Loc.ContainsKey(lang)).ToList();
            if (rows.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine($"# ── {node.Name} ──");
            foreach (var l in rows) Emit(sb, $"{node.Name}.{l.LocIndex}", l.Text, lang);
        }
        return sb.ToString();
    }

    static void Emit(StringBuilder sb, string key, Localized loc, string lang)
    {
        if (!loc.Loc.TryGetValue(lang, out var text)) return;
        sb.AppendLine($"# {loc.Text}");
        sb.AppendLine($"{key} = {text}");
    }
}
