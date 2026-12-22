using System;
using System.Collections.Generic;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 把 `.dlg` 里的触发器行编译成 `zones\<名字>.json`，交给客户端插件在战局 / 藏身处里按坐标放触发体，Build 调。
/// 不进原生数据：原生的 LocationTrigger / VisitPlace / InZone 只能引用烤在地图资源里的命名触发点，自定义坐标没有对应物，只能由客户端生成。
/// 触发点自己做的任务动作（`-> accept / finish / fail`）在 ZoneEmitter.Quests.cs。
public partial class ZoneEmitter(DlgDocument doc)
{
    public List<string> Warnings { get; } = new();

    public List<object> Emit()
    {
        var list = new List<object>();
        foreach (var t in doc.Triggers)
        {
            if (!Emits(t))
            {
                Warnings.Add(L($"第 {t.SourceLine} 行：这条触发器没有坐标（{t.Scope} {string.Join(',', t.Places)}），不生成触发盒子 —— "
                    + "只有写了 `enter N` 的对话点 / 任务动作可以不写坐标",
                    $"Line {t.SourceLine}: this trigger point has no coordinates ({t.Scope} {string.Join(',', t.Places)}), so no trigger box is made — only dialogue points / quest actions with `enter N` can do without coordinates"));
                continue;
            }
            list.Add(Zone(t));
        }
        return list;
    }

    /// 这条线编不编：有坐标；或者写了 `enter N`、是对话点或任务动作（进图 N 秒后不管人在哪都弹 / 都做，可以不写坐标；`enter 0s` 也算写了 enter）。
    /// 章节启动器（`-> start`）靠「走到」完成，必须有坐标
    public static bool Emits(DlgTrigger t) =>
        t.Position != null
        || (t.EnterSeconds != null && (t.TargetNode != null || t.QuestAction is "accept" or "finish" or "fail"));

    /// 区域 id（启动器任务的 VisitPlace 指向同一个 id，所以抽出来共用）。
    /// ⚠️ 写了 `zone <名字>` 就用那个名字：任务条件（VisitPlace 的 target）引用的是名字，换成哈希的话走进区域任务不打勾。
    /// 不写才按种子算哈希（启动器那条是编译器自己生成的，两边一致）
    public static string ZoneId(DlgDocument doc, DlgTrigger t) =>
        t.ZoneName ?? Ids.Make("zone", doc.IdName, t.Scope, Seed(t) + Repeat(doc, t));

    /// 同一份剧本里隐式 id 撞了（两个触发点指同一个节点 / 同一个任务动作）：第一个保持原来的 id（档案里已有的 once 记号、提示语都对得上），
    /// 后面的种子加 `#2`、`#3` —— 客户端按 id 找点（藏身处「回复」、自动弹、任务动作「做过了」、提示语），撞号时只认第一个。
    /// 显式写同一个 `zone 名字` 不加（几个盒子同一个区域）；`-> start` 也不加（启动器任务只有一个 VisitPlace，加了号的盒子就完成不了它）
    static string Repeat(DlgDocument doc, DlgTrigger t)
    {
        if (t.ZoneName != null || t.QuestAction == "start") return "";
        var seed = Seed(t);
        var before = doc.Triggers.TakeWhile(x => x != t).Count(x => x.ZoneName == null && x.Scope == t.Scope && Seed(x) == seed);
        return before == 0 ? "" : $"#{before + 1}";
    }

    /// 算 id 的种子：触发器指向的节点名或任务别名（语义上的身份，改排版不会变），实在都没有才退回行号。
    /// ⚠️ 不能用行号：文件里加一行注释所有区域 id 就全变，玩家档案里按 id 存的进度就对不上
    static string Seed(DlgTrigger t)
    {
        if (t.TargetNode != null) return "node:" + t.TargetNode;
        if (t.QuestAlias != null) return $"{t.QuestAction}:{t.QuestAlias}";
        return "line:" + t.SourceLine;
    }

