using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 编 .hints 要从外面拿的东西（内容包里的任务、剧本）。调用方读好了给，这里不碰盘。
public sealed class HintInputs
{
    /// 内容包的名字（文件夹名）：提示 id 按它算，换了名字 id 就全换
    public string Pack = "";
    /// 目标 id → 它所在的任务 id（hint: done 要靠它找任务）
    public Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);
    /// 商人名（剧本 trader 行里的名字）/ 剧本名 → 剧本名（= 商人 id = .dlg 文件名）
    public Dictionary<string, string> Traders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<string>> questNames = new(StringComparer.Ordinal);

    /// 任务名当一个「词」用：掐掉首尾空白，中间的空白换成下划线（一行按空格切词，名字里不能有空格）
    public static string NameKey(string name) => Regex.Replace(name.Trim(), @"\s+", "_");

    /// 登记一条任务的名字（任务文件里的 QuestName）。没名字的不登记，只能写 24 位 id
    public void AddQuest(string id, string? questName)
    {
        if (string.IsNullOrWhiteSpace(questName)) return;
        var key = NameKey(questName);
        if (!questNames.TryGetValue(key, out var ids)) questNames[key] = ids = new List<string>();
        if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
    }

    /// 叫这个名字的任务（0 个 = 找不到，多于 1 个 = 重名）
    public IReadOnlyList<string> QuestIds(string word) =>
        questNames.TryGetValue(NameKey(word), out var ids) ? ids : Array.Empty<string>();
}

/// 剧情提示小窗（新手教程右侧那个窗）：内容包里手写的 hints\*.hints → hints\<文件名>.json。一个对象编一个包的全部 .hints（一模一样的触发条件跨文件也要排序号），
/// 写错了一律报错点名，不静默跳过。if / quest 里的任务写任务名（任务库里的 QuestName，空格写成 _）或 24 位 id。
/// ⚠️ 标题 / 正文跟着条目走（titles / texts：语言 → 文字，服务端 LocaleInjector 登记成文案键），不能并进 locales\：那几份文件归编辑器的任务页管，
/// 编译往里写，任务页下一次保存就会报「文件被别人改过」。一条提示一行，译文缩进写在下面：
///   hint: raid Sandbox,Sandbox_high (114.02, 27.35, 16.84) dist 5 if 任务名=Started once "标题" "正文"
///     en: Title | Body
///   hint: raid TarkovStreets enter if 任务名=Started "标题" "正文"
///   hint: quest 任务名=AvailableForFinish "标题" "正文"
///   hint: done <目标id> "标题" "正文"
///   hint: talk <商人> <节点> "标题" "正文"
public sealed partial class HintFile
{
    public sealed record Problem(string File, int Line, string Why);

    sealed class Def
    {
        public string File = "", Kind = "";
        public int Line;
        public List<string> Maps = new();
        public double[]? Pos;
        public double Radius = -1, Enter = -1;
        public string? GateQuest, Quest, Condition, Trader, Node;
        public List<string> GateStatus = new(), QuestStatus = new();
        public bool Once;
        public string Title = "", Text = "";
        public readonly Dictionary<string, (string Title, string Text)> Tr = new(StringComparer.OrdinalIgnoreCase);
    }

    static readonly Regex Quote = new("\"([^\"]*)\"");
    static readonly Regex Vec = new(@"\(([^)]*)\)");
    static readonly Regex TrLine = new(@"^\s+([A-Za-z]{2}(?:-[A-Za-z]{2})?)\s*:\s*(.*)$");
    static readonly Regex Hex24 = new("^[0-9a-fA-F]{24}$");
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// 游戏的地图 id（SPT_Data\database\locations\*\base.json 的 Id），只用来提醒写错的地图名
    static readonly string[] KnownMaps =
    {
        "bigmap", "factory4_day", "factory4_night", "factory_event", "Icebreaker", "Interchange", "laboratory", "laboratory_dark",
        "laboratory_event", "Labyrinth", "Lighthouse", "Lighthouse2", "RezervBase", "Sandbox", "Sandbox_high", "Sandbox_start",
        "Shoreline", "Suburbs", "TarkovStreets", "Terminal", "Town", "Woods"
    };

    /// 地图 id 名单（编辑器的提示窗页列出来给人挑；.dlg 的战局触发点也拿它提醒写错的地图名）
    public static IReadOnlyList<string> Maps => KnownMaps;

