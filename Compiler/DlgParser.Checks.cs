using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 台词 / 选项的检查：指令写错地方、任务和状态写错、没吃掉的指令词漏进台词、旧版（4.1）写法、记号的值不是整数、
/// 跳到一句台词都没有的节点、NPC 台词互跳成环、只认一个的修饰符写了两次。
public partial class DlgParser
{
    /// 两词指令的关键字（`-> X` 也算）
    static readonly HashSet<string> PairKeys = new(StringComparer.Ordinal)
    {
        "->", "if", "ifnot", "ifvar", "done", "set", "setstatus", "accept", "complete", "handover", "standing", "confirm", "bg", "audio", "bgm", "anim", "voice"
    };
    static readonly HashSet<string> FlagKeys = new(StringComparer.Ordinal) { "once", "always", "ifitems" };
    /// 指令参数的样子：纯 ASCII（`x.mp4`、`route=1`、`+0.01`、24 位 id）。中文台词结尾不会长这样
    static readonly Regex AsciiParam = new(@"^[A-Za-z0-9_@.:=/+\-""]+$", RegexOptions.Compiled);

    /// once / audio / bgm、条件和任务动作写错地方（anim / voice 在 CheckMotion）
    void CheckPlacement(DlgLine l, Mods m)
    {
        var choice = l.Kind == DlgKind.Choice;
        if (l.Once && !choice) Errors.Add(L($"第 {l.SourceLine} 行：`once` 只能写在选项上（视频只播一次写 `bg X.mp4 once`）",
            $"Line {l.SourceLine}: `once` only goes on options (to play a video once, write `bg X.mp4 once`)"));
        // always 只管选项的自动门，旁白 / 台词上写了什么都不做
        if (l.Always && !choice) Errors.Add(L($"第 {l.SourceLine} 行：`always` 只能写在选项上（它只管选项要不要补自动门）",
            $"Line {l.SourceLine}: `always` only goes on options (it only decides whether the option gets an automatic gate)"));
        if (!choice && ChoiceOnly(l) is { Count: > 0 } bad)
            Errors.Add(L($"第 {l.SourceLine} 行：{(l.Kind == DlgKind.Narration ? "旁白" : "台词")}上不能写 {string.Join(" / ", bad.Select(b => $"`{b}`"))}"
                + " —— 条件、任务动作、抉择窗、好感都写在选项上（写在台词上那一号可能一句都不剩，对话停在半路）",
                $"Line {l.SourceLine}: {(l.Kind == DlgKind.Narration ? "narration" : "a trader line")} can't carry {string.Join(" / ", bad.Select(b => $"`{b}`"))} — conditions, quest actions, key choice windows and standing go on options (on a line, that state may end up with no line at all and the dialogue stops halfway)"));
        if (l.Audio != null && choice) Errors.Add(L($"第 {l.SourceLine} 行：选项不能配语音，`audio` 写在旁白或台词上", $"Line {l.SourceLine}: options can't have voice; put `audio` on narration or a trader line"));
        if (l.Audio != null && NotWav(l.Audio, L("语音", "Voice")) is { } wav) Warnings.Add(L($"第 {l.SourceLine} 行：{wav}", $"Line {l.SourceLine}: {wav}"));
        if (m.Bgm != null) Errors.Add(L($"第 {l.SourceLine} 行：`bgm` 只能写在节点头（`<节点>  bgm 文件`）", $"Line {l.SourceLine}: `bgm` only goes on a node header (`<node>  bgm file`)"));
    }

    /// 声音文件（`audio` / 节点头的 `bgm`）不是 .wav：回一句警告（不带行号），是 .wav 回 null。游戏插件只解得了 WAV
    static string? NotWav(string file, string what) =>
        file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? null
            : L($"{what} `{file}` 不是 WAV —— 游戏只放得了 WAV（PCM 8/16/24/32 位或 32 位浮点），这个文件不会出声；转成 .wav 再用",
                $"{what} `{file}` is not a WAV — the game can only play WAV (PCM 8/16/24/32-bit or 32-bit float), so this file won't make a sound; convert it to .wav first");

    /// 旧版（4.1）带冒号的指令词（`handover: job1`、`| standing: +0.05`）；5.0 的关键字不带冒号
    static readonly Regex OldKey = new(@"^(accept|complete|handover|confirm|setstatus|if|ifnot|set|ifvar|ifitems|standing|bg|bgm|audio|anim):",
        RegexOptions.Compiled);

    static string NewWay => L("5.0 的关键字不带冒号，写在正文后面、空两格，几样之间也空两格，不用 `|` 和逗号（例：`- 东西给你。  handover job1  standing +0.05`）",
        "5.0 keywords have no colon: they go after the text with two spaces in front and two spaces between them, no `|` and no commas (e.g. `- Here you go.  handover job1  standing +0.05`)");