    /// 一条触发器 → zones 表里的一个区域（盒子、门、对话点或任务动作的字段）
    Dictionary<string, object?> Zone(DlgTrigger t)
    {
        // 没坐标的（`enter N`）：位置不用，客户端按「不管人在哪」处理；盒子给个 1 米的占位
        var p = t.Position ?? (0, 0, 0);
        // 半径是个球，盒子要用边长，所以乘 2。没写半径就给个 1 米的小盒子。
        var side = t.Position == null ? 1 : (t.Radius ?? 0.5) * 2;

        // 藏身处触发器：`hideout <区域>`。客户端在藏身处里（GameWorld.LocationId == "hideout"）按区域名找原生入口借镜头，
        // 坐标是藏身处场景里的世界坐标
        var hideout = string.Equals(t.Scope, "hideout", StringComparison.OrdinalIgnoreCase);
        var zone = new Dictionary<string, object?>
        {
            // id 的种子里不放地图名：同一条触发器挂几张图，还是同一个区域、同一个 id
            ["id"] = ZoneId(doc, t),
            ["type"] = "visit",
            ["locations"] = hideout ? new List<object> { "hideout" } : t.Places.Cast<object>().ToList(),
            ["position"] = new Dictionary<string, object?> { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z },
            ["rotation"] = new Dictionary<string, object?> { ["x"] = 0, ["y"] = 0, ["z"] = 0, ["w"] = 1 },
            ["size"] = new Dictionary<string, object?> { ["x"] = side, ["y"] = side, ["z"] = side },
            ["source"] = $"{doc.Name}.dlg 第 {t.SourceLine} 行编译而来"
        };

        if (hideout) zone["hideoutArea"] = t.Places.FirstOrDefault() ?? "";
        // `enter N秒`：客户端从战局开打那一刻起数，到点才放这个盒子；对话点 / 任务动作写了 enter：到点不管人在哪都弹 / 都做。
        // `enter 0s` 写出 0（有这一项 = 有 enter），小数照写
        if (t.EnterSeconds is { } s) zone["enter"] = s == Math.Floor(s) ? (object)(int)s : s;
        // 明示「不看位置」（没坐标的 enter 线）
        if (t.Position == null) zone["anywhere"] = true;
        if (t.Label != null) Label(zone, t);

        // `if <任务>=<状态>[/<状态>]` —— 交给客户端：任务不在这些状态里就不放这个触发体。
        // 不带出去的话剧情顺序就没了：玩家能在故事还没走到的时候撞见后面的对话
        if (t.If != null) zone["requiresQuest"] = QuestCondition(t.If, t.IfDone);

        // 带 `-> <节点>` 的是对话点：客户端要放原生的 RaidDialogEntryPoint（走近按 F 开对话），
        // 不是 QuestTrigger（走进区域算任务进度）。对话点必须带商人 id，不然客户端不知道找谁说话。
        if (t.TargetNode != null) DialogPoint(zone, t);
        else QuestField(zone, t);
        if (t.TargetNode == null && t.Once)
            Warnings.Add(L($"第 {t.SourceLine} 行：`once` 只对对话点（-> 节点）有用，走进去就算的盒子原生本来就只算一次，已忽略",
                $"Line {t.SourceLine}: `once` only matters for dialogue trigger points (-> node); a box that counts on entry already counts just once in the stock game; ignored"));
        return zone;
    }

    /// 对话点的字段：开哪个商人的对话、从哪个节点开始（`@start` = 入口）；`auto` / `once` 也只对对话点有意义
    void DialogPoint(Dictionary<string, object?> zone, DlgTrigger t)
    {
        zone["type"] = "dialog";
        zone["node"] = t.TargetNode;
        zone["trader"] = doc.TraderId;
        // `auto`：走到就自动弹对话、不出按 F 提示（客户端 TriggerAuto）。走进去就算的盒子本来就是自动的，不用写
        if (t.Auto) zone["auto"] = true;
        if (t.Once) Once(zone, t);
    }

