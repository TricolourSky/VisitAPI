using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 加话剧本（文件头一行 `addon`）：给原版商人的入口页加几个选项。原生「嵌入任务对话」：入口页的占位行（SwitchQuestDialog）嵌入
/// 「任务的 dialogueId 指着它、商人是这家」的对话 0 号上的玩家行（隐藏任务由服务端 AddonDialogues 造）；编法见 NativeEmitter（IsStart false、`-> @start` 回原版入口页）。
/// 规矩（不合规一律编译报错）见下面各函数：开场节点只许玩家选项，when / first / tab / scene、跨剧本跳转、跳回开场、开对话的触发点、旁白都不许。
/// ⚠️ 嵌进来的对话 0 号只要有一句 NPC 行成立，原生就 throw「Quest dialog must start with player lines」，那个商人整段入口对话都起不来。
public partial class DlgParser
{
    static readonly Regex AddonHead = new(@"^addon(?:\s+(.*))?$", RegexOptions.Compiled);

    /// `addon`（不带参数）：这份是加话剧本。写两次、带参数都报错
    void TakeAddon(string rest, int lineNo)
    {
        if (doc.AddonLine != 0) Errors.Add(L($"第 {lineNo} 行：`addon` 只能写一行（第 {doc.AddonLine} 行已经写过）", $"Line {lineNo}: only one `addon` line is allowed (line {doc.AddonLine} already has one)"));
        if (rest.Length > 0) Errors.Add(L($"第 {lineNo} 行：`addon` 后面不带参数 -> {rest}", $"Line {lineNo}: `addon` takes no arguments -> {rest}"));
        doc.Addon = true;
        doc.AddonLine = lineNo;
    }

    /// 加话剧本的全部规矩（Validate 最后调；不是加话剧本什么都不做）
    void ValidateAddon()
    {
        if (!doc.Addon) return;
        CheckAddonHeaders();
        var name = doc.StartNode ?? doc.Nodes.FirstOrDefault()?.Name;
        var opening = doc.Nodes.FirstOrDefault(n => n.Name == name);
        if (opening != null) CheckOpening(opening);
        CheckAddonJumps(opening?.Name);
        CheckAddonNarration(opening?.Name);
        foreach (var t in doc.Triggers.Where(t => t.TargetNode != null))
            Errors.Add(L($"第 {t.SourceLine} 行：加话剧本不能写开对话的触发点（`-> {t.TargetNode}`）—— 加话只从原版商人的入口页进；"
                + "接 / 交 / 让任务失败、开章节的触发点照常能写",
                $"Line {t.SourceLine}: an add-on script can't have a trigger point that opens the dialogue (`-> {t.TargetNode}`) — add-on lines are only entered from the stock trader's main page; trigger points that accept / finish / fail a quest or start a chapter are fine"));
    }

    /// when / first / tab / scene：入口页归原版商人自己，加话剧本不能改
    void CheckAddonHeaders()
    {
        var lines = doc.WhenRules.Select(w => (Line: w.SourceLine, Key: "when")).ToList();
        lines.AddRange(new (int Line, string Key)[] { (doc.FirstLine, "first"), (doc.TabLine, "tab"), (doc.SceneLine, "scene") }.Where(x => x.Line != 0));
        foreach (var (line, key) in lines.OrderBy(x => x.Line))
            Errors.Add(L($"第 {line} 行：加话剧本不能写 `{key}` —— 入口页是原版商人自己的，加话只往入口页上加选项（`{key}` 是给自定义商人的剧本用的）",
                $"Line {line}: an add-on script can't use `{key}` — the main page belongs to the stock trader and add-on lines only add options to it (`{key}` is for custom traders' scripts)"));
    }

    /// 开场节点：一个选项都没有、节点头写了背景 / 音乐 / 动作、写了台词 / 旁白都报错；每个选项再单独核（CheckOpeningChoice）
    void CheckOpening(DlgNode node)
    {
        var lines = node.Lines.Where(l => l.Kind != DlgKind.Comment).ToList();
        if (lines.Count == 0)
            Errors.Add(L($"第 {node.SourceLine} 行：加话剧本的开场节点 <{node.Name}> 一个选项都没有 —— 嵌进原版商人入口页的就是这几个选项",
                $"Line {node.SourceLine}: the add-on script's opening node <{node.Name}> has no options — those options are exactly what goes onto the stock trader's main page"));
        if (node.Bg != null || node.Bgm != null || node.Anims.Count > 0)
            Errors.Add(L($"第 {node.SourceLine} 行：加话剧本的开场节点 <{node.Name}> 后面不能写 `bg` / `bgm` / `anim` —— 开场选项嵌在原版商人的入口页上，"
                + "背景、音乐写到选项进的节点里",
                $"Line {node.SourceLine}: the add-on script's opening node <{node.Name}> can't have `bg` / `bgm` / `anim` — the opening options sit on the stock trader's main page; put backgrounds and music in the nodes the options lead to"));
        foreach (var l in lines)
        {
            if (l.Kind == DlgKind.Choice) { CheckOpeningChoice(l); continue; }
            Errors.Add(L($"第 {l.SourceLine} 行：加话剧本的开场节点 <{node.Name}> 只能写玩家选项（`- 选项  -> 节点`）—— 原版要求嵌进商人入口页的对话"
                + "第一步必须是玩家选项，写了台词 / 旁白这个商人整个对话都打不开；台词写到选项进的节点里",
                $"Line {l.SourceLine}: the add-on script's opening node <{node.Name}> can only hold player options (`- option  -> node`) — the stock game requires dialogue embedded in a trader's main page to start with player options; with a line or narration here this trader's whole dialogue won't open; put lines in the nodes the options lead to"));
        }
    }

