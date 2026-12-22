using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 编一份剧本要从外面拿的东西。命令行 dlgc 全在剧本旁边找（Beside）；
/// 编辑器按内容包填：剧本在包的 `scripts\`，任务在 `quests\`，背景在 `images\dialogue\`，声音在 `audio\`，抉择图在 `images\choices\`。
public sealed class BuildInputs
{
    /// 剧本（.dlg + .loc）所在目录：跨剧本跳转、跨剧本变量、金色访问顺着跳，都在这里找别的剧本
    public string ScriptDir = ".";
    /// 任务 `*.json`：`complete` 编成写变量还是交任务、章节任务、`ifitems`、金色访问、`done` 核对都要看
    public string QuestDir = "";
    /// 不读的任务文件（编辑器跳过上一次编出来的 `*_starter.json`，免得上一次的产出影响这一次）
    public Func<string, bool>? SkipQuestFile;
    /// 视频找同名海报的图片目录（没有 = null）
    public string? ImageDir;
    /// 语音 / BGM 文件目录（没有 = null，就不核对文件在不在）
    public string? AudioDir;
    /// 抉择图目录（包的 `images\choices\`；没有 = null，就不核对 `confirm` 的键有没有图）
    public string? ChoiceDir;
    /// 剧情提示「对话结束弹」：剧本名 → 节点 → 走到这个节点要写成 1 的变量（编辑器编 .hints 时算好给，见 HintFile.Marks）
    public Dictionary<string, Dictionary<string, List<string>>> HintMarks = new(StringComparer.Ordinal);
    public string NativeLang = "ch";
    /// 内容包名（编辑器传包文件夹名，同提示 id 用的那个；dlgc 是 `--pack`）。只有加话剧本（文件头 `addon`）用它：id 按「包名/剧本名」算
    /// （DlgDocument.IdName），没给就报错；别的剧本不看它
    public string PackName = "";

    /// dlgc 用：`quests\`、`images\dialogue\`、`images\choices\`、`audio\` 都在剧本旁边（提示记号只有编辑器给）
    public static BuildInputs Beside(string dlgPath, string nativeLang)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dlgPath)) ?? ".";
        var images = Path.Combine(dir, "images", "dialogue");
        var choices = Path.Combine(dir, "images", "choices");
        var audio = Path.Combine(dir, "audio");
        return new BuildInputs
        {
            ScriptDir = dir, QuestDir = Path.Combine(dir, "quests"), NativeLang = nativeLang,
            ImageDir = Directory.Exists(images) ? images : null,
            AudioDir = Directory.Exists(audio) ? audio : null,
            ChoiceDir = Directory.Exists(choices) ? choices : null,
        };
    }
}

/// 一份剧本编出来的东西。有错（Errors 非空）就没有产出。
public sealed class BuildResult
{
    public string Name = string.Empty;
    public List<string> Errors = new();
    public List<string> Warnings = new();
    /// 给人看的几行（商人、节点数、警告汇总…），dlgc 原样打印
    public List<string> Report = new();
    /// 产出：内容包里的相对路径（`dialogue\X.json`）→ 文件内容，按 dlgc 写盘的顺序
    public List<(string Path, string Text)> Files = new();
    /// 这份剧本的起点 id（`Ids.Make("startpoint", 剧本, 节点)` 那一串）：NPC 互动认节点用它，编辑器拿来核对
    public HashSet<string> StartPoints = new(StringComparer.Ordinal);
}