    readonly HintInputs inp;
    /// 只读不编（Read）：任务名查不到也照收，原样留着那个词 —— 编辑器要把这条读出来给人改
    readonly bool lenient;
    readonly Dictionary<string, int> seeds = new(StringComparer.Ordinal);

    public readonly List<Problem> Errors = new();
    /// 只提醒、不拦的（地图名不在名单里）
    public readonly List<string> Notes = new();
    /// 产出：包里的相对路径（hints\X.json）→ 文件内容
    public readonly List<(string Path, string Text)> Files = new();
    /// 剧本名 → 节点 → 「走到了」变量：交给编译器（BuildInputs.HintMarks，对话结束弹）
    public readonly Dictionary<string, Dictionary<string, List<string>>> Marks = new(StringComparer.Ordinal);

    public HintFile(HintInputs inputs) => inp = inputs;

    HintFile(bool lenient) : this(new HintInputs()) => this.lenient = lenient;

    /// 编一份 .hints（fileName 只要文件名）。按文件名排好序一份一份喂，id 的序号才稳
    public void Add(string fileName, IReadOnlyList<string> lines)
    {
        var list = new JsonArray();
        foreach (var h in Parse(fileName, lines)) list.Add(Emit(h, Id(h)));
        Files.Add((Path.Combine("hints", Path.GetFileNameWithoutExtension(fileName) + ".json"), list.ToJsonString(Pretty).Replace("\r\n", "\n")));
    }

    // ───────────────────────── 读 ─────────────────────────