    /// 开场选项：只许 if / ifnot / ifvar / done / once / set，要写 `-> 本剧本的节点`（跳回开场、跨剧本由 CheckAddonJumps 报）
    void CheckOpeningChoice(DlgLine l)
    {
        if (OpeningExtras(l) is { Count: > 0 } bad)
            Errors.Add(L($"第 {l.SourceLine} 行：开场选项上不能写 {string.Join(" / ", bad.Select(b => $"`{b}`"))} —— 开场选项只管什么时候出现、进哪个节点"
                + "（只认 if / ifnot / ifvar / done / once / set）；接任务 / 交东西写到后面的节点里",
                $"Line {l.SourceLine}: opening options can't carry {string.Join(" / ", bad.Select(b => $"`{b}`"))} — an opening option only says when it shows and which node it goes to (only if / ifnot / ifvar / done / once / set); put quest accepts and hand-overs in the nodes after it"));
        if (l.Target == null)
            Errors.Add(L($"第 {l.SourceLine} 行：开场选项要写去向 `-> 节点`（进本剧本的另一个节点）—— 不写去向点了就关对话，嵌在入口页上等于没加",
                $"Line {l.SourceLine}: an opening option needs a destination `-> node` (another node of this script) — without one, picking it closes the dialogue, so it adds nothing to the main page"));
        else if (l.Target.StartsWith('@'))
            Errors.Add(L($"第 {l.SourceLine} 行：开场选项不能直接 `-> {l.Target}` —— 开场选项要进本剧本的另一个节点，关对话 / 开交易页 / 回入口页写在那个节点里",
                $"Line {l.SourceLine}: an opening option can't go straight to `-> {l.Target}` — it has to enter another node of this script; closing the dialogue / opening trade / going back to the main page goes in that node"));
    }

    /// 开场选项上写了的、不许写的修饰符（bgm 写在选项上本来就报错，这里不重复）
    static List<string> OpeningExtras(DlgLine l)
    {
        var list = new List<string>();
        void Add(bool used, string key) { if (used) list.Add(key); }
        Add(l.Accepts.Count > 0, "accept");
        Add(l.Completes.Count > 0, "complete");
        Add(l.HandoverQuest != null, "handover");
        Add(l.SetStatuses.Count > 0, "setstatus");
        Add(l.Standing != null, "standing");
        Add(l.ConfirmKey != null, "confirm");
        Add(l.IfItems, "ifitems");
        Add(l.Audio != null, "audio");
        Add(l.Bg != null, "bg");
        Add(l.Always, "always");
        Add(l.Anims.Count > 0, "anim");
        Add(l.Voice != null, "voice");
        return list;
    }

    /// 跨剧本跳出去、跳回开场节点（含 confirm 的「否」）：回入口页一律写 `-> @start`
    void CheckAddonJumps(string? opening)
    {
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines))
        {
            if (DlgDocument.TryCrossScript(l.Target, out _, out _))
                Errors.Add(L($"第 {l.SourceLine} 行：加话剧本不能跨剧本跳转（`-> {l.Target}`）—— 嵌在原版入口页上的对话只在本剧本里走；回这个商人的入口页写 `-> @start`",
                    $"Line {l.SourceLine}: an add-on script can't jump to another script (`-> {l.Target}`) — dialogue embedded in a stock main page stays within its own script; to go back to this trader's main page write `-> @start`"));
            if (opening != null && (l.Target == opening || l.ConfirmNo == opening))
                Errors.Add(L($"第 {l.SourceLine} 行：加话剧本不能跳回开场节点 <{opening}> —— 开场节点的选项是嵌在原版商人入口页上的，回入口页写 `-> @start`",
                    $"Line {l.SourceLine}: an add-on script can't jump back to its opening node <{opening}> — the opening node's options are embedded in the stock trader's main page; to go back there write `-> @start`"));
        }
    }

    /// 旁白：原版商人的对话没有旁白，开场节点以外也一句都不许（开场节点的由 CheckOpening 报，这里跳过不重复）
    void CheckAddonNarration(string? opening)
    {
        foreach (var l in doc.Nodes.Where(n => n.Name != opening).SelectMany(n => n.Lines).Where(l => l.Kind == DlgKind.Narration))
            Errors.Add(L($"第 {l.SourceLine} 行：加话剧本不能写旁白（`>`）—— 原版商人的对话没有旁白；要交代的写进台词或选项里",
                $"Line {l.SourceLine}: an add-on script can't have narration (`>`) — stock traders' dialogue has no narration; put what you need to say in a line or an option"));
    }
}