/// `.dlg` → 原生数据，一份一份编。命令行 dlgc（Program）和编辑器（保存即编译）都调这里，编法只有一份。
public static class Build
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // 中文不要被转成 \uXXXX —— 这些文件是人要看的
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// 产出文件的内容：缩进、中文原样、换行一律 \n
    public static string Text(object payload) => JsonSerializer.Serialize(payload, Json).Replace("\r\n", "\n");

    public static BuildResult One(string dlgPath, BuildInputs inp)
    {
        var r = new BuildResult { Name = Path.GetFileNameWithoutExtension(dlgPath) };
        var parser = new DlgParser();
        var doc = Load(dlgPath, r.Name, inp, parser, r.Warnings);
        r.Errors.AddRange(parser.Errors);
        if (r.Errors.Count > 0) return r;

        var e = Emit(doc, inp);
        r.Warnings.AddRange(e.Dialogue.Warnings);
        r.Warnings.AddRange(e.Zones.Warnings);
        // 触发点接章节 / 章节任务这种编不出来的、一行两个任务动作：整份剧本没有产出
        r.Errors.AddRange(e.Dialogue.Errors);
        r.Errors.AddRange(e.Zones.Errors);
        if (r.Errors.Count > 0) return r;

        r.Report.AddRange(Report(doc, e, r.Warnings));
        r.Report.Add(L($"  点访问走得到的任务 {e.Talk.Count} 个（金色访问）", $"  quests reachable through Visit: {e.Talk.Count} (gold Visit)"));
        Outputs(r, doc, e);
        if (e.Element["StartPoints"] is Dictionary<string, int> points) r.StartPoints.UnionWith(points.Keys);
        return r;
    }

    /// 一份剧本编出来的几样（给 Outputs / Report 用）
    sealed record Emitted(NativeEmitter Dialogue, Dictionary<string, object?> Element, ZoneEmitter Zones, List<object> ZoneList,
        StarterEmitter Starters, object? StarterQuests, TalkEmitter Talk, List<object> TalkList);

    static Emitted Emit(DlgDocument doc, BuildInputs inp)
    {
        var dialogue = new NativeEmitter(doc);
        var element = dialogue.Emit();
        var zones = new ZoneEmitter(doc);
        var zoneList = zones.Emit();
        var starters = new StarterEmitter(doc);
        var starterQuests = starters.Emit();
        var talk = new TalkEmitter(doc, dialogue, trader => LoadOther(trader, inp));
        return new Emitted(dialogue, element, zones, zoneList, starters, starterQuests, talk, talk.Emit());
    }

    /// 跨剧本跳转的目标剧本（同目录、文件名是商人 id），给金色访问的遍历用。读不到、有错就当走不过去
    static (DlgDocument Doc, NativeEmitter Native)? LoadOther(string traderId, BuildInputs inp)
    {
        var file = Path.Combine(inp.ScriptDir, traderId + ".dlg");
        if (!File.Exists(file)) return null;
        var parser = new DlgParser();
        var doc = Load(file, traderId, inp, parser, new List<string>());
        return parser.Errors.Count > 0 ? null : (doc, new NativeEmitter(doc));
    }

    /// 只编不写、不读 .loc：编辑器任务页给选项挂接 / 交 / 上交 / 改状态之前先试一下，挂上后这一行编译会报错就不挂。错误和 One 同一套，
    /// 只差一处：读进来以后外面的核对（跨剧本跳转、done 门、提示记号）报的错不挡着往下编 —— 那几样不影响编法，剧本别处写错时照样查得出这一行撞没撞；解析本身就错了的不编
    public static List<string> Check(string name, IReadOnlyList<string> lines, BuildInputs inp)
    {
        var parser = new DlgParser();
        var parsed = parser.Parse(name, lines);
        if (parser.Errors.Count > 0) return new List<string>(parser.Errors);
        var doc = Prepare(parsed, null, inp, parser, new List<string>());
        var errors = new List<string>(parser.Errors);
        var e = Emit(doc, inp);
        errors.AddRange(e.Dialogue.Errors);
        errors.AddRange(e.Zones.Errors);
        return errors;
    }

    static DlgDocument Load(string input, string name, BuildInputs inp, DlgParser parser, List<string> warnings)
    {
        var lines = File.ReadAllLines(input, new System.Text.UTF8Encoding(false));
        // 不是 UTF-8 存的（GBK / ANSI）：坏字节读出来全是 �，商人名、台词悄悄变成乱码进游戏
        var bad = Array.FindIndex(lines, l => l.Contains((char)0xFFFD));
        if (bad >= 0) parser.Errors.Add(L($"第 {bad + 1} 行：读出来是乱码（�）—— 这个文件不是 UTF-8 存的（多半是 GBK / ANSI），用 UTF-8 重新存一次",
            $"Line {bad + 1}: reads as garbled text (�) — this file isn't saved as UTF-8 (most likely GBK / ANSI); save it again as UTF-8"));
        return Prepare(parser.Parse(name, lines), input, inp, parser, warnings);
    }

    /// 读进来的剧本补上外面的东西（译文只在有文件时读：Check 不读）
    static DlgDocument Prepare(DlgDocument doc, string? input, BuildInputs inp, DlgParser parser, List<string> warnings)
    {
        warnings.AddRange(parser.Warnings);
        doc.NativeLang = inp.NativeLang;
        // 加话剧本的 id 带包名（两个包都给同一个商人加话不撞），没有包名就编不出来
        doc.PackName = inp.PackName;
        if (doc.Addon && inp.PackName.Length == 0)
            parser.Errors.Add(L($"第 {doc.AddonLine} 行：加话剧本要放在内容包里编 —— 它的 id 要带上包名（两个包给同一个商人加话才不会撞），"
                + "用编辑器打开内容包编",
                $"Line {doc.AddonLine}: an add-on script has to be built inside a content pack — its ids carry the pack name (so two packs adding lines to the same trader don't collide); open the content pack in the editor and build it there"));
        if (input != null) doc.Translations = LocFiles.LoadBeside(input, warnings);
        // 视频找同名剧照要用（原生对话播不了视频）
        doc.ImageDir = inp.ImageDir != null && Directory.Exists(inp.ImageDir) ? inp.ImageDir : null;
        // 语音 / BGM 文件在不在（缺了只警告）
        doc.AudioDir = inp.AudioDir != null && Directory.Exists(inp.AudioDir) ? inp.AudioDir : null;
        // 抉择窗的键有没有图（缺了只警告）
        doc.ChoiceDir = inp.ChoiceDir != null && Directory.Exists(inp.ChoiceDir) ? inp.ChoiceDir : null;
        // `complete <任务>` 要看任务本身有没有真目标，才知道编成「写变量」还是「交任务」
        doc.QuestData = LoadQuests(inp.QuestDir, inp.SkipQuestFile, parser.Errors);
        CheckCrossScripts(doc, inp.ScriptDir, parser.Errors);
        CheckDoneGates(doc, parser.Errors);
        CheckOptionDones(doc, parser.Errors);
        doc.VarOwners = VarOwners(doc, inp, warnings);
        doc.HintMarks = HintMarks(doc, inp.HintMarks, parser.Errors);
        CheckFileName(doc, parser.Errors, warnings);
        return doc;
    }

    /// 文件名是 24 位商人 id、trader 行却写了另一个：对话 id、起点 id 按文件名算，服务端刷兵 / 提示的 talk 也按文件名找，和 trader 行的商人对不上（警告）。
    /// 只差大小写报错：别的剧本跳过来按小写的商人 id 找对话，文件名带大写编出来的对话 id 对不上，游戏里跳不过去（trader 行本身带大写的解析时已经报错）
    static void CheckFileName(DlgDocument doc, List<string> errors, List<string> warnings)
    {
        if (!IsHex24(doc.Name) || doc.TraderId.Length == 0 || doc.Name == doc.TraderId) return;
        if (!doc.Name.Equals(doc.TraderId, StringComparison.OrdinalIgnoreCase))
            warnings.Add(L($"第 {doc.TraderLine} 行：文件名是商人 id {doc.Name}，`trader` 行写的却是 {doc.TraderId} —— 对话 id、起点 id 按文件名算，"
                + $"刷兵 / 提示的 talk 也按文件名找，两边对不上；把文件改名成 {doc.TraderId}.dlg，或者改 trader 行",
                $"Line {doc.TraderLine}: the file name is trader id {doc.Name} but the `trader` line says {doc.TraderId} — dialogue and start point ids come from the file name, and scripted spawns / hint `talk` entries look scripts up by file name too, so the two don't match; rename the file to {doc.TraderId}.dlg or change the trader line"));
        else if (doc.TraderId == doc.TraderId.ToLowerInvariant())
            errors.Add(L($"第 {doc.TraderLine} 行：文件名要和 trader 行一模一样（小写），改名成 {doc.TraderId}.dlg —— "
                + "对话 id 按文件名算，别的剧本跳过来时按小写的商人 id 找，只差大小写游戏里也跳不过去",
                $"Line {doc.TraderLine}: the file name must match the trader line exactly (lower case); rename it to {doc.TraderId}.dlg — the dialogue id comes from the file name and jumps from other scripts look for the lower-case trader id, so even a case difference breaks the jump in game"));
    }

    /// 这份剧本的「对话结束弹」记号。节点写错当场报错 —— 不然那条提示永远不会弹，要等玩家对完话才发现
    static Dictionary<string, List<string>> HintMarks(DlgDocument doc, Dictionary<string, Dictionary<string, List<string>>> all, List<string> errors)
    {
        var marks = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!all.TryGetValue(doc.Name, out var mine)) return marks;
        foreach (var (node, vars) in mine)
        {
            if (doc.Nodes.All(n => n.Name != node)) { errors.Add(L($"提示（对话结束弹）要的节点 <{node}> 在 {doc.Name}.dlg 里不存在",
                $"The hint (shown when the dialogue ends) needs node <{node}>, which doesn't exist in {doc.Name}.dlg")); continue; }
            marks[node] = vars.ToList();
        }
        return marks;
    }

    /// 这个剧本只读（`ifvar`）、别的剧本写（`set`）的变量 → 写它的剧本算 id 用的名字（同目录的 `*.dlg`，文件名 = 剧本名；加话剧本带包名，见 DlgDocument.IdName）。
    /// 好几个剧本都写的取文件名排第一的，并警告；本剧本自己写的、谁都不写的不进表。谁都不写的（名字不是 24 位 id）给一条警告（这个条件永远不成立，多半是名字拼错了），
    /// 包里手写数据（刷兵条目之类，PackDataText）里出现了这个变量 id 的不报 —— 是数据写的
    static Dictionary<string, string> VarOwners(DlgDocument doc, BuildInputs inp, List<string> warnings)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = doc.Nodes.SelectMany(n => n.Lines).ToList();
        var own = lines.SelectMany(l => l.Sets).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var read = lines.SelectMany(l => l.IfVars).Select(VarName).Where(n => !own.Contains(n)).ToHashSet(StringComparer.Ordinal);
        if (read.Count == 0) return owners;
        FindOwners(doc, inp.ScriptDir, read, owners, warnings);
        string? data = null;   // 要用到才读
        foreach (var l in lines)
            foreach (var name in l.IfVars.Select(VarName).Where(n => read.Remove(n) && !owners.ContainsKey(n) && !IsHex24(n)))
            {
                data ??= PackDataText(inp.QuestDir);
                if (data.Contains(Ids.Make("var", doc.IdName, name), StringComparison.OrdinalIgnoreCase)) continue;
                warnings.Add(L($"第 {l.SourceLine} 行：`ifvar {name}` 读的变量，这个目录里没有哪份剧本 `set` 它 —— 这个条件永远不成立（名字拼错了？）"
                    + "（或者是剧情包数据里写的变量）",
                    $"Line {l.SourceLine}: no script in this folder `set`s the variable `ifvar {name}` reads — this condition can never hold (misspelled name?) (or it's a variable the pack's data writes)"));
            }
        return owners;
    }

    static readonly string[] PackDataDirs = ["spawns", "npcs", "effects", "playerspawn"];

    /// 包里手写数据（`spawns\` `npcs\` `effects\` `playerspawn\` 下的 `*.json`）的全文。包 = 任务目录的上一级
    /// （编辑器：内容包\quests；dlgc：剧本旁边的 quests\，这几个文件夹也放剧本旁边）。文件夹不在、读不了都当没有
    static string PackDataText(string questDir)
    {
        var pack = questDir.Length == 0 ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(questDir)));
        if (pack == null) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var sub in PackDataDirs)
        {
            try
            {
                foreach (var f in Directory.GetFiles(Path.Combine(pack, sub), "*.json"))
                    try { sb.Append(File.ReadAllText(f)).Append('\n'); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // 文件夹不在（DirectoryNotFoundException 也是 IOException）
        }
        return sb.ToString();
    }

    static bool IsHex24(string s) => s.Length == 24 && s.All(Uri.IsHexDigit);

    /// 同目录别的剧本里谁 `set` 了这些变量（见 VarOwners）
    static void FindOwners(DlgDocument doc, string srcDir, HashSet<string> read, Dictionary<string, string> owners, List<string> warnings)
    {
        foreach (var file in Directory.GetFiles(srcDir, "*.dlg").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var other = Path.GetFileNameWithoutExtension(file);
            if (other == doc.Name) continue;
            var parsed = new DlgParser().Parse(other, File.ReadAllLines(file, new System.Text.UTF8Encoding(false)));
            parsed.PackName = doc.PackName;   // 写变量的是加话剧本的话，变量 id 按它的「包名/剧本名」算
            foreach (var name in parsed.Nodes.SelectMany(n => n.Lines).SelectMany(l => l.Sets).Select(s => s.Name).Distinct())
            {
                if (!read.Contains(name)) continue;
                if (owners.TryGetValue(name, out var first)) warnings.Add(L($"变量 `{name}` 在 {first} 和 {other} 两个剧本里都写了，这里读的是 {first} 写的那个",
                    $"Variable `{name}` is set in two scripts, {first} and {other}; this one reads the one {first} sets"));
                else owners[name] = parsed.IdName;
            }
        }
    }

    /// ⚠️ 和 NativeEmitter.VarCond 一样切名字（不 Trim），两边查表用的键才一致
    static string VarName(string expr)
    {
        var eq = expr.IndexOf('=');
        return eq < 0 ? expr : expr[..eq];
    }

    /// 触发点的 `done <条件id>` 必须真是那条任务的目标：写错了门永远开不了，要等玩家走到那儿才发现
    static void CheckDoneGates(DlgDocument doc, List<string> errors)
    {
        foreach (var t in doc.Triggers.Where(t => t.IfDone != null && t.If != null))
        {
            var alias = DlgParser.IfLeft(t.If!);
            var questId = doc.Quests.GetValueOrDefault(alias, alias);
            if (!doc.QuestData.TryGetValue(questId, out var quest) || !HasObjective(quest, t.IfDone!))
                errors.Add(L($"第 {t.SourceLine} 行：`done {t.IfDone}` 不是任务 {alias} 的目标", $"Line {t.SourceLine}: `done {t.IfDone}` is not an objective of quest {alias}"));
        }
    }

    /// 选项的 `done <目标id>` 要是任务库里某条任务的目标：写错了这条选项永远不出来，要等玩家走到那儿才发现。
    /// 不是 24 位 id 的解析时已经报过（DlgParser.CheckLineQuests），这里不重复报
    static void CheckOptionDones(DlgDocument doc, List<string> errors)
    {
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines))
            foreach (var d in l.IfDones.Where(d => IsHex24(d) && QuestKinds.ObjectiveOwner(doc, d) == null))
                errors.Add(L($"第 {l.SourceLine} 行：`done {d}` 不是任务库里哪条任务的目标（要写任务页里某个目标的 24 位 id）",
                    $"Line {l.SourceLine}: `done {d}` is not an objective of any quest in the quest library (write the 24-character id of an objective from the Quests page)"));
    }

    /// 形状不对的任务（conditions 不是对象、条目不是对象、id 不是字符串）当没有这个目标，不抛异常
    static bool HasObjective(JsonElement quest, string conditionId) =>
        quest.TryGetProperty("conditions", out var conds) && conds.ValueKind == JsonValueKind.Object
        && conds.TryGetProperty("AvailableForFinish", out var aff) && aff.ValueKind == JsonValueKind.Array
        && aff.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String && id.GetString() == conditionId);

    /// `-> 商人id:节点`：目标剧本要在同一个目录、文件名是商人 id。对不上的当场报错 —— 不然要等走到那一句，对话才会在游戏里断掉
    static void CheckCrossScripts(DlgDocument doc, string dir, List<string> errors)
    {
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines))
        {
            if (!DlgDocument.TryCrossScript(l.Target, out var trader, out var node)) continue;
            var file = Path.Combine(dir, trader + ".dlg");
            if (!File.Exists(file)) { errors.Add(L($"第 {l.SourceLine} 行：跨剧本跳转的剧本 {trader}.dlg 不在同一个目录",
                $"Line {l.SourceLine}: the script {trader}.dlg of this cross-script jump is not in the same folder")); continue; }
            var other = new DlgParser().Parse(trader, File.ReadAllLines(file, new System.Text.UTF8Encoding(false)));
            var lower = trader.ToLowerInvariant();
            // 跳转里的商人 id 带大写（文件系统不分大小写，文件找得到）：对话 id 按小写算，游戏里跳不过去
            if (other.TraderId != trader)
                errors.Add(trader != lower && other.TraderId == lower ? L($"第 {l.SourceLine} 行：跳转里的商人 id 写成小写（`-> {lower}:{node}`）",
                    $"Line {l.SourceLine}: write the trader id in the jump in lower case (`-> {lower}:{node}`)")
                    : L($"第 {l.SourceLine} 行：{trader}.dlg 的 trader 行写的是 {other.TraderId}，和文件名对不上",
                        $"Line {l.SourceLine}: the trader line of {trader}.dlg says {other.TraderId}, which doesn't match its file name"));
            // 加话剧本嵌在原版商人入口页上（DlgParser.Addon.cs），只能从入口页进
            if (other.Addon) errors.Add(L($"第 {l.SourceLine} 行：{trader}.dlg 是加话剧本（addon），不能从别的剧本跳进去 —— 它只能从原版商人的入口页进",
                $"Line {l.SourceLine}: {trader}.dlg is an add-on script (addon); other scripts can't jump into it — it can only be entered from the stock trader's main page"));
            var target = other.Nodes.FirstOrDefault(n => n.Name == node);
            if (target == null) errors.Add(L($"第 {l.SourceLine} 行：跨剧本跳转的节点 <{node}> 在 {trader}.dlg 里不存在",
                $"Line {l.SourceLine}: node <{node}> of this cross-script jump doesn't exist in {trader}.dlg"));
            // 一句台词都没有的节点：那个号上没有台词，原生落到它后面的节点上（同 DlgParser.CheckEmptyTargets）
            else if (target.Lines.All(x => x.Kind == DlgKind.Comment)) errors.Add(L($"第 {l.SourceLine} 行：跨剧本跳转去 {trader}.dlg 的 <{node}>，可那个节点一句台词都没有",
                $"Line {l.SourceLine}: the cross-script jump goes to <{node}> in {trader}.dlg, but that node has no lines at all"));
        }
    }

    /// 产出，按 dlgc 写盘的顺序：dialogue / zones / media / finish / quests\*_starter / confirm / standing / talk，最后是 NewOutputs 的 fail / screens / scene
    static void Outputs(BuildResult r, DlgDocument doc, Emitted e)
    {
        var name = doc.Name;
        var d = e.Dialogue;
        void Add(string dir, object payload) => r.Files.Add((Path.Combine(dir, name + ".json"), Text(payload)));
        Add("dialogue", new Dictionary<string, object?> { ["elements"] = new List<object> { e.Element } });
        if (e.ZoneList.Count > 0) Add("zones", e.ZoneList);
        // 台词 → 背景图 / 视频（还有语音 / BGM），客户端插件自己画（局内对话原生不显示背景）
        if (d.Media.Count > 0) Add("media", d.Media);
        // 由对话（和触发点）完成的任务。单独一个目录：quests\ 下的文件全会被当任务表读
        if (FinishTable(d, e.Zones) is { } finish) Add("finish", finish);
        // 启动器单独一个任务文件：它不属于任何一章，和章节任务放一起会让「一个任务文件 = 一章」归属乱掉
        if (e.StarterQuests != null) r.Files.Add((Path.Combine("quests", name + "_starter.json"), Text(e.StarterQuests)));
        // 抉择窗给客户端插件，好感度给服务端
        if (d.Confirms.Count > 0) Add("confirm", d.Confirms);
        if (d.StandingChanges.Count > 0) Add("standing", d.StandingChanges);
        // 点访问走得到的任务选项：客户端拿它点亮金色电话和金色访问（TalkEmitter）；文件头 tab 也写在这里
        if (e.TalkList.Count > 0 || doc.Tab != null) Add("talk", TalkFile(doc, e.TalkList));
        NewOutputs(Add, doc, e);
    }

    /// `finish\`：variable = 对话 complete / setstatus Success ＋ 触发点 finish（同一个任务两边写的是同一个变量），handIn = 对话 ＋ 触发点交的任务
    static Dictionary<string, object?>? FinishTable(NativeEmitter d, ZoneEmitter z)
    {
        var variable = new Dictionary<string, string>(d.DialogueFinished);
        foreach (var (q, v) in z.Finished) variable.TryAdd(q, v);
        var handIn = new HashSet<string>(d.HandIn, StringComparer.OrdinalIgnoreCase);
        handIn.UnionWith(z.HandIn);
        if (variable.Count == 0 && handIn.Count == 0) return null;
        return new Dictionary<string, object?>
        {
            ["variable"] = variable,
            ["handIn"] = handIn.OrderBy(x => x, StringComparer.Ordinal).ToList()
        };
    }

    /// `talk\`：`{ trader, options: [{ quest, status, [badge:false] }], [tab: { quest, status }] }`
    static Dictionary<string, object?> TalkFile(DlgDocument doc, List<object> options)
    {
        var file = new Dictionary<string, object?> { ["trader"] = doc.TraderId, ["options"] = options };
        if (doc.Tab is { } tab && QuestStatuses.TryParse(tab.Statuses, out var statuses, out _))
            file["tab"] = new Dictionary<string, object?>
            {
                ["quest"] = doc.Quests.GetValueOrDefault(tab.Quest, tab.Quest),
                ["status"] = QuestStatuses.ToNames(statuses)
            };
        return file;
    }

    /// 另外三种产出：`fail\` = `{ 任务id: 失败变量id }`（对话 setstatus Fail ＋ 触发点 fail，服务端补失败条件）；
    /// `screens\` = `{ 台词id: "Services" }`（`@services`，客户端切页）；`scene\` = `{ trader, scene }`（文件头 scene，`auto` 换成商人 id，客户端只在点访问时加载）
    static void NewOutputs(Action<string, object> add, DlgDocument doc, Emitted e)
    {
        var failed = new Dictionary<string, string>(e.Dialogue.Failed);
        foreach (var (q, v) in e.Zones.Failed) failed.TryAdd(q, v);
        if (failed.Count > 0) add("fail", failed);
        if (e.Dialogue.Screens.Count > 0) add("screens", e.Dialogue.Screens);
        if (doc.Scene != null)
            add("scene", new Dictionary<string, object?> { ["trader"] = doc.TraderId, ["scene"] = doc.Scene == "auto" ? doc.TraderId : doc.Scene });
    }

    static IEnumerable<string> Report(DlgDocument doc, Emitted e, List<string> warnings)
    {
        var langs = new List<string> { doc.NativeLang };
        langs.AddRange(doc.Translations.Keys.Where(l => l != doc.NativeLang));
        var dialogue = e.Dialogue;
        yield return L($"  商人 {doc.TraderName} ({doc.TraderId}) · 入口 {doc.StartNode ?? "(无)"}", $"  trader {doc.TraderName} ({doc.TraderId}) · entry {doc.StartNode ?? "(none)"}");
        yield return L($"  节点 {doc.Nodes.Count} 个 · 台词 {dialogue.LineCount} 句 · 状态 {dialogue.StateCount} 步"
            + $" · 任务别名 {doc.Quests.Count} 个 · 语言 {string.Join('/', langs)}",
            $"  nodes {doc.Nodes.Count} · lines {dialogue.LineCount} · states {dialogue.StateCount} · quest aliases {doc.Quests.Count} · languages {string.Join('/', langs)}");
        yield return L($"  触发区域 {e.Zones.Count} 个 · 章节启动器 {e.Starters.Count} 条", $"  trigger zones {e.Zones.Count} · chapter starters {e.Starters.Count}");
        var jumps = doc.Nodes.SelectMany(n => n.Lines).Count(l => DlgDocument.TryCrossScript(l.Target, out _, out _));
        if (jumps + dialogue.Confirms.Count + dialogue.StandingChanges.Count > 0)
            yield return L($"  跨剧本跳转 {jumps} 处 · 抉择窗 {dialogue.Confirms.Count} 个 · 好感度 {dialogue.StandingChanges.Count} 处",
                $"  cross-script jumps {jumps} · key choice windows {dialogue.Confirms.Count} · standing changes {dialogue.StandingChanges.Count}");
        if (NewFeatures(doc, e) is { } extra) yield return extra;
        if (warnings.Count == 0) { yield return L("  没有警告。", "  No warnings."); yield break; }
        yield return L($"  {warnings.Count} 条警告：", $"  {warnings.Count} warning(s):");
        // 只差行号的合成一条，不然真正要紧的警告会被淹掉
        foreach (var g in warnings.GroupBy(w => LineNo.Replace(w, "")))
            yield return g.Count() == 1 ? $"    ! {g.First()}" : L($"    ! {g.Key}（共 {g.Count()} 处，第一处在{LineNo.Match(g.First()).Value.TrimEnd('：')}）",
                $"    ! {g.Key} ({g.Count()} places, the first on line {LineOf(g.First())})");
    }

    /// 报错开头的行号（中英两种：「第 N 行：」/「Line N: 」）
    static readonly Regex LineNo = new(@"^(?:第 \d+ 行：|Line \d+: )");

    /// 报告里「用了哪些写法」那一行（一样都没用就不写）
    static string? NewFeatures(DlgDocument doc, Emitted e)
    {
        var lines = doc.Nodes.SelectMany(n => n.Lines).ToList();
        var parts = new List<string>();
        void Count(string what, int n) { if (n > 0) parts.Add($"{what} {n}"); }
        if (doc.Addon) parts.Add(L($"加话剧本（addon，id 按 {doc.IdName} 算）", $"add-on script (addon, ids from {doc.IdName})"));
        Count(L("入口路由 when", "entry routes (when)"), doc.WhenRules.Count);
        if (doc.First != null) parts.Add($"first <{doc.First}>");
        if (doc.Tab != null) parts.Add(L("tab（访问按钮的门）", "tab (Visit button gate)"));
        if (doc.Scene != null) parts.Add(L($"3D 场景 {doc.Scene}", $"3D scene {doc.Scene}"));
        Count(L("只出一次的选项", "once-only options"), lines.Count(l => l.Once));
        Count(L("always 选项", "always options"), lines.Count(l => l.Always));
        Count("setstatus", lines.Sum(l => l.SetStatuses.Count));
        Count(L("判失败的任务", "failed quests"), e.Dialogue.Failed.Count + e.Zones.Failed.Count);
        Count(L("触发点任务动作", "trigger point quest actions"), e.Zones.QuestActions);
        Count(L("服务页", "services pages"), e.Dialogue.Screens.Count);
        Count(L("语音", "voice lines"), lines.Count(l => l.Audio != null));
        Count(L("BGM 节点", "BGM nodes"), doc.Nodes.Count(n => n.Bgm != null));
        return parts.Count == 0 ? null : "  " + string.Join(" · ", parts);
    }

    /// 任务 `*.json`：`{ "<任务id>": { …任务… } }`。读不动的文件（写坏了、被占着）报错：任务库缺一份，接 / 交编出来就是错的
    static Dictionary<string, JsonElement> LoadQuests(string dir, Func<string, bool>? skip, List<string> errors)
    {
        var all = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (dir.Length == 0 || !Directory.Exists(dir)) return all;
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (skip?.Invoke(file) == true) continue;
            try
            {
                using var doc = JsonDocument.Parse(NoBom(File.ReadAllBytes(file)),
                    new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Object) all[p.Name] = p.Value.Clone();
            }
            catch (Exception e)
            {
                errors.Add(L($"任务文件 {Path.GetFileName(file)} 读不动（{e.Message}）—— 少了它，`complete` 编成哪种、哪些是章节任务都认不准，"
                    + "编出来的对话会卡住；修好这个文件（或者关掉占着它的程序）再编",
                    $"Can't read quest file {Path.GetFileName(file)} ({e.Message}) — without it the build can't tell how to build `complete` or which quests are chapter quests, and the dialogue would get stuck; fix the file (or close the program holding it) and build again"));
            }
        }
        return all;
    }

    /// 去掉开头的 UTF-8 BOM（PowerShell 5.1 / 老记事本存的会带）：按字节解析的 JsonDocument.Parse 不认它；没有 BOM 原样交回
    static ReadOnlyMemory<byte> NoBom(byte[] bytes) =>
        bytes.AsMemory(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0);
}