    /// 台词 / 旁白 / 选项里有旧版（4.1）的写法：报错、回 true（这一行就不再叠报 CheckLeftover）。只认修饰符的位置，免得误报台词：
    /// `关键字:` 紧跟在 ` | ` 后面，或者连着它的值在句尾、值也像这个指令的参数（`bg: x.png`），正文第一个词不算；
    /// 或者后面的修饰符吃掉以后句尾剩一个 `|`（`> 旁白 | bg x.png`，ate）。普通台词里的冒号 / 竖线（「时间：3 点」「A | B」「Your standing: excellent.」）不报
    bool CheckOldSyntax(DlgLine l, bool ate)
    {
        var t = Tokenize(l.Text, out _);
        var hit = OldWord(t) ?? (ate && t.Count > 0 && t[^1] == "|" ? "|" : null);
        if (hit == null) return false;
        Errors.Add(L($"第 {l.SourceLine} 行：`{hit}` 是旧版（4.1）的写法，5.0 不认、会原样显示在游戏里 —— {NewWay}",
            $"Line {l.SourceLine}: `{hit}` is old (4.1) syntax; 5.0 doesn't read it and it would show as-is in game — {NewWay}"));
        return true;
    }

    /// 修饰符位置上的旧版指令词（回带冒号的那一截）：跟在 `|` 后面，或者是最后两个词之一、冒号后面的值也像这个指令的参数；第一个词不算。没有回 null
    string? OldWord(List<string> t)
    {
        for (var i = 1; i < t.Count; i++)
        {
            if (OldKey.Match(t[i]) is not { Success: true } m) continue;
            if (t[i - 1] == "|" || (i >= t.Count - 2 && LooksLikeArg(m.Groups[1].Value, OldValue(t, i)))) return m.Value;
        }
        return null;
    }

    /// 旧版指令词冒号后面的值：粘在冒号后面的那截，没有就取下一个词；去掉尾巴的逗号 / 句号和两头的引号
    static string OldValue(List<string> t, int i)
    {
        var v = t[i][(t[i].IndexOf(':') + 1)..];
        if (v.Length == 0 && i + 1 < t.Count) v = t[i + 1];
        return v.TrimEnd(',', '.', '，', '。').Trim('"');
    }