    /// 提示语：客户端拿 `label` 当文案键查（RaidTriggers 的按 F 提示、藏身处菜单）。`label` 写这个区域自己的键 `visitapi/zone/<区域id>`，
    /// 各语言的字（母语 + `.loc` 的 `trigger.N`）写进 `labels`，服务端照着登记进各语言的文案表（LocaleInjector.MergeZoneLabels），没写的语言按「英文 → 中文」补。
    /// ⚠️ 不拿原文当键：同一句原文在两个剧本里的英文可能不一样，共用一个键会互相盖掉
    void Label(Dictionary<string, object?> zone, DlgTrigger t)
    {
        var labels = new Dictionary<string, object?> { [doc.NativeLang] = t.Label };
        foreach (var (lang, rows) in doc.Translations)
            if (lang != doc.NativeLang && rows.TryGetValue($"trigger.{t.LocIndex}", out var text) && text.Length > 0)
                labels[lang] = text;
        zone["label"] = LabelKeyPrefix + ZoneId(doc, t);
        zone["labels"] = labels;
    }

    public const string LabelKeyPrefix = "visitapi/zone/";

    /// 对话点的 `once`（整个存档只触发一次）：客户端在对话框关掉时记一个档案变量，以后不再出现；对话里还有能推进的任务步骤
    /// （接 / 交 / 上交，任务还在那个状态）就先不记，Esc 半路退出的还能回来接着谈。「从这个节点走得到哪些任务步骤」在这里算好给客户端
    void Once(Dictionary<string, object?> zone, DlgTrigger t)
    {
        zone["once"] = Ids.Make("var", "trigger.once", doc.IdName, ZoneId(doc, t));
        zone["onceQuests"] = QuestSteps(StartsOf(t.TargetNode!))
            .Select(s => (object)new Dictionary<string, object?> { ["id"] = s.Key, ["status"] = s.Value.Cast<object>().ToList() })
            .ToList();
    }

    /// 对话点从哪几个节点开始：写的节点；`@start` = 入口（start、各条 when、first 都可能是第一屏）
    IEnumerable<string> StartsOf(string target)
    {
        if (target != "@start") { yield return target; yield break; }
        if (doc.StartNode != null) yield return doc.StartNode;
        else if (doc.Nodes.Count > 0) yield return doc.Nodes[0].Name;
        foreach (var w in doc.WhenRules) yield return w.Node;
        if (doc.First != null) yield return doc.First;
    }

    /// 从这几个节点顺着跳转走得到的任务步骤：任务 id → 「还能推进」的状态。只在本剧本里走，跨剧本跳转和 @内置动作不跟
    Dictionary<string, SortedSet<string>> QuestSteps(IEnumerable<string> starts)
    {
        var steps = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(starts);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name)) continue;
            var node = doc.Nodes.FirstOrDefault(n => n.Name == name);
            if (node == null) continue;
            foreach (var l in node.Lines)
            {
                foreach (var q in l.Completes) Step(steps, q, "Started", "AvailableForFinish");
                foreach (var q in l.Accepts) Step(steps, q, "AvailableForStart");
                Step(steps, l.HandoverQuest, "Started");
                foreach (var next in new[] { l.Target, l.ConfirmNo })
                    if (next != null && !next.StartsWith('@') && !DlgDocument.TryCrossScript(next, out _, out _)) queue.Enqueue(next);
            }
        }
        return steps;
    }

    void Step(Dictionary<string, SortedSet<string>> steps, string? alias, params string[] statuses)
    {
        if (alias == null) return;
        var id = doc.Quests.GetValueOrDefault(alias, alias);
        if (!steps.TryGetValue(id, out var set)) steps[id] = set = new SortedSet<string>(StringComparer.Ordinal);
        set.UnionWith(statuses);
    }

    /// `任务=Started/AvailableForFinish` → `{ id: "<24位任务id>", status: ["Started","AvailableForFinish"] }`；
    /// 写了 `done <条件id>` 再多一个 `condition`。状态一律写成名字（客户端按名字比，`if X=3` 原样写出去永远对不上）
    Dictionary<string, object?> QuestCondition(string expr, string? done)
    {
        var alias = DlgParser.IfLeft(expr);
        var gate = new Dictionary<string, object?>
        {
            ["id"] = doc.Quests.GetValueOrDefault(alias, alias),
            ["status"] = QuestStatuses.ToNames(QuestStatuses.OfGate(expr))
        };
        if (done != null) gate["condition"] = done;
        return gate;
    }

    public int Count => doc.Triggers.Count(Emits);
}