    List<Def> Parse(string name, IReadOnlyList<string> lines)
    {
        var list = new List<Def>();
        Def? current = null;
        var failed = false;   // 上一条 hint: 行写错了：它下面的译文行不再另外报错
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i].TrimEnd();
            var t = raw.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            var tr = TrLine.Match(raw);
            if (tr.Success)
            {
                if (current != null) AddTranslation(current, tr.Groups[1].Value, tr.Groups[2].Value.Trim(), i + 1);
                else if (!failed) Error(name, i + 1, L("这条译文前面没有能挂上的 hint: 行", "there's no hint: line above for this translation to belong to"));
                continue;
            }
            current = t.StartsWith("hint:", StringComparison.OrdinalIgnoreCase) ? ParseHint(t[5..].Trim(), name, i + 1) : null;
            if (current == null && !t.StartsWith("hint:", StringComparison.OrdinalIgnoreCase))
                Error(name, i + 1, L("看不懂，要以 hint: 开头（译文行要缩进）", "can't read this; lines start with hint: (translation lines are indented)"));
            failed = current == null;
            if (current != null) list.Add(current);
        }
        return list;
    }

    Def? ParseHint(string v, string file, int ln)
    {
        var h = new Def { File = file, Line = ln };
        var quotes = Quote.Matches(v).Select(m => m.Groups[1].Value.Replace("\\n", "\n")).ToList();
        if (quotes.Count is < 1 or > 2) return Error(file, ln, L("要写 \"标题\" \"正文\"（或者只写 \"标题\"），用英文双引号", "write \"title\" \"text\" (or just \"title\") with straight double quotes"));
        h.Title = quotes[0].Trim();
        h.Text = quotes.Count > 1 ? quotes[1].Trim() : "";
        if (h.Title.Length == 0) return Error(file, ln, L("标题是空的", "the title is empty"));
        v = Quote.Replace(v, " ");
        var vec = Vec.Match(v);
        if (vec.Success)
        {
            h.Pos = Vector(vec.Groups[1].Value);
            if (h.Pos == null) return Error(file, ln, L($"坐标看不懂：({vec.Groups[1].Value})", $"can't read the coordinates: ({vec.Groups[1].Value})"));
            v = Vec.Replace(v, " ", 1);
        }
        var tok = v.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        h.Kind = tok.Length > 0 ? tok[0].ToLowerInvariant() : "";
        return Body(h, tok) ? h : null;
    }

    bool Body(Def h, string[] tok)
    {
        var need = h.Kind switch { "raid" or "quest" or "done" => 2, "talk" => 3, _ => -1 };
        if (need < 0) return Fail(h, L($"不认识的类型 '{(tok.Length > 0 ? tok[0] : "")}'（只有 raid / quest / done / talk）",
            $"unknown type '{(tok.Length > 0 ? tok[0] : "")}' (only raid / quest / done / talk)"));
        if (tok.Length < need) return Fail(h, h.Kind == "talk" ? L("talk 后面要写 商人 节点", "talk needs a trader and a node after it") : L($"{h.Kind} 后面缺东西", $"{h.Kind} is missing something after it"));
        if (h.Kind != "raid" && h.Pos != null) return Fail(h, L("只有 raid 能写坐标", "only raid can have coordinates"));
        return h.Kind switch
        {
            "raid" => Raid(h, tok),
            "quest" => Gate(h, tok[1], quest: true) && Options(h, tok, 2),
            "done" => Condition(h, tok[1]) && Options(h, tok, 2),
            _ => Talk(h, tok[1], tok[2]) && Options(h, tok, 3)
        };
    }

    /// `raid 地图[,地图] (x, y, z) dist 半径 …` 或 `raid 地图 enter [秒] …`
    bool Raid(Def h, string[] tok)
    {
        h.Maps = tok[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        foreach (var m in h.Maps)
        {
            if (m.Equals("hideout", StringComparison.OrdinalIgnoreCase)) return Fail(h, L("藏身处里没有这个提示窗，只能写战局地图", "hint windows don't show in the hideout; use raid maps only"));
            if (!KnownMaps.Contains(m, StringComparer.OrdinalIgnoreCase))
                Notes.Add(L($"注意：{h.File} 第 {h.Line} 行的地图 {m} 不在 1.3 的地图名单里，写错了的话这条提示永远不会弹",
                    $"Note: map {m} on line {h.Line} of {h.File} is not in the 1.3 map list; if it's misspelled, this hint will never show"));
        }
        if (!Options(h, tok, 2)) return false;
        if (h.Enter >= 0 && h.Pos != null) return Fail(h, L("坐标和 enter 只能写一个", "use either coordinates or enter, not both"));
        if (h.Enter < 0 && h.Pos == null) return Fail(h, L("要写坐标 (x, y, z) + dist 半径，或者写 enter（进图就弹）", "write coordinates (x, y, z) + dist radius, or enter (shows on entering the map)"));
        if (h.Pos != null && h.Radius <= 0) return Fail(h, L("坐标后面要写 dist 半径（米）", "coordinates need dist radius (meters) after them"));
        return true;
    }

    /// 行尾的修饰：`if 任务=状态` / `once`，raid 另外还有 `dist N` / `rN` / `enter [秒]`
    bool Options(Def h, string[] tok, int from)
    {
        for (var i = from; i < tok.Length; i++)
        {
            var t = tok[i].ToLowerInvariant();
            var next = i + 1 < tok.Length ? tok[i + 1] : "";
            if (h.Kind == "raid" && RaidOption(h, t, next, ref i)) continue;
            if (t == "if" && next.Length > 0) { if (!Gate(h, next, quest: false)) return false; i++; }
            else if (t == "once") h.Once = true;
            else return Fail(h, L($"看不懂 '{tok[i]}'", $"can't read '{tok[i]}'"));
        }
        return true;
    }

    static bool RaidOption(Def h, string t, string next, ref int i)
    {
        if ((t == "dist" || t == "radius") && Number(next, out var d)) { h.Radius = d; i++; return true; }
        if (t.Length > 1 && t[0] == 'r' && Number(t[1..], out var r)) { h.Radius = r; return true; }
        if (t != "enter") return false;
        h.Enter = 0;
        if (Number(next, out var s)) { h.Enter = s; i++; }
        return true;
    }

    /// `任务=状态[/状态]`（没写状态 = Started）。quest: true 是 `hint: quest` 本身，false 是 `if` 门
    bool Gate(Def h, string expr, bool quest)
    {
        var eq = expr.IndexOf('=');
        if (QuestId(h, eq < 0 ? expr : expr[..eq]) is not { } id) return false;
        var states = new List<string>();
        foreach (var s in (eq < 0 ? "Started" : expr[(eq + 1)..]).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var known = QuestStatuses.Names.FirstOrDefault(k => k.Equals(s, StringComparison.OrdinalIgnoreCase));
            if (known == null) return Fail(h, L($"不认识的任务状态 '{s}'", $"unknown quest status '{s}'"));
            states.Add(known);
        }
        if (states.Count == 0) return Fail(h, L($"'{expr}' 等号后面要写状态", $"'{expr}' needs a status after the equals sign"));
        if (quest) { h.Quest = id; h.QuestStatus = states; }
        else { h.GateQuest = id; h.GateStatus = states; }
        return true;
    }

    /// 24 位 id 原样认；别的当任务名去任务库里找（找不到 / 重名都点名）
    string? QuestId(Def h, string word)
    {
        if (lenient) return word;
        if (Hex24.IsMatch(word)) return word.ToLowerInvariant();
        var ids = inp.QuestIds(word);
        if (ids.Count == 1) return ids[0];
        Fail(h, ids.Count == 0
            ? L($"任务 '{word}' 在任务库里找不到（写任务名或者 24 位 id；任务名里的空格写成 _）", $"quest '{word}' isn't in the quest library (write the quest name or its 24-character id; spaces in names become _)")
            : L($"叫 '{word}' 的任务在任务库里有 {ids.Count} 条（{string.Join("、", ids)}），这里改写 24 位 id",
                $"the quest library has {ids.Count} quests called '{word}' ({string.Join(", ", ids)}); write the 24-character id here instead"));
        return null;
    }

    bool Condition(Def h, string id)
    {
        if (!Hex24.IsMatch(id)) return Fail(h, L($"目标要写 24 位 id：'{id}'", $"objectives are written as 24-character ids: '{id}'"));
        h.Condition = id.ToLowerInvariant();
        return true;
    }

    bool Talk(Def h, string trader, string node)
    {
        h.Trader = trader;
        h.Node = node.Trim('<', '>');
        return h.Node.Length > 0 || Fail(h, L("节点名是空的", "the node name is empty"));
    }

    /// `  en: 标题 | 正文`（提示只有标题时整行就是标题）
    void AddTranslation(Def h, string lang, string text, int ln)
    {
        var bar = text.IndexOf('|');
        if (h.Text.Length > 0 && bar < 0) { Error(h.File, ln, L("译文要写成 标题 | 正文", "write the translation as title | text")); return; }
        if (h.Tr.ContainsKey(lang)) { Error(h.File, ln, L($"{lang} 的译文写了两次", $"the {lang} translation is written twice")); return; }
        var title = (bar < 0 ? text : text[..bar]).Trim();
        var body = (bar < 0 ? "" : text[(bar + 1)..]).Trim().Replace("\\n", "\n");
        h.Tr[lang.ToLowerInvariant()] = (title, body);
    }

    static double[]? Vector(string text)
    {
        var parts = text.Split(',');
        if (parts.Length != 3) return null;
        var v = new double[3];
        for (var i = 0; i < 3; i++)
            if (!Number(parts[i].Trim(), out v[i])) return null;
        return v;
    }

    static bool Number(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);

    Def? Error(string file, int ln, string why)
    {
        Errors.Add(new Problem(file, ln, why));
        return null;
    }

    bool Fail(Def h, string why)
    {
        Error(h.File, h.Line, why);
        return false;
    }

    // ───────────────────────── 写 ─────────────────────────

    /// 提示的 id：按「什么时候弹」算、不看文字 —— 改错别字不会让「只弹一次」的提示再弹一遍；一模一样的触发条件写了两条的，第二条起后面加序号。
    /// 任务写名字还是写 id 算出来一样（先换成 id 再算）；talk 的商人按原词算，写名字和写 id 算出来不一样（换写法 = 换 id，弹过的会再弹）
    string Id(Def h)
    {
        var gate = h.GateQuest == null ? "" : $"{h.GateQuest}={string.Join('/', h.GateStatus)}";
        var maps = string.Join(',', h.Maps.Select(m => m.ToLowerInvariant()).OrderBy(m => m, StringComparer.Ordinal));
        var seed = h.Kind switch
        {
            "raid" when h.Pos != null => FormattableString.Invariant($"raid|{maps}|{h.Pos[0]:F2},{h.Pos[1]:F2},{h.Pos[2]:F2}|{gate}"),
            "raid" => $"enter|{maps}|{gate}",
            "quest" => $"quest|{h.Quest}={string.Join('/', h.QuestStatus)}|{gate}",
            "done" => $"done|{h.Condition}|{gate}",
            _ => $"talk|{h.Trader?.ToLowerInvariant()}|{h.Node}|{gate}"
        };
        var n = seeds.GetValueOrDefault(seed);
        seeds[seed] = n + 1;
        return Ids.Make("hint", inp.Pack, n == 0 ? seed : $"{seed}#{n}");
    }

    JsonObject Emit(Def h, string id)
    {
        var key = $"visitapi/hint/{id}";
        var o = new JsonObject
        {
            ["id"] = id,
            ["kind"] = h.Kind == "raid" && h.Pos == null ? "enter" : h.Kind,
            ["title"] = key + "/title",
            ["source"] = $"{h.File} 第 {h.Line} 行"
        };
        if (h.Text.Length > 0) o["text"] = key + "/text";
        if (h.Maps.Count > 0) o["locations"] = new JsonArray(h.Maps.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
        if (h.Pos != null) AddBox(o, h);
        if (h.Enter > 0) o["delay"] = h.Enter;
        if (h.GateQuest != null) o["requiresQuest"] = Status(h.GateQuest, h.GateStatus);
        if (h.Quest != null) o["quest"] = Status(h.Quest, h.QuestStatus);
        if (h.Condition != null) ConditionOwner(o, h);
        if (h.Trader != null) TalkMark(o, h, id);
        // 任务状态 / 目标打勾 / 对话结束是「事情发生了」，每个存档只弹一次（不写 once 也一样）：
        // 客户端按状态判、弹过记进档案，所以菜单里发生的、关游戏前发生的，下一局都补得上
        if (h.Once || h.Kind is "quest" or "done" or "talk") o["once"] = Ids.Make("var", "hint", id);
        AddTexts(o, h);
        return o;
    }

    /// `talk 商人 节点`：商人名换成剧本名，算出「走到了」变量记进 Marks —— 编译器在那个节点第一句的动作里写这个变量，客户端看到变量就等对话框关了再弹
    void TalkMark(JsonObject o, Def h, string id)
    {
        if (!inp.Traders.TryGetValue(h.Trader!, out var script))
        {
            Error(h.File, h.Line, L($"talk 的商人 {h.Trader} 找不到（写剧本第一行 trader 后面的名字，或者 24 位商人 id）",
                $"can't find talk's trader {h.Trader} (write the name after trader on the script's first line, or the 24-character trader id)"));
            return;
        }
        var reached = Ids.Make("var", "hint", "reached", id);
        o["trader"] = script;
        o["node"] = h.Node;
        o["reached"] = reached;
        if (!Marks.TryGetValue(script, out var nodes)) Marks[script] = nodes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!nodes.TryGetValue(h.Node!, out var vars)) nodes[h.Node!] = vars = new List<string>();
        vars.Add(reached);
    }

    /// 客户端判「目标打勾没有」要先拿到那条任务的状态数据（同任务门 `done`，客户端 RaidTriggers.ConditionDone）
    void ConditionOwner(JsonObject o, Def h)
    {
        o["condition"] = h.Condition;
        if (inp.Owners.TryGetValue(h.Condition!, out var quest)) o["conditionQuest"] = quest;
        else Error(h.File, h.Line, L($"目标 {h.Condition} 在任务包的任务里找不到（要写任务包里某条任务的目标 id）", $"objective {h.Condition} isn't in any of the pack's quests (write the objective id of a quest in the pack)"));
    }

    /// 和 `.dlg` 触发器同一个算法（ZoneEmitter）：半径是球，盒子边长 = 半径 × 2，盒心就是写的坐标
    static void AddBox(JsonObject o, Def h)
    {
        var side = h.Radius * 2;
        o["position"] = new JsonObject { ["x"] = h.Pos![0], ["y"] = h.Pos[1], ["z"] = h.Pos[2] };
        o["size"] = new JsonObject { ["x"] = side, ["y"] = side, ["z"] = side };
    }

    static JsonObject Status(string id, List<string> states) => new()
    {
        ["id"] = id,
        ["status"] = new JsonArray(states.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray())
    };

    /// 各语言的字：titles / texts（语言 → 文字）。只写真有的字：中文进 ch，写了译文的语言进各自那格；
    /// 没写的语言不在这里补 —— 服务端 LocaleInjector 按「游戏语言 → 英文 → 中文」补
    static void AddTexts(JsonObject o, Def h)
    {
        var titles = new JsonObject { ["ch"] = h.Title };
        var texts = new JsonObject();
        if (h.Text.Length > 0) texts["ch"] = h.Text;
        foreach (var (lang, (title, text)) in h.Tr)
        {
            if (lang.Equals("ch", StringComparison.OrdinalIgnoreCase)) continue;
            if (title.Length > 0) titles[lang] = title;
            if (text.Length > 0 && h.Text.Length > 0) texts[lang] = text;
        }
        o["titles"] = titles;
        if (texts.Count > 0) o["texts"] = texts;
    }
}