    static readonly Regex VarArg = new(@"^[^=\s]+=[+-]?\d+$", RegexOptions.Compiled);
    static readonly Regex StandingArg = new(@"^([0-9a-fA-F]{24}=)?[+-]?\d+(\.\d+)?$", RegexOptions.Compiled);
    static readonly Regex AsciiWord = new(@"^[A-Za-z0-9_.\-]+$", RegexOptions.Compiled);
    static readonly string[] PictureExts = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".mp4", ".webm"];
    static readonly string[] SoundExts = [".wav", ".ogg", ".mp3"];

    /// 句尾旧版指令词冒号后面的值像不像这个指令的参数（不像的是英文台词，如 `Your standing: excellent.`、`I accept: gladly.`）
    bool LooksLikeArg(string key, string v) => key switch
    {
        "accept" or "complete" or "handover" or "ifitems" => IsQuestRef(v),
        "if" or "ifnot" or "setstatus" => IsQuestRef(IfLeft(v)),
        "set" or "ifvar" => VarArg.IsMatch(v),
        "standing" => StandingArg.IsMatch(v),
        "bg" => NoBg.Is(v) || PictureExts.Any(e => v.EndsWith(e, StringComparison.OrdinalIgnoreCase)),
        "bgm" or "audio" => SoundExts.Any(e => v.EndsWith(e, StringComparison.OrdinalIgnoreCase)),
        _ => AsciiWord.IsMatch(v)
    };

    /// 本剧本 `quest` 行声明过的任务别名，或者 24 位任务 id
    bool IsQuestRef(string s) => doc.Quests.ContainsKey(s) || Hex24.IsMatch(s.ToLowerInvariant());

    /// 节点头上看不懂的那一截里有旧版（4.1）写法（`<root> bg: x.png`、`<root> | bgm x.wav`）：回报错，没有回 null
    static string? OldHead(string name, string leftover, int lineNo)
    {
        var t = Tokenize(leftover, out _);
        var hit = t.Select(w => OldKey.Match(w)).FirstOrDefault(m => m.Success)?.Value ?? (t.Contains("|") ? "|" : null);
        return hit == null ? null
            : L($"第 {lineNo} 行：节点 <{name}> 后面的 `{hit}` 是旧版（4.1）的写法 —— 5.0 写成 `<{name}>  bg 图.png  bgm 音乐.wav`（关键字不带冒号、前面空两格，不用 `|`）",
                $"Line {lineNo}: `{hit}` after node <{name}> is old (4.1) syntax — in 5.0 write `<{name}>  bg picture.png  bgm music.wav` (keywords without colons, two spaces in front, no `|`)");
    }

    /// 旧版（4.1）带冒号的文件头（`start: root`、`when: level>=4 -> x`、`trigger: hideout …`）
    static readonly Regex OldHeaderLine = new(@"^(trader|start|first|when|tab|actor|scene|trigger):\s*(.*)$", RegexOptions.Compiled);

    /// 第一个节点之前的这一行是旧版（4.1）带冒号的文件头：回报错，不是回 null
    static string? OldHeader(string raw, int lineNo)
    {
        var m = OldHeaderLine.Match(raw);
        if (!m.Success) return null;
        var key = m.Groups[1].Value;
        var way = key switch
        {
            "trigger" => L("触发点直接写 `hideout …` / `raid …`（不带 `trigger:`；`node 节点` 写成 `-> 节点`，`dist 3` 写成 `r3`）",
                "write trigger points straight as `hideout …` / `raid …` (no `trigger:`; `node X` becomes `-> X`, `dist 3` becomes `r3`)"),
            "trader" => L("写成 `trader 商人名 商人id`", "write it as `trader <name> <trader id>`"),
            _ => L($"关键字不带冒号：`{key} {m.Groups[2].Value.Trim()}`", $"keywords have no colon: `{key} {m.Groups[2].Value.Trim()}`")
        };
        return L($"第 {lineNo} 行：`{key}:` 是旧版（4.1）的文件头写法 —— 5.0 {way}", $"Line {lineNo}: `{key}:` is the old (4.1) header syntax — in 5.0, {way}");
    }

    /// `voice 名字 秒数` 的秒数上限：自己录的一句语音再长也到不了十分钟，再大就是写错了（编辑器存盘前用同一道规矩先拦，VoiceSecondsOk）
    public const double MaxVoiceSeconds = 600;
    static readonly Regex SecondsText = new(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.Compiled);

    /// `voice 名字 秒数` 的秒数合不合法：写成 3 / 3.5 这样、大于 0、不超过 MaxVoiceSeconds
    public static bool VoiceSecondsOk(string s) =>
        SecondsText.IsMatch(s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 && v <= MaxVoiceSeconds;

    /// `anim` / `voice`（原版商人台词的动作 / 语音）：只能写在 NPC 台词上、一句一个；`voice` 和 `audio` 二选一；秒数要合法；
    /// 名字带点号多半是写成了文件名（只警告）。旁白 / 选项上写了只报写错地方，不再叠报二选一
    void CheckMotion(DlgLine l)
    {
        if (MotionKeys(l.Anims.Count > 0, l.Voice != null) is { } keys && l.Kind != DlgKind.Npc)
            Errors.Add(l.Kind == DlgKind.Choice
                ? L($"第 {l.SourceLine} 行：选项上不能写 {keys} —— 选项是玩家说的，动作和语音只能写在 NPC 台词上",
                    $"Line {l.SourceLine}: options can't carry {keys} — options are what the player says; motions and voices only go on trader lines")
                : L($"第 {l.SourceLine} 行：旁白上不能写 {keys} —— 旁白没有人说话，动作和语音只能写在 NPC 台词上",
                    $"Line {l.SourceLine}: narration can't carry {keys} — nobody speaks narration; motions and voices only go on trader lines"));
        if (l.Anims.Count > 1) Errors.Add(L($"第 {l.SourceLine} 行：一句只能写一个 `anim`（写了 {l.Anims.Count} 个）—— 删掉多的那个",
            $"Line {l.SourceLine}: only one `anim` per line (this one has {l.Anims.Count}) — remove the extra ones"));
        if (l.Voice == null) return;
        if (l.Audio != null && l.Kind == DlgKind.Npc)
            Errors.Add(L($"第 {l.SourceLine} 行：`voice` 和 `audio` 不能写在同一句 —— `audio` 是包里的声音文件，`voice` 是商人的语音，二选一",
                $"Line {l.SourceLine}: `voice` and `audio` can't be on the same line — `audio` is a sound file in the pack, `voice` is the trader's own voice; pick one"));
        if (l.VoiceSeconds != null && !VoiceSecondsOk(l.VoiceSeconds))
            Errors.Add(L($"第 {l.SourceLine} 行：`voice {l.Voice} {l.VoiceSeconds}` 的秒数要写大于 0、不超过 {MaxVoiceSeconds} 的数（像 3 或 3.5）—— 它是这句录音有多长",
                $"Line {l.SourceLine}: the seconds in `voice {l.Voice} {l.VoiceSeconds}` must be a number above 0 and at most {MaxVoiceSeconds} (like 3 or 3.5) — it's how long the recording is"));
        if (l.Voice.Contains('.'))
            Warnings.Add(L($"第 {l.SourceLine} 行：`voice {l.Voice}` 的名字里有点号，多半写成了文件名 —— 写名字、不带扩展名"
                + "（自定义商人的录音放包里 `voice\\<商人id>\\<名字>.wav`）",
                $"Line {l.SourceLine}: the name in `voice {l.Voice}` has a dot, so it's probably a file name — write the name without the extension (a custom trader's recordings go in the pack as `voice\\<traderId>\\<name>.wav`)"));
    }

    /// 节点头写了 `anim` / `voice`：动作和语音是一句 NPC 台词的，节点头上不认
    void CheckHeadMotion(Mods m, string node, int lineNo)
    {
        if (MotionKeys(m.Anims.Count > 0, m.Voice != null) is { } keys)
            Errors.Add(L($"第 {lineNo} 行：节点 <{node}> 后面不能写 {keys} —— 动作和语音是一句 NPC 台词的，写在那句台词后面（`台词  anim 动作名  voice 语音名`）",
                $"Line {lineNo}: {keys} can't follow node <{node}> — motions and voices belong to a trader line; write them after that line (`line  anim motionName  voice voiceName`)"));
    }

    /// 报错里写了的那几个：`anim` / `voice` 都写了、写了一个、都没写（null）
    static string? MotionKeys(bool anim, bool voice) =>
        anim && voice ? "`anim` / `voice`" : anim ? "`anim`" : voice ? "`voice`" : null;

    /// 只能写在选项上的指令：写在旁白 / 台词上，自动门会挂到 NPC 行上（门不满足时那一号一句台词都没有，对话停在半路），`confirm` 也会丢。
    /// `bg` / `audio` / `->`（说完自动跳）能写；`once` 另有专门的报错。编译器自己生成的 when / first 路由行不走这里
    static List<string> ChoiceOnly(DlgLine l)
    {
        var list = new List<string>();
        void Add(bool used, string key) { if (used) list.Add(key); }
        Add(l.Ifs.Count > 0, "if");
        Add(l.IfNots.Count > 0, "ifnot");
        Add(l.IfVars.Count > 0, "ifvar");
        Add(l.IfDones.Count > 0, "done");
        Add(l.IfItems, "ifitems");
        Add(l.Accepts.Count > 0, "accept");
        Add(l.Completes.Count > 0, "complete");
        Add(l.HandoverQuest != null, "handover");
        Add(l.SetStatuses.Count > 0, "setstatus");
        Add(l.ConfirmKey != null, "confirm");
        Add(l.Standing != null, "standing");
        return list;
    }

    /// 行首写错的两种：单独一行 `-> 节点`（按行首的 `-` 读成一个叫「> 节点」、点了就退出的选项）报错；
    /// 行首是全角的 － ＞ ＜（输入法没切回来）警告 —— 这一行会悄悄变成一句 NPC 台词
    void CheckLineStart(string raw, int lineNo)
    {
        if (raw.StartsWith("->", StringComparison.Ordinal))
            Errors.Add(L($"第 {lineNo} 行：这一行以 `->` 开头 —— 会被读成一个叫「{Trim(raw[1..].Trim())}」、点了就退出的选项；"
                + "跳转要写在台词 / 选项的后面（`- 选项  -> 节点`）",
                $"Line {lineNo}: this line starts with `->` — it would be read as an option called “{Trim(raw[1..].Trim())}” that closes the dialogue when picked; jumps go after a line or an option (`- option  -> node`)"));
        var lead = raw.TrimStart()[0];
        if (lead is '－' or '＞' or '＜')
            Warnings.Add(L($"第 {lineNo} 行：行首是全角的「{lead}」，这一行被当成了一句台词 —— 选项（-）、旁白（>）、节点（<…>）要用半角符号",
                $"Line {lineNo}: the line starts with a full-width “{lead}”, so it's read as a line of dialogue — options (-), narration (>) and nodes (<…>) need half-width symbols"));
    }

    /// 指令里写了全角等号（`set 好感＝1`）：指令没认出来，整截原样留在台词里显示（只认半角的 `=`）。警告，每行报第一处
    void CheckWideEquals(DlgLine l)
    {
        var tokens = Tokenize(l.Text, out _);
        for (var i = 1; i < tokens.Count; i++)
        {
            if (!tokens[i].Contains('＝') || tokens[i - 1] is not ("set" or "ifvar" or "if" or "ifnot" or "setstatus")) continue;
            Warnings.Add(L($"第 {l.SourceLine} 行：`{tokens[i - 1]} {tokens[i]}` 里是全角等号「＝」，指令没认出来、会原样显示在游戏里 —— 改成半角的 `=`",
                $"Line {l.SourceLine}: `{tokens[i - 1]} {tokens[i]}` has a full-width equals sign “＝”, so the command isn't recognized and would show as-is in game — use a half-width `=`"));
            return;
        }
    }

    /// NPC 台词互相跳成环（中间没有选项，也没有「下一步」）：原生 NPC 台词不等玩家（NativeEmitter.NumberBody），一进环就原地打转、对话卡死。
    /// 一个环报一条，报在环里排最前的那个节点自动跳走的那句上
    void CheckNpcLoops()
    {
        var jumps = new Dictionary<string, DlgLine>(StringComparer.Ordinal);
        foreach (var n in doc.Nodes)
            if (AutoJump(n) is { } l) jumps.TryAdd(n.Name, l);
        var edges = jumps.ToDictionary(kv => kv.Key, kv => AutoTargets(kv.Value).ToList(), StringComparer.Ordinal);
        var loops = LoopMembers(edges);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in doc.Nodes.Where(n => jumps.ContainsKey(n.Name) && !reported.Contains(n.Name)))
        {
            if (!loops.TryGetValue(n.Name, out var loop)) continue;
            reported.UnionWith(loop);
            Errors.Add(L($"第 {jumps[n.Name].SourceLine} 行：{string.Join("、", loop.Select(m => $"<{m}>"))} 只靠 NPC 台词互相跳（中间没有选项，也没有「下一步」）—— "
                + "原生 NPC 台词不等玩家，一进去就原地打转、对话卡死；在环上加一句旁白或者一个选项",
                $"Line {jumps[n.Name].SourceLine}: {string.Join(", ", loop.Select(m => $"<{m}>"))} jump to each other through trader lines only (no option and no “Next” in between) — stock trader lines don't wait for the player, so the dialogue spins in place and gets stuck; add a narration or an option somewhere in the loop"));
        }
    }

    /// 成环的节点：节点名 → 它所在那个环上的全部节点（按 doc.Nodes 的先后，同一个环共用一张表）。环 = 自动跳的图里有环的强连通分量
    /// （两个以上节点，或者自己跳自己）。Tarjan 一遍走完 + 按书写顺序归一遍，O(节点 + 去向)
    Dictionary<string, List<string>> LoopMembers(Dictionary<string, List<string>> edges)
    {
        var comp = Components(edges);
        var size = comp.Values.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var lists = new Dictionary<int, List<string>>();
        var members = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in doc.Nodes.Select(m => m.Name).Distinct())
        {
            if (!comp.TryGetValue(name, out var c)) continue;
            if (size[c] == 1 && !edges[name].Contains(name)) continue;
            if (!lists.TryGetValue(c, out var list)) lists[c] = list = new List<string>();
            list.Add(name);
            members[name] = list;
        }
        return members;
    }

    /// 强连通分量编号（Tarjan，不递归：节点几百个的长链也不会爆栈）：有出边的节点名 → 分量号。没有出边的点各自一个分量、不进表
    static Dictionary<string, int> Components(Dictionary<string, List<string>> edges)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var comp = new Dictionary<string, int>(StringComparer.Ordinal);
        var work = new Stack<(string Node, int Next)>();
        void Visit(string x) { index[x] = low[x] = index.Count; stack.Push(x); onStack.Add(x); work.Push((x, 0)); }
        foreach (var root in edges.Keys)
        {
            if (index.ContainsKey(root)) continue;
            Visit(root);
            while (work.Count > 0)
            {
                var (v, i) = work.Pop();
                var outs = edges.GetValueOrDefault(v) ?? [];
                if (i < outs.Count)
                {
                    work.Push((v, i + 1));
                    var w = outs[i];
                    if (!index.ContainsKey(w)) Visit(w);
                    else if (onStack.Contains(w)) low[v] = Math.Min(low[v], index[w]);
                    continue;
                }
                if (work.Count > 0) low[work.Peek().Node] = Math.Min(low[work.Peek().Node], low[v]);
                if (low[v] != index[v]) continue;
                string x;
                do { x = stack.Pop(); onStack.Remove(x); if (edges.ContainsKey(x)) comp[x] = index[v]; } while (x != v);
            }
        }
        return comp;
    }

    /// 一进这个节点就自动跳走的那句：正文（去掉选项和收尾旁白）只有一句 NPC 台词、它写了去向（同 NativeEmitter.NumberNode / NumberBody 的编法）
    static DlgLine? AutoJump(DlgNode n)
    {
        var lines = n.Lines.Where(l => l.Kind != DlgKind.Comment).ToList();
        var lastNpc = lines.FindLastIndex(l => l.Kind == DlgKind.Npc);
        var choices = lines.Any(l => l.Kind == DlgKind.Choice);
        // 收尾旁白：有选项时写在最后一句 NPC 台词后面的旁白（选完选项才播），不算正文
        var body = lines.Where((l, i) => l.Kind != DlgKind.Choice && !(choices && lastNpc >= 0 && i > lastNpc && l.Kind == DlgKind.Narration)).ToList();
        return body.Count == 1 && body[0].Kind == DlgKind.Npc && body[0].Target != null ? body[0] : null;
    }

    /// 自动跳去的节点：普通节点名；`@start` = 入口（start，没写就是第一个节点；写了 when 的各条 when 节点也可能是）。别的 @ 去向、跨剧本跳转不算（离开这段状态机）
    IEnumerable<string> AutoTargets(DlgLine l)
    {
        if (l.Target == "@start")
        {
            if ((doc.StartNode ?? doc.Nodes.FirstOrDefault()?.Name) is { } start) yield return start;
            foreach (var w in doc.WhenRules) yield return w.Node;
        }
        else if (l.Target != null && !l.Target.StartsWith('@') && !DlgDocument.TryCrossScript(l.Target, out _, out _)) yield return l.Target;
    }

    /// 两个对话点写了同一个 `zone <id>`、开的节点却不一样：对话的起点表按区域 id 记，后写的盖掉先写的，走进前一个盒子打开的也是后一个的节点
    void CheckSameZone(DlgTrigger t)
    {
        if (t.TargetNode == null || t.ZoneName == null) return;
        var other = doc.Triggers.TakeWhile(x => x != t).FirstOrDefault(x => x.TargetNode != null && x.ZoneName == t.ZoneName && x.TargetNode != t.TargetNode);
        if (other == null) return;
        Errors.Add(L($"第 {t.SourceLine} 行：`zone {t.ZoneName}` 和第 {other.SourceLine} 行的对话点是同一个区域 id，开的节点却不一样（<{other.TargetNode}> / <{t.TargetNode}>）—— "
            + $"起点表里后写的盖掉先写的，走进第 {other.SourceLine} 行那个盒子打开的也是 <{t.TargetNode}>；换一个 id，或者把 `zone …` 删掉",
            $"Line {t.SourceLine}: `zone {t.ZoneName}` is the same zone id as the dialogue trigger point on line {other.SourceLine}, but they open different nodes (<{other.TargetNode}> / <{t.TargetNode}>) — in the start point table the later one overwrites the earlier, so walking into the box from line {other.SourceLine} opens <{t.TargetNode}> too; use another id or remove `zone …`"));
    }

    /// 战局触发点的地图名不在地图名单里（同提示窗 HintFile.Maps 的提醒）：写错了这个触发点永远不会触发
    void CheckMaps(DlgTrigger t)
    {
        if (t.Scope != "raid") return;
        foreach (var m in t.Places.Where(m => !HintFile.Maps.Contains(m, StringComparer.OrdinalIgnoreCase)))
            Warnings.Add(L($"第 {t.SourceLine} 行：地图 {m} 不在 1.3 的地图名单里，写错了的话这个触发点永远不会触发",
                $"Line {t.SourceLine}: map {m} is not in the 1.3 map list; if it's misspelled, this trigger point will never fire"));
    }

    /// `set` / `ifvar` 的值只认整数（不拦的话 `set route=two` 编出来悄悄当 1）
    void CheckVarValues(DlgLine l)
    {
        foreach (var (name, value) in l.Sets)
            if (!IsInt(value)) Errors.Add(L($"第 {l.SourceLine} 行：`set {name}={value}` 的值要是整数", $"Line {l.SourceLine}: the value in `set {name}={value}` must be a whole number"));
        foreach (var expr in l.IfVars)
        {
            var eq = expr.IndexOf('=');
            if (eq >= 0 && !IsInt(expr[(eq + 1)..])) Errors.Add(L($"第 {l.SourceLine} 行：`ifvar {expr}` 的值要是整数", $"Line {l.SourceLine}: the value in `ifvar {expr}` must be a whole number"));
        }
    }

    static bool IsInt(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    /// 跳转指向一句台词都没有的节点：原生没有「空节点」，那个号上没有台词，状态机落到排在它后面的节点上
    /// （最后一个节点空着时落进别的选项的尾声）。没人指向的空节点只警告（NativeEmitter 的「空壳」）
    void CheckEmptyTargets()
    {
        var empty = doc.Nodes.Where(n => n.Lines.All(x => x.Kind == DlgKind.Comment)).Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        if (empty.Count == 0) return;
        void Check(string? target, int lineNo, string what)
        {
            if (target != null && empty.Contains(target))
                Errors.Add(L($"第 {lineNo} 行：{what}去 <{target}>，可这个节点一句台词都没有 —— 编出来会落到排在它后面的节点上；给它写句台词，或者改去向",
                    $"Line {lineNo}: {what.Trim()} goes to <{target}>, but that node has no lines at all — the build would land on the node after it; give it a line or change the destination"));
        }
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines))
        {
            Check(l.Target, l.SourceLine, L("跳转", "the jump"));
            Check(l.ConfirmNo, l.SourceLine, L("`confirm` 的「否」", "the `confirm` “No”"));
        }
        foreach (var t in doc.Triggers) Check(t.TargetNode, t.SourceLine, L("触发器", "the trigger point"));
        Check(doc.StartNode, doc.StartLine, "`start` ");
        Check(doc.First, doc.FirstLine, "`first` ");
        foreach (var w in doc.WhenRules) Check(w.Node, w.SourceLine, "`when` ");
    }

    /// 吃完修饰符后正文里还有 `->`、或者结尾还像指令 = 有指令没吃到：漏一个 `->` 就把分支变成「说完退出」，编译「成功」、数据「合法」，
    /// 只有进游戏才发现 —— 所以选项上直接报错，旁白 / 台词上警告。`->` 整句找；指令词只看行尾（台词中间夹英文「加了 always 也只出一次」不算）
    void CheckLeftover(DlgLine l, Mods m)
    {
        if (m.TightFlag != null)
            Warnings.Add(L($"第 {l.SourceLine} 行：结尾的 `{m.TightFlag}` 当成了指令（它和正文之间只有一个空格）；要是它本来是台词的一部分，换个说法",
                $"Line {l.SourceLine}: the `{m.TightFlag}` at the end was taken as a command (only one space between it and the text); if it's meant to be part of the line, reword it"));
        var tokens = Tokenize(l.Text, out _);
        var why = LeftoverReason(l.Text, tokens);
        if (why == null) return;
        var msg = L($"第 {l.SourceLine} 行：{why}，它会原样显示在游戏里 —— 多半是指令写错了（拼错、少了参数、顺序不对）",
            $"Line {l.SourceLine}: {why}, which would show as-is in game — most likely a command is written wrong (misspelled, missing an argument, or out of order)");
        if (l.Kind == DlgKind.Choice) Errors.Add(msg);
        else Warnings.Add(msg);
    }

    static string? LeftoverReason(string text, List<string> tokens)
    {
        if (VoiceSecondsReason(tokens) is { } voice) return voice;
        if (text.Contains("->")) return L("台词里还有 `->`（跳转没吃到）", "the line still contains `->` (the jump wasn't picked up)");
        if (tokens.Count == 0) return null;
        var last = tokens[^1];
        if (FlagKeys.Contains(last) || PairKeys.Contains(last) || last.StartsWith('@'))
            return L($"台词结尾是指令词 `{last}`", $"the line ends with the command word `{last}`");
        if (tokens.Count >= 2 && PairKeys.Contains(tokens[^2]) && AsciiParam.IsMatch(last))
            return L($"台词结尾是 `{tokens[^2]} {last}`", $"the line ends with `{tokens[^2]} {last}`");
        return null;
    }

    /// 句尾是 `voice 名字 3,5` / `voice 名字 3.5s`：秒数写成了逗号小数或带 s，三段都没认出来（数字开头、带逗号或尾巴是 s 才算秒数）
    static string? VoiceSecondsReason(List<string> t) =>
        t.Count >= 3 && t[^3] == "voice" && char.IsAsciiDigit(t[^1][0]) && (t[^1].Contains(',') || t[^1].EndsWith('s'))
            ? L($"`voice {t[^2]} {t[^1]}` 的秒数没认出来：写成 3 或 3.5（小数用点、不带 s）", $"the seconds in `voice {t[^2]} {t[^1]}` weren't recognized: write 3 or 3.5 (decimal point, no s)")
            : null;

    /// 这一行用到的任务别名都声明了、状态都认得；一个选项最多接一个、交一个
    void CheckLineQuests(DlgLine l)
    {
        CheckSingle(l.Accepts.Count, l.SourceLine, "accept", L("接", "accept"));
        CheckSingle(l.Completes.Count, l.SourceLine, "complete", L("交", "complete"));
        foreach (var q in l.Accepts) CheckQuest(q, l.SourceLine, "accept");
        foreach (var q in l.Completes) CheckQuest(q, l.SourceLine, "complete");
        CheckQuest(l.HandoverQuest, l.SourceLine, "handover");
        CheckQuest(l.IfItemsQuest, l.SourceLine, "ifitems");
        foreach (var g in l.Ifs) CheckGate(g, l.SourceLine, "if");
        foreach (var g in l.IfNots) CheckGate(g, l.SourceLine, "ifnot");
        foreach (var (q, s) in l.SetStatuses) CheckSetStatus(q, s, l.SourceLine);
        // 目标只认 24 位 id（同提示的 `hint: done`）；是不是任务库里哪条任务的目标，读了任务库再查（Build.CheckOptionDones）
        foreach (var d in l.IfDones.Where(d => !Hex24.IsMatch(d.ToLowerInvariant())))
            Errors.Add(L($"第 {l.SourceLine} 行：`done {d}` —— done 后面要写目标的 24 位 id（任务页里那个目标的编号）",
                $"Line {l.SourceLine}: `done {d}` — done takes the 24-character id of an objective (the objective's id on the Quests page)"));
    }

    /// 一个选项接 / 交几个任务就报错。⚠️ 原版一个选项只放一个任务动作：写两个原生报 `Conflicting actions`、整行点了没反应
    void CheckSingle(int count, int lineNo, string key, string verb)
    {
        if (count > 1)
            Errors.Add(L($"第 {lineNo} 行：一个选项只能{verb}一个任务（写了 {count} 个 `{key}`）—— 原版一个选项只放一个任务动作，要{verb}几个就分成几个选项",
                $"Line {lineNo}: one option can only {verb} one quest (it has {count} `{key}`) — the stock game puts one quest action per option; to {verb} several, split them over several options"));
    }

    /// 一行（台词 / 旁白 / 选项，或者节点头）写了不止一个「只认一个」的修饰符（bg / audio / bgm / voice / standing / handover / ifitems 任务 / confirm / ->）就报错：
    /// 修饰符从行尾往前吃，不报的话写在前面的悄悄盖掉写在后面的。`-> 是  confirm 键 -> 否` 中间夹着 confirm 的不算两个 `->`（confirm 把吃到的那个收成「否」，见 EatPair）；
    /// 能写几条的（if / ifnot / ifvar / set / setstatus）、写两次意思不变的（once / always、不带任务的 ifitems）不算。keys：每多一个记一次（Mods.Dups）
    void CheckTwice(List<string> keys, int lineNo, string where)
    {
        foreach (var g in keys.GroupBy(k => k))
            Errors.Add(g.Key == "->"
                ? L($"第 {lineNo} 行：{where}只能写一个去向 `->`（写了 {g.Count() + 1} 个）—— 抉择窗的「否」要写成 `-> 是  confirm 键 -> 否`（中间夹着 confirm）",
                    $"Line {lineNo}: {where} can only have one destination `->` (it has {g.Count() + 1}) — a key choice window's “No” is written `-> yes  confirm key -> no` (with confirm in between)")
                : L($"第 {lineNo} 行：{where}只能写一个 `{g.Key}`（写了 {g.Count() + 1} 个）—— 删掉多的那个", $"Line {lineNo}: {where} can only have one `{g.Key}` (it has {g.Count() + 1}) — remove the extra one"));
    }

    void CheckGate(string expr, int lineNo, string what)
    {
        var (quest, list) = QuestStatuses.Split(expr);
        CheckQuest(quest, lineNo, what);
        if (list != null && !QuestStatuses.TryParse(list, out _, out var bad))
            Errors.Add(L($"第 {lineNo} 行：`{what} {expr}` 的任务状态「{bad}」不认识（认 {string.Join(" / ", QuestStatuses.Names)} 或 0～10）",
                $"Line {lineNo}: unknown quest status “{bad}” in `{what} {expr}` (known: {string.Join(" / ", QuestStatuses.Names)} or 0–10)"));
    }

    /// `setstatus` 只认 Started（接）/ Success（交）/ Fail（判失败）—— 原生只有这三种写法；不写状态也报错，让作者写清楚
    void CheckSetStatus(string quest, string status, int lineNo)
    {
        CheckQuest(quest, lineNo, "setstatus");
        if (SetStatusKind(status) == null)
            Errors.Add(L($"第 {lineNo} 行：`setstatus {quest}={status}` —— 只认 Started / Success / Fail（原生只能接 / 交 / 判失败）",
                $"Line {lineNo}: `setstatus {quest}={status}` — only Started / Success / Fail work (the stock game can only accept / hand in / fail)"));
    }

    /// Started / Success / Fail（不分大小写）→ 下标；别的 null
    public static int? SetStatusKind(string status)
    {
        var i = QuestStatuses.Index(status);
        return i is QuestStatuses.Started or QuestStatuses.Success or QuestStatuses.Fail ? i : null;
    }
}
