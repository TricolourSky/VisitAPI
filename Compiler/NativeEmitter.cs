using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 把一份 `.dlg` 编成一个原生对话元素（`{"elements":[…]}`，和 templates\dialogue.json 同构），Build 调。
/// 核心是「树 → 扁平状态机」：每行靠 Trigger 里的 `MainVariable == N` 决定出不出现，靠 Actions 里的 `SetVariable(MainVariable, M)` 跳到几号。
/// 编号：旁白 / NPC 台词每句一个号（旁白后面一律跟「下一步」），连续的玩家选项共用一个号，NPC 台词后面的旁白是选完才播的「尾声」；每个节点第一句的号 = 它在 StartPoints 里的值。
/// 分文件：可见门 .Gates.cs、动作守卫 .Guards.cs、入口路由 when / first .Entry.cs、选项图标 .Icons.cs、语音 / BGM .Audio.cs。
public partial class NativeEmitter(DlgDocument doc)
{
    public List<string> Warnings { get; } = new();
    /// 编不出来或原生会拒的（一行两个任务动作、对话里接 / 交整章、拆行超上限…）：有错整份剧本没有产出
    public List<string> Errors { get; } = new();

    /// 对话完成的任务 → 对话写的 Profile 变量 id。写成 `finish\<名字>.json`，服务端据此把任务的完成条件换成 GlobalVariableValue（为什么见 CompleteGuard）
    public Dictionary<string, string> DialogueFinished { get; } = new();

    /// 对话判失败的任务（`setstatus X=Fail`）→ 失败变量 id（Ids.FailVariable）。写成 `fail\<名字>.json`，服务端给任务的 conditions.Fail 追加读这个变量的条件
    public Dictionary<string, string> Failed { get; } = new();

    /// 台词 id → 这一句的背景（图片 / 视频）、语音 / BGM、旁白标记。写成 `media\<名字>.json` 给客户端插件：局内对话原生不显示背景，插件每句播出时自己画
    public Dictionary<string, Dictionary<string, object?>> Media { get; } = new();

    /// 「先做目标、再回来对话交」的任务 id：编成原生 FinishQuest（只在 AvailableForFinish 时出现），服务端不给它们补 instantComplete。分类见 QuestKinds.IsHandIn
    public HashSet<string> HandIn { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// 台词 id → 抉择窗。写成 `confirm\<名字>.json` 给客户端插件：自制的两张图和「否 → 节点」原生做不到
    public Dictionary<string, Dictionary<string, object?>> Confirms { get; } = new();

    /// 好感度变量 id → 改谁、改多少。写成 `standing\<名字>.json` 给服务端：原生对话动作里没有改好感的，只能写一个 Profile 变量，服务端看到它就改 TradersInfo
    public Dictionary<string, Dictionary<string, object?>> StandingChanges { get; } = new();

    /// 台词 id → 商人界面要切到的页签（只有 `@services` → "Services"）。写成 `screens\<名字>.json` 给客户端：
    /// 原生没有「开服务页」的动作，这句发的是开交易界面的 TradingScreenAction，插件看到表里有它再切页
    public Dictionary<string, string> Screens { get; } = new(StringComparer.Ordinal);

    bool IsHandIn(string questId) => QuestKinds.IsHandIn(doc, questId);
    bool IsChapterTask(string questId) => QuestKinds.IsChapterTask(doc, questId);

    /// `accept 任务` 要不要真发原生 AcceptQuest。⚠️ SPT 看所有对话：有 AcceptQuest 指着的任务（AcceptedInDialogue）停在「可接」等对话来接，
    /// 没有的章节任务前一步一完就自动开始，这时再发客户端会拒。所以：不在章节里的发；章节任务只在剧本里有门写着等它「可接」、
    /// 或开着聊天邀请（QuestKinds.HasChatInvite，停在「可接」等玩家从邀请进对话接；AcceptQuest 只在「可接」那一份里，见 AutoGates）时发。
    bool SendsAccept(string questId) => !IsChapterTask(questId) || WaitsForDialogue(questId) || ChatInvite(questId);

    bool ChatInvite(string questId) => QuestKinds.HasChatInvite(doc, questId);

    /// 剧本里有门写着等这个任务「可接」（按解析出来的状态算：`X=1`、小写的 `availableforstart` 也算，和编辑器选项卡同一判法）
    bool WaitsForDialogue(string questId)
    {
        bool Gate(string? expr) => expr != null && QuestStatuses.OfGate(expr).Contains(QuestStatuses.AvailableForStart)
            && Quest(DlgParser.IfLeft(expr)) == questId;
        return doc.Triggers.Any(t => Gate(t.If)) || doc.Nodes.SelectMany(n => n.Lines).Any(l => l.Ifs.Any(Gate));
    }

    readonly Dictionary<string, int> nodeStart = new();
    /// 选项的状态号（同一个岔路口的选项共用一个号）和「走完去几号」。旁白 / NPC 台词 / 「下一步」的号记在 slots 里
    readonly Dictionary<DlgLine, int> lineState = new();
    readonly Dictionary<DlgLine, int> lineNext = new();
    /// 编出来的每一行，按输出顺序（见 Number）
    readonly List<Slot> slots = new();
    /// 编译器替「有选项、没写 NPC 台词」的节点补的「……」，文案要单独补
    readonly List<(DlgNode Node, DlgLine Line)> ellipses = new();
    /// 编译器替「没选项、最后一句也没写跳转」的节点补的「（结束）」，文案共用一条（EndTextId）
    readonly HashSet<DlgLine> ends = new();
    int stateCount;

    /// 整个对话元素的 id，MainVariable 也用它（原版 195 组全是这样）。
    /// 本类算 id 的「剧本名」一律用 DlgDocument.IdName（加话剧本带包名，别的就是文件名）
    public string DialogueId => Ids.Make("dialogue", doc.IdName, doc.TraderId);

    public Dictionary<string, object?> Emit()
    {
        Number();
        WarnSilentBgm();
        WarnChoiceArt();
        // 入口路由（when）排最前；顺序要紧：台词先登记背景（Media），跟在它后面的「下一步」才抄得到；
        // 抉择窗的两条去路要等那句选项登记完抉择窗
        var lines = RouterLines().ToList();
        lines.AddRange(slots.SelectMany(EmitSlot));
        lines.AddRange(ConfirmBranches());
        lines.AddRange(FirstLines());
        return new Dictionary<string, object?>
        {
            ["Id"] = DialogueId,
            // 加话剧本不是商人的入口对话：原版的任务对话都是 false，靠任务的 dialogueId 嵌进商人入口页（服务端 AddonDialogues）
            ["IsStart"] = !doc.Addon,
            ["MainVariable"] = DialogueId,
            ["Trader"] = doc.TraderId,
            ["SubTraders"] = CrossTraders(),
            ["Lines"] = lines,
            ["StartPoints"] = StartPoints(),
            ["localization"] = Localization()
        };
    }

    /// 跨剧本跳转要去的商人。原生跨商人的 SwitchDialog 70 处有 66 处都是源对话的 SubTraders 列出目标商人。
    List<object> CrossTraders()
    {
        var list = new List<object>();
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines))
            if (DlgDocument.TryCrossScript(l.Target, out var trader, out _) && trader != doc.TraderId && !list.Contains(trader))
                list.Add(trader);
        return list;
    }

    static bool Speakable(DlgLine l) => l.Kind != DlgKind.Comment;

    // ───────────────────────── 编号 ─────────────────────────

    enum SlotKind { Say, Continue, Choice }

    /// 编出来的一行。Say = 旁白 / NPC 台词（含补的「……」），Continue = 玩家的「下一步」，Choice = 玩家选项。
    sealed class Slot
    {
        public SlotKind Kind;
        public DlgNode Node = null!;
        /// Say / Choice：这一行本身；Continue：它跟在哪一句后面
        public DlgLine Line = null!;
        public string Id = string.Empty;
        /// 行 id 种子里本行那一段（`句号` / 尾声拷贝 `句号.eN`），拆出来的几份接着往后加 `.vN`
        public string Tag = string.Empty;
        /// 动作 id 的种子，每行不同（尾声的每份拷贝也不同）
        public string Seed = string.Empty;
        public int State;
        /// Say / Continue：走完去几号（没有跳转时）
        public int Next;
        /// Say：后面跟着一个「下一步」（跳转交给「下一步」去做）
        public bool HasContinue;
        /// Continue：跟在哪一句后面（抄它的背景）
        public Slot? Of;
        /// 旁白、以及旁白后面那个「下一步」：客户端插件把这些放进字幕框
        public bool Narrate;
        /// Choice：选了之后先播尾声（这一号），尾声播完才去选项本来的去向
        public int? Epilogue;
        /// Continue：尾声的最后一步，点了之后执行这个选项本来的去向（跳节点 / 退出 / 内置动作）
        public DlgLine? FinishChoice;
    }

    Slot AddSlot(SlotKind kind, DlgNode node, DlgLine line, int state, int copy = -1)
    {
        var tag = copy < 0 ? line.LocIndex.ToString() : $"{line.LocIndex}.e{copy}";
        var s = new Slot
        {
            Kind = kind,
            Node = node,
            Line = line,
            State = state,
            Tag = tag,
            Narrate = kind != SlotKind.Choice && line.Kind == DlgKind.Narration,
            // ⚠️ 行 id / 种子的算法别动：存档里的对话进度（dialogueProgress）按行 id 记
            Id = kind == SlotKind.Continue
                ? Ids.Make("line", doc.IdName, node.Name, tag + ".continue")
                : Ids.Make("line", doc.IdName, node.Name, tag),
            Seed = $"{doc.IdName}:{line.SourceLine}" + (copy < 0 ? "" : $":e{copy}") + (kind == SlotKind.Continue ? ":continue" : "")
        };
        slots.Add(s);
        // 每个节点正文的第一句（不算尾声的拷贝）：剧情提示「对话结束弹」的记号、节点的 BGM 都挂在这句上
        if (kind == SlotKind.Say && copy < 0) firstSay.TryAdd(node.Name, s);
        return s;
    }

    readonly Dictionary<string, Slot> firstSay = new(StringComparer.Ordinal);

    /// 给每一行分配状态号，并算出「走完之后跳几号」
    void Number()
    {
        // 写了 when：0 号留给入口路由（NativeEmitter.Entry.cs），节点从 1 号排；没写就从 0 号排
        var state = HasWhen ? 1 : 0;
        var epilogues = new List<(DlgNode Node, Slot Choice, List<DlgLine> Lines)>();

        // ⚠️ `start <节点>` 指定的节点必须编成 0 号：原生「不带起点」开对话（主菜单访问、藏身处电台…）一律从 0 号开始，
        // 起点表只在带起点时才查。其余节点照书写顺序。
        foreach (var node in NumberingOrder())
            state = NumberNode(node, state, epilogues);

        // 尾声：每个选项一份，号排在所有节点后面 —— 不挪动任何节点的号（StartPoints、退出时推到的号都不变）
        var copy = 0;
        foreach (var (node, choice, lines) in epilogues)
            state = NumberEpilogue(node, choice, lines, state, copy++);
        // first 的路由排在最后面，同样不挪动任何号
        if (doc.First != null) firstState = state++;
        // 最后留一个空号给「退出」（见 Destination），同样不挪动任何号
        quitState = state++;
        stateCount = state;
    }

    /// ⚠️「退出」推到的号：专门留的空号，一句台词都没有（原版 183 条退出行推到的号上全都没有台词）；
    /// 推到有台词的号的话，退出之后原生要是照常处理这一号，那一句的动作 / 媒体会被执行。
    /// 状态号是 Dialogue 档、不进存档（dialogueProgress 只记看过的行 id），号怎么排都不影响老档。
    int quitState;

    int NumberNode(DlgNode node, int state, List<(DlgNode, Slot, List<DlgLine>)> epilogues)
    {
        nodeStart[node.Name] = state;
        var lines = node.Lines.Where(Speakable).ToList();
        if (lines.Count == 0) { Warnings.Add(L($"第 {node.SourceLine} 行：节点 <{node.Name}> 一句台词都没有，编译出来是个空壳",
            $"Line {node.SourceLine}: node <{node.Name}> has no lines at all; it builds to an empty shell")); return state; }

        var choices = lines.Where(l => l.Kind == DlgKind.Choice).ToList();
        var lastNpc = lines.FindLastIndex(l => l.Kind == DlgKind.Npc);
        // ⚠️ 写在 NPC 台词后面的旁白是「尾声」：玩家选完选项才播，播完再去选项的去向（别改成照书写顺序播，剧本是按这个规矩写的）。
        // 没有选项的节点没有岔路口可插，照书写顺序走。
        var epilogue = choices.Count > 0 && lastNpc >= 0
            ? lines.Skip(lastNpc + 1).Where(l => l.Kind == DlgKind.Narration).ToList()
            : new List<DlgLine>();
        WarnEpilogueJumps(node, epilogue);
        var body = lines.Where(l => l.Kind != DlgKind.Choice && !epilogue.Contains(l)).ToList();
        // 没选项、最后一句也没写跳转：最后补一行「（结束）」（见 AddEnd）。照书写顺序走，台词后面的旁白不算尾声
        var end = choices.Count == 0 && lines[^1].Target == null;
        // 加话剧本的开场节点不补：它的选项嵌在原版入口页上，0 号多一句 NPC 行原生就 throw（DlgParser.Addon.cs）
        if ((choices.Count > 0 || end) && lastNpc < 0 && !IsAddonOpening(node)) AddDots(node, body);
        state = NumberBody(node, body, state);
        if (end) return AddEnd(node, state);
        if (choices.Count == 0) return state;

        // 连续选项是一组，共用一个号
        var after = state + 1;
        foreach (var c in choices)
        {
            lineState[c] = state;
            lineNext[c] = after;
            var choice = AddSlot(SlotKind.Choice, node, c, state);
            if (epilogue.Count > 0) epilogues.Add((node, choice, epilogue));
        }
        return after;
    }

    /// 有选项（或要补「（结束）」）却没写 NPC 台词：补一句「……」。不补的话对话框上半截显示的是上一句旁白
    /// （原生总是显示最后一句 NPC 台词），说话人还是「旁白」
    void AddDots(DlgNode node, List<DlgLine> body)
    {
        var dots = new DlgLine { Kind = DlgKind.Npc, Text = "……", LocIndex = 0, SourceLine = node.SourceLine };
        ellipses.Add((node, dots));
        body.Add(dots);
    }

    /// 没选项、最后一句也没写跳转的节点：最后补一行玩家选项「（结束）」，不补的话播完会接着播编号排在它后面的那一号（别的节点 / 收尾旁白 / first 路由）。
    /// 它是没写去向的选项 = 退出 + 推到空号（Destination），图标 QuitIcon（TargetIcon），只看状态号。
    /// 只进原生数据、不进剧本模型：编辑器、.loc、金色访问都看不到它；所有「（结束）」共用一条文案（EndText）
    int AddEnd(DlgNode node, int state)
    {
        var line = new DlgLine { Kind = DlgKind.Choice, Text = EndText["ch"], SourceLine = node.SourceLine };
        ends.Add(line);
        lineNext[line] = state + 1;   // 没写去向 = 退出，用不上；出动作时照选项的路子要查它
        slots.Add(new Slot
        {
            Kind = SlotKind.Choice, Node = node, Line = line, State = state, Tag = "end",
            // 行 id、动作种子按节点名算、带 end：不和任何一句撞（句子的按第几句 / 第几行算）
            Id = Ids.Make("line", doc.IdName, node.Name, "end"),
            Seed = $"{doc.IdName}:{node.Name}:end"
        });
        return state + 1;
    }

    /// 尾声旁白上写的跳转只警告：最后一句的「下一步」走选项自己的去向（NumberEpilogue 的 FinishChoice），它上面的跳转没地方用；
    /// 前面几句的「下一步」照这句自己的去向跳（ContinueLine → Destination），播到这里就跳走，后面的尾声和选项自己的去向都不走
    void WarnEpilogueJumps(DlgNode node, List<DlgLine> epilogue)
    {
        for (var i = 0; i < epilogue.Count; i++)
        {
            var l = epilogue[i];
            if (l.Target == null) continue;
            Warnings.Add(i == epilogue.Count - 1
                ? L($"第 {l.SourceLine} 行：节点 <{node.Name}> 有选项，台词后面的旁白是选完选项才播的「收尾旁白」，播完去选项自己的去向 —— "
                    + $"这句上的 `-> {l.Target}` 不会执行（要跳就写在选项上，或者把选项删掉）",
                    $"Line {l.SourceLine}: node <{node.Name}> has options, so narration after its line is “closing narration”, played after an option is picked and followed by the option's own destination — the `-> {l.Target}` on it never runs (put the jump on an option, or remove the options)")
                : L($"第 {l.SourceLine} 行：节点 <{node.Name}> 有选项，这句收尾旁白（选完选项才播）带了 `-> {l.Target}`：播到这句就跳过去，"
                    + "后面的收尾旁白和选项自己的去向都不会走",
                    $"Line {l.SourceLine}: node <{node.Name}> has options, and this closing narration (played after an option is picked) has `-> {l.Target}`: it jumps as soon as it plays, so the closing narration after it and the option's own destination never run"));
        }
    }

    int NumberBody(DlgNode node, List<DlgLine> body, int state)
    {
        for (var i = 0; i < body.Count; i++)
        {
            var say = AddSlot(SlotKind.Say, node, body[i], state);
            // ⚠️ 旁白后面一律停下来等玩家点；NPC 台词后面还有台词也要停。原生执行 NPC 台词不等玩家，一句接一句瞬间走完、
            // 直到遇到玩家选项才停（原生连续 NPC 台词靠配音时长撑节奏，无配音的就用「下一步」150 处 /「继续」68 处）。
            if (body[i].Kind == DlgKind.Narration || i + 1 < body.Count)
            {
                say.Next = state + 1;          // 说完停在「下一步」
                say.HasContinue = true;
                var cont = AddSlot(SlotKind.Continue, node, body[i], state + 1);
                cont.Of = say;
                cont.Next = state + 2;         // 「下一步」自己占一个号，点了跳下一句
                state += 2;
            }
            else say.Next = ++state;
        }
        return state;
    }

    int NumberEpilogue(DlgNode node, Slot choice, List<DlgLine> lines, int state, int copy)
    {
        choice.Epilogue = state;
        for (var i = 0; i < lines.Count; i++)
        {
            var say = AddSlot(SlotKind.Say, node, lines[i], state, copy);
            say.Next = state + 1;
            say.HasContinue = true;
            var cont = AddSlot(SlotKind.Continue, node, lines[i], state + 1, copy);
            cont.Of = say;
            if (i + 1 < lines.Count) cont.Next = state + 2;
            else cont.FinishChoice = choice.Line;
            state += 2;
        }
        return state;
    }

    /// `start` 指定的节点排第一，其余照书写顺序
    IEnumerable<DlgNode> NumberingOrder()
    {
        var start = doc.StartNode == null ? null : doc.Nodes.FirstOrDefault(n => n.Name == doc.StartNode);
        if (start != null) yield return start;
        foreach (var node in doc.Nodes)
            if (node != start) yield return node;
    }

    /// 起点表：键 → 状态号。原生开对话时可以带一个「起点」，在这张表里查到就把 MainVariable 设成那个号，查不到就从 0 号开始。
    /// ⚠️ 局内对话点开对话时带的是它自己的 PointId（＝区域 id），所以每个对话点都要在这里登记「区域 id → 它要去的节点」，
    /// 没登记的都从 0 号开始。`-> @start` 的对话点：写了 `first` 登记到 first 的路由，没写不登记（落 0 号 = 入口）；没坐标的 `enter N` 对话点也登记。
    Dictionary<string, int> StartPoints()
    {
        var map = doc.Nodes.ToDictionary(n => Ids.Make("startpoint", doc.IdName, n.Name), n => nodeStart[n.Name]);
        foreach (var t in doc.Triggers)
            if (ZoneEmitter.Emits(t) && DialogPointState(t) is { } state)
                map[ZoneEmitter.ZoneId(doc, t)] = state;
        return map;
    }

    int? DialogPointState(DlgTrigger t) =>
        t.TargetNode == "@start" ? (firstState >= 0 ? firstState : null)
        : t.TargetNode != null && nodeStart.TryGetValue(t.TargetNode, out var state) ? state : null;

    // ───────────────────────── 「下一步」 ─────────────────────────

    /// 所有「下一步」共用一条文案。
    string ContinueTextId => Ids.Make("text", doc.IdName, "__continue");

    static readonly Dictionary<string, string> ContinueText = new()
    {
        ["ch"] = "下一步",      // 原生最常用的就是这个（150 处），其次「继续」（68 处）
        ["en"] = "Next",
        ["jp"] = "次へ",
        ["ru"] = "Далее"
    };

    /// 补的「（结束）」的文案，全剧本共用一条（同「下一步」）：中文（ch）用「（结束）」，别的语言一律「(End)」（表里没有的语言退回 en，见 AddFixedTexts）
    static readonly Dictionary<string, string> EndText = new()
    {
        ["ch"] = "（结束）",
        ["en"] = "(End)"
    };

    string EndTextId => Ids.Make("text", doc.IdName, "__end");

    IEnumerable<Dictionary<string, object?>> EmitSlot(Slot s) =>
        s.Kind == SlotKind.Continue ? [ContinueLine(s)] : Rows(s).Select(r => Line(s, r));

    /// 玩家的「下一步」：只在它自己的状态号显示，点了跳到下一句。背景沿用前一句（玩家读这句时背景、尤其是视频要一直在）。
    /// 前一句带跳转（`-> 节点`）的话由这一步去跳；尾声的最后一步执行选项本来的去向。图标照原版「下一步 / 继续」：143 句全是 DialogBubble
    Dictionary<string, object?> ContinueLine(Slot s)
    {
        if (s.Of != null && Media.TryGetValue(s.Of.Id, out var media)) Media[s.Id] = media;
        var actions = s.FinishChoice != null
            ? Destination(s.FinishChoice, s.Seed, lineNext[s.FinishChoice], s.Id).Cast<object>().ToList()
            : Destination(s.Line, s.Seed, s.Next, s.Id).Cast<object>().ToList();

        return new Dictionary<string, object?>
        {
            ["Id"] = s.Id,
            ["DialogSide"] = "Player",
            ["IconType"] = "DialogBubble",
            ["ConfirmationKey"] = null,
            ["AnimationData"] = Silent(ContinueTextId),
            ["Actions"] = actions,
            ["Trigger"] = StateTrigger(s.State),
            ["TraderId"] = null
        };
    }

    /// 只有一条字幕、没有任何媒体的动画段（「下一步」、入口路由那几句无字 NPC 行）
    static Dictionary<string, object?> Silent(string subtitleId) => new()
    {
        ["animations"] = new List<object>(),
        ["secondaryAnimations"] = new List<object>(),
        ["lipSyncs"] = new List<object>(),
        ["subtitles"] = new List<object>
        {
            new Dictionary<string, object?> { ["id"] = subtitleId, ["start"] = 0.0, ["end"] = 1.0 }
        },
        ["media"] = new Dictionary<string, object?> { ["image"] = null, ["music"] = null, ["sound"] = null }
    };

    // ───────────────────────── 单行 ─────────────────────────

    /// 一句台词编出来的一份（没拆的话就这一份，id / 种子就是这句自己的）
    Dictionary<string, object?> Line(Slot s, Row r)
    {
        var l = s.Line;
        var isChoice = s.Kind == SlotKind.Choice;
        return new Dictionary<string, object?>
        {
            ["Id"] = r.Id,
            ["DialogSide"] = isChoice ? "Player" : "Npc",
            ["IconType"] = Icon(l),
            ["ConfirmationKey"] = isChoice ? Confirm(s, r) : null,
            ["AnimationData"] = Animation(s, l, r.Id),
            ["Actions"] = Actions(s, r),
            ["Trigger"] = Trigger(s, r),
            ["TraderId"] = isChoice ? null : l.Kind == DlgKind.Narration ? StorytellerId : doc.TraderId
        };
    }

    /// 抉择窗：原生字段 ConfirmationKey ＋ 给插件的一条记录（`key`；两条去路的行 id `yesLine` / `noLine` 由 ConfirmBranches 补上；
    /// `dialogue`、`no` 状态号、`noStart` 入口 id 插件 / 服务端都不读，留着只为产出不变）。
    /// 没装插件时原生照样弹窗：「是」走这句本来的去向，「否」退回选项页。一条选项拆成几份时（动作守卫），每份各一条记录、各一句「是」，「否」共用一句
    string? Confirm(Slot s, Row r)
    {
        var l = s.Line;
        if (l.ConfirmKey == null) return null;
        Confirms[r.Id] = new Dictionary<string, object?>
        {
            ["key"] = l.ConfirmKey,
            ["dialogue"] = DialogueId,
            ["no"] = l.ConfirmNo == null ? null : (object)nodeStart[l.ConfirmNo],
            ["noStart"] = l.ConfirmNo == null ? null : Ids.Make("startpoint", doc.IdName, l.ConfirmNo)
        };
        return l.ConfirmKey;
    }

    /// 抉择窗用到的键在包的 `images\choices\` 里缺 键_yes / 键_no 图：警告（同一个键只报一次；没给抉择图目录就不查）
    void WarnChoiceArt()
    {
        if (doc.ChoiceDir == null) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in doc.Nodes.SelectMany(n => n.Lines).Where(l => l.Kind == DlgKind.Choice && l.ConfirmKey != null))
        {
            if (!seen.Add(l.ConfirmKey!)) continue;
            var missing = new[] { "_yes", "_no" }.Select(side => l.ConfirmKey + side).Where(stem => !HasPicture(doc.ChoiceDir, stem)).ToList();
            if (missing.Count > 0)
                Warnings.Add(L($"第 {l.SourceLine} 行：抉择窗 `{l.ConfirmKey}` 在包的 images\\choices\\ 里没有 {string.Join(" / ", missing)} 图，游戏里会显示原生默认图",
                    $"Line {l.SourceLine}: key choice window `{l.ConfirmKey}` has no {string.Join(" / ", missing)} picture in the pack's images\\choices\\; the game will show the stock default picture"));
        }
    }

    /// 目录里有没有这个主名的图（png / jpg / jpeg）
    static bool HasPicture(string dir, string stem) =>
        new[] { ".png", ".jpg", ".jpeg" }.Any(ext => File.Exists(Path.Combine(dir, stem + ext)));

    /// 抉择窗的两条去路，给客户端插件（ChoiceWindow）执行：和那句选项同一个号、同样的字、同样的出现条件，不带 ConfirmationKey。
    /// 「是」= 那句本来的全部动作；「否」= 只跳到 `confirm … -> 节点` 写的节点（不执行这一句的效果）。
    /// ⚠️ 必须编成真的行：原生执行一句之前按游戏自己那份对话数据核对、也按那份执行动作，现造的行核对不过、改界面上那份的动作也没用；
    /// 插件把这两句从选项里藏掉，玩家点那句选项时插件弹窗，再按结果执行其中一句
    IEnumerable<Dictionary<string, object?>> ConfirmBranches()
    {
        foreach (var s in slots.Where(x => x.Kind == SlotKind.Choice && x.Line.ConfirmKey != null).ToList())
        {
            var rows = Rows(s);
            object? noId = null;
            for (var k = 0; k < rows.Count; k++)
            {
                var record = Confirms[rows[k].Id];
                var yes = Branch(s, rows[k], "yes");
                record["yesLine"] = yes["Id"];
                yield return yes;
                if (s.Line.ConfirmNo == null) continue;
                if (k == 0)
                {
                    var no = Branch(s, rows[0], "no");
                    noId = no["Id"];
                    yield return no;
                }
                record["noLine"] = noId;
            }
        }
    }

    Dictionary<string, object?> Branch(Slot s, Row r, string which)
    {
        var tag = which == "yes" && r.Index > 0 ? $"{s.Line.LocIndex}.v{r.Index}.{which}" : $"{s.Line.LocIndex}.{which}";
        var b = new Slot
        {
            Kind = s.Kind, Node = s.Node, Line = s.Line, State = s.State, Epilogue = s.Epilogue, Tag = s.Tag,
            Id = Ids.Make("line", doc.IdName, s.Node.Name, tag),
            Seed = $"{r.Seed}:{which}"
        };
        var row = new Row { Id = b.Id, Seed = b.Seed, Index = r.Index, Picked = r.Picked, Conds = which == "yes" ? r.Conds : new() };
        var l = s.Line;
        return new Dictionary<string, object?>
        {
            ["Id"] = b.Id,
            ["DialogSide"] = "Player",
            ["IconType"] = Icon(l),
            ["ConfirmationKey"] = null,
            ["AnimationData"] = Animation(b, l, b.Id),
            ["Actions"] = which == "yes" ? Actions(b, row) : new List<object> { Goto(b.Seed, nodeStart[l.ConfirmNo!]) },
            ["Trigger"] = Trigger(b, row),
            ["TraderId"] = null
        };
    }

    /// 旁白挂在原生的旁白说话人「Storyteller」名下（原生 428 句旁白都是它，每个档案的 TradersInfo 里都有），对话历史里就记在「旁白」名下。
    /// ⚠️ 它在原生里没有名字也没有头像（也没人给它补），原生从不在对话框里显示它：旁白由客户端插件放进字幕框、对话框先藏起来，
    /// 没装插件时对话框标题栏会显示成「6864e812… Nickname」加一个剪影
    const string StorytellerId = "6864e812f9fe664cb8b8e152";

    /// 一句的文案 id（按节点里第几句算）；补的「（结束）」共用一条
    string SubtitleId(DlgNode node, DlgLine l) =>
        ends.Contains(l) ? EndTextId : Ids.Make("text", doc.IdName, node.Name, l.LocIndex.ToString());

    /// 一行的原生 AnimationData，顺手登记 media 表；mediaId 是这一行在「台词 → 背景」表里的键（尾声的拷贝、拆出来的几份和原行 id 不同）
    Dictionary<string, object?> Animation(Slot s, DlgLine l, string mediaId)
    {
        var (bg, video, once, none) = Background(s.Node, l);
        // 给客户端插件的「台词 → 背景」表：局内对话原生不显示 media.image（没有媒体呈现器），图片和视频都得插件自己画。
        // 旁白另带 narrate 标记（插件靠它把这一句放进字幕框），没配背景的旁白也要登记；语音 / BGM 也走这张表（NativeEmitter.Audio.cs）
        var sound = SoundFields(s, l);
        if (bg != null || video != null || none || s.Narrate || sound.Count > 0)
        {
            var entry = new Dictionary<string, object?>
            {
                ["image"] = bg,                                   // 原始文件名（服务端按它在包的 images\dialogue\ 里找，给插件加上带包名的 imageUrl）
                ["web"] = bg == null ? null : WebName(bg),        // 网址名：插件 / 服务端都不读，留着只为产出不变
                ["video"] = video,
                ["once"] = video != null && once
            };
            // `bg none`：插件把上一张撤掉；一个 bg 都没写的句子没有这个键，接着显示上一张
            if (none) entry["none"] = true;
            if (s.Narrate) entry["narrate"] = true;
            foreach (var (k, v) in sound) entry[k] = v;
            Media[mediaId] = entry;
        }

        var anim = Silent(SubtitleId(s.Node, l));
        anim["media"] = new Dictionary<string, object?>
        {
            ["image"] = bg == null ? null : $"/files/dialogue/event/{WebName(bg)}",
            ["music"] = null,
            ["sound"] = null
        };
        // NPC 台词的原版动作 / 语音；旁白、选项、「下一步」没有（写了的解析时已经报错）
        if (s.Kind == SlotKind.Say && l.Kind == DlgKind.Npc) Motion(anim, l);
        return anim;
    }

    /// `anim` / `voice` 编进原生 animations / lipSyncs（键序照原版）。end 0 = 开服时服务端照原版填（Server\NativeMotions）；
    /// `voice 名字 秒数` 的 end 和这句的字幕都用写的秒数。⚠️ 原生到 end 秒掐断语音、在 end 前收动作，end 留 0 动作会出错（服务端一定填）
    static void Motion(Dictionary<string, object?> anim, DlgLine l)
    {
        if (l.Anims.Count > 0)
            anim["animations"] = new List<object>
            {
                new Dictionary<string, object?> { ["animationId"] = l.Anims[0], ["start"] = 0.0, ["end"] = 0.0, ["speed"] = 1.0 }
            };
        if (l.Voice == null) return;
        var end = l.VoiceSeconds != null && double.TryParse(l.VoiceSeconds, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : 0.0;
        anim["lipSyncs"] = new List<object>
        {
            new Dictionary<string, object?> { ["lipSyncId"] = l.Voice, ["start"] = 0.0, ["end"] = end, ["volume"] = 1.0 }
        };
        if (end > 0 && anim["subtitles"] is List<object> subtitles)
            foreach (var sub in subtitles.OfType<Dictionary<string, object?>>()) sub["end"] = end;
    }

    /// 这一句的背景：(图片, 视频, 视频只播一次, 明确不要背景)。视频退回同名图片当海报；`bg none` 见 NoBg
    (string? Bg, string? Video, bool Once, bool None) Background(DlgNode node, DlgLine l)
    {
        var bg = l.Bg ?? node.Bg;
        var once = l.Bg != null ? l.BgOnce : node.BgOnce;
        if (NoBg.Is(bg))
        {
            if (once) WarnOnce(l, L($"第 {l.SourceLine} 行：`bg none` 后面的 `once` 没有意义（只有视频才分播一次），已忽略", $"Line {l.SourceLine}: `once` after `bg none` means nothing (only videos can play once); ignored"));
            return (null, null, false, true);
        }
        if (bg != null && IsVideo(bg))
        {
            // 原生对话只有图片，没有视频（`media` 里就 image / music / sound 三格）。视频由客户端插件按 media\*.json 自己播，
            // 原生数据里退回同名图片当海报：插件没装、或者视频文件缺了，这一句至少还有张图
            var still = StillFor(bg);
            if (still == null)
                WarnOnce(l, L($"第 {l.SourceLine} 行：`{bg}` 没有同名图片当海报，视频文件缺了的话这一句会**没有背景**。"
                    + $"在视频旁边放一张同名的 `{Path.GetFileNameWithoutExtension(bg)}.png` 就能顶上",
                    $"Line {l.SourceLine}: `{bg}` has no picture of the same name to use as a poster, so if the video file is missing this line has **no background**. Put a `{Path.GetFileNameWithoutExtension(bg)}.png` next to the video to cover it"));
            return (still, bg, once, false);
        }
        if (once && bg != null) WarnOnce(l, L($"第 {l.SourceLine} 行：`once` 对图片没有意义（只有视频才分播一次），已忽略", $"Line {l.SourceLine}: `once` means nothing for a picture (only videos can play once); ignored"));
        return (bg, null, once, false);
    }

    readonly HashSet<(DlgLine, string)> warned = new();

    /// 同一句会编好几遍（拆成几份、尾声每个选项一份拷贝、抉择窗的两条去路）：同一句的同一条警告只报一次
    void WarnOnce(DlgLine l, string text)
    {
        if (warned.Add((l, text))) Warnings.Add(text);
    }

    internal static bool IsVideo(string file) =>
        file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);

    /// 视频的「剧照」：images\dialogue\ 里同名的图片，找不到返回 null
    string? StillFor(string video)
    {
        var dir = doc.ImageDir;
        if (dir == null) return null;
        var baseName = Path.GetFileNameWithoutExtension(video);
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
            if (File.Exists(Path.Combine(dir, baseName + ext))) return baseName + ext;
        return null;
    }

    /// 文件名 → 原生 media.image 网址里那一段（`/files/dialogue/event/<这个名字>`）= Safe(主名) + 扩展名。
    /// 服务端 DialogueInjector.PointImages 拿它在包的 images\dialogue\ 里找图（PackAssets.KeyOf 按 Safe(主名) 认）、换成带包名的网址。
    /// 要转是因为原生对话图名都是 24 位 id、没空格，包里的图常叫 `Narrate 1.png` 这种，空格进了网址就断
    public static string WebName(string fileName) =>
        Safe(Path.GetFileNameWithoutExtension(fileName)) + Path.GetExtension(fileName);

    /// 只留 ASCII 字母数字和 `_` `-`，其余一律换成 `_`。
    /// ⚠️ 必须和服务端 Shared.Safe 一字不差：服务端按它的规则在包里找台词图，规则不一样就换不上、图取不到
    public static string Safe(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString();
    }

    // ───────────────────────── 动作 ─────────────────────────

    /// 一份的全部动作：提示记号 → 按计划逐段（接 / 交 / 改状态 / 写变量 / 只出一次 / 上交 / 好感，受守卫的按这份选中的情形）→ 去向。
    /// 计划见 NativeEmitter.Guards.cs
    List<object> Actions(Slot s, Row r)
    {
        var list = new List<object>(HintMarkEffects(s, r.Seed));
        foreach (var step in PlanOf(s).Steps)
            list.AddRange(StepActions(step, r));
        CheckOneQuestAction(s.Line, list);
        if (s.Kind == SlotKind.Choice && s.Epilogue is { } epilogue)
            list.Add(Goto(r.Seed, epilogue));             // 选完先播尾声；选项本来的去向留到尾声最后一步（见 Number）
        else if (s.Kind == SlotKind.Choice)
            list.AddRange(Destination(s.Line, r.Seed, lineNext[s.Line], r.Id));
        else if (s.HasContinue)
            list.Add(Goto(r.Seed, s.Next));               // 先停在「下一步」；跳转（-> 节点）由「下一步」去做
        else
            list.AddRange(Destination(s.Line, r.Seed, s.Next, r.Id));
        return list;
    }

    static readonly HashSet<string> QuestActionTypes = new(StringComparer.Ordinal) { "AcceptQuest", "FinishQuest", "HandoverItem" };
    readonly HashSet<DlgLine> conflictReported = new();

    /// ⚠️ 一行（拆出来的每一份都算）最多一个任务动作：原版一行只放一个 AcceptQuest / FinishQuest / HandoverItem（4528 行没有一行带两个），
    /// 带两个原生报 `Conflicting actions`、整行点了没反应。解析时只拦得住两个 accept / 两个 complete，
    /// `accept` + 交任务型 `complete`、两条 `setstatus`、`handover` + `accept` 这些要编出来才数得清；「写变量型交 + 接」是 SetVariable + AcceptQuest，不算
    void CheckOneQuestAction(DlgLine l, List<object> actions)
    {
        var types = actions.OfType<Dictionary<string, object?>>()
            .Select(a => a.GetValueOrDefault("type") as string)
            .Where(t => t != null && QuestActionTypes.Contains(t)).ToList();
        if (types.Count <= 1 || !conflictReported.Add(l)) return;
        Errors.Add(L($"第 {l.SourceLine} 行：原版一行只能放一个任务动作，这一行编出来有 {types.Count} 个（{string.Join(" + ", types)}）—— 分成几个选项",
            $"Line {l.SourceLine}: the stock game allows one quest action per line, but this line builds to {types.Count} ({string.Join(" + ", types)}) — split it into several options"));
    }

    /// 剧情提示「对话结束弹」（`hint: talk 商人 节点`）：走到这个节点就把那条提示的「走到了」变量写成 1（Profile 档，和 `set` 一样存进档案；
    /// 局内对话撤离时合并，新手教程那张图靠服务端 StoryState 带回）。挂在节点第一句上：一进节点就执行（原生执行台词不等玩家），客户端等对话框关了再弹
    IEnumerable<object> HintMarkEffects(Slot s, string seed)
    {
        if (s.Kind != SlotKind.Say || !firstSay.TryGetValue(s.Node.Name, out var first) || first != s) yield break;
        if (!doc.HintMarks.TryGetValue(s.Node.Name, out var vars)) yield break;
        foreach (var v in vars)
            yield return SetVar(v, 1, "Profile", seed, "hint", v);
    }

    /// `standing +0.01`（改本剧本的商人）或 `standing 商人id=+0.01`（改别家）：写一个 Profile 变量，服务端 DialogueStanding 看到它就改好感
    IEnumerable<object> StandingEffects(DlgNode node, DlgLine l, string seed)
    {
        if (l.Standing == null) yield break;
        if (!ParseStanding(l.Standing, out var trader, out var delta))
        {
            WarnOnce(l, L($"第 {l.SourceLine} 行：`standing {l.Standing}` 看不懂（写 `standing +0.01` 或 `standing 商人id=+0.01`），已忽略",
                $"Line {l.SourceLine}: can't read `standing {l.Standing}` (write `standing +0.01` or `standing traderId=+0.01`); ignored"));
            yield break;
        }
        // 按「节点里第几个选项」算（同 once，见 OptionVar）：服务端每个变量每份档案只加一次，id 跟着句子数量变的话同一个选项能再加一次
        var variableId = OptionVar("standing", node, l);
        StandingChanges[variableId] = new Dictionary<string, object?> { ["trader"] = trader ?? doc.TraderId, ["delta"] = delta };
        yield return SetVar(variableId, 1, "Profile", seed, "standing");
    }

    /// `+0.01` → (null, 0.01)；`商人id=-0.02` → (商人id, -0.02)。商人 id 要 24 位十六进制，数要是有限的数
    static bool ParseStanding(string raw, out string? trader, out double delta)
    {
        trader = null;
        delta = 0;
        var eq = raw.IndexOf('=');
        if (eq >= 0)
        {
            var id = raw[..eq].Trim();
            if (!IsHex24(id)) return false;
            trader = id.ToLowerInvariant();
            raw = raw[(eq + 1)..];
        }
        return double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out delta)
            && double.IsFinite(delta);
    }

    static bool IsHex24(string s) => s.Length == 24 && s.All(Uri.IsHexDigit);

    /// `set 变量=值`：Profile 档 —— 跨对话、跨章节都留着。Dialogue 档一退出对话就没了，分支旗子不能用那个。
    IEnumerable<object> SetEffects(DlgLine l, string seed) =>
        l.Sets.Select(x => (object)SetVar(VarId(x.Name), int.TryParse(x.Value, out var v) ? v : 1, "Profile", seed, "set", x.Name));

    /// 一条 SetVariable 动作。tag 拼进动作 id 的种子（`Ids.Make("action", 种子, …tag)`）
    static Dictionary<string, object?> SetVar(string variableId, int value, string scope, string seed, params string[] tag) => new()
    {
        ["variableId"] = variableId,
        ["value"] = value,
        ["saveScope"] = scope,
        ["type"] = "SetVariable",
        ["id"] = ActionId(seed, tag)
    };

    static string ActionId(string seed, string[] tag) => Ids.Make(new[] { "action", seed }.Concat(tag).ToArray());

    /// 走完这一句之后怎么收尾，多数是一条 SetVariable 把 MainVariable 推到 next（没有跳转时去几号：选项是岔路口后面那一号，其余是下一句）。
    /// ⚠️ 退出也必须推状态机（原生 183 条 QuitAction 后面全都跟一条 SetVariable）：只发 QuitAction 不推的话对话框关了、这一步没收尾，
    /// 人物锁住动不了、鼠标指针留在屏幕上；推到专门留的空号 quitState。
    /// ⚠️ 开商人界面的 `@trade` / `@quests` / `@services` 不推：界面关掉之后玩家还在同一个岔路口，推了就回不到那几个选项。
    /// `@close` / `@leave` / `@visit` = 退出；`@start` = 回入口。lineId = 执行这些动作的那一句（`@services` 要登记它，客户端看到这句再切页）
    IEnumerable<Dictionary<string, object?>> Destination(DlgLine l, string seed, int next, string lineId)
    {
        if ((l.Kind == DlgKind.Choice && l.Target == null) || IsQuit(l.Target))
        {
            if (l.Target == "@visit")
                WarnOnce(l, L($"第 {l.SourceLine} 行：`-> @visit` 在 5.0 等于关闭对话（自定义商人没有原版对话；加话剧本要回原版商人的入口页写 `-> @start`）",
                    $"Line {l.SourceLine}: in 5.0 `-> @visit` just closes the dialogue (custom traders have no stock dialogue; an add-on script goes back to the stock trader's main page with `-> @start`)"));
            yield return Quit(seed, l.Target);
            yield return Goto(seed, quitState);
            yield break;
        }
        // 加话剧本的 @start = 回这个商人的原版入口页：SwitchDialog 后面照跨剧本跳转把自己推到空号
        if (l.Target == "@start" && doc.Addon) { yield return SwitchToEntry(seed); yield return Goto(seed, quitState); yield break; }
        if (l.Target == "@start") { yield return Goto(seed, EntryState); yield break; }
        if (l.Target != null && l.Target.StartsWith('@')) { yield return Screen(l.Target, seed, lineId); yield break; }

        // 跨剧本跳转：原生 SwitchDialog，后面照原生跟一条 SetVariable，把自己的状态机推到空号（同退出：原版 619 条全推到没有台词的号上）
        if (DlgDocument.TryCrossScript(l.Target, out var trader, out var node))
        {
            yield return SwitchTo(trader, node, seed);
            yield return Goto(seed, quitState);
            yield break;
        }

        yield return Goto(seed, l.Target != null ? nodeStart[l.Target] : next);
    }

    static bool IsQuit(string? target) => target is "@close" or "@leave" or "@visit";

    /// 跨剧本跳转的 SwitchDialog：目标剧本的文件名就是商人 id（Build.CheckCrossScripts 核对过），所以两个 id 都能直接算出来
    static Dictionary<string, object?> SwitchTo(string trader, string node, string seed) => new()
    {
        ["dialogId"] = Ids.Make("dialogue", trader, trader),
        ["splitterNodeId"] = Ids.Make("startpoint", trader, node),
        ["type"] = "SwitchDialog",
        ["needNotification"] = false,
        ["id"] = Ids.Make("action", seed, "switch", trader, node)
    };

    /// 加话剧本的 `-> @start`：回这个商人的原版入口页。入口对话 id 和起点键是原版数据（原版更新会变），编译时不写死：
    /// dialogId 先写本剧本的商人 id 占位、splitterNodeId 空着，服务端开服时现查换上（AddonDialogues）
    Dictionary<string, object?> SwitchToEntry(string seed) => new()
    {
        ["dialogId"] = doc.TraderId,
        ["splitterNodeId"] = null,
        ["type"] = "SwitchDialog",
        ["needNotification"] = false,
        ["id"] = Ids.Make("action", seed, "switch", "@start")
    };

    /// 加话剧本的开场节点（编号排第一的那个）：它的选项编成 0 号、嵌进原版入口页
    bool IsAddonOpening(DlgNode node) => doc.Addon && node.Name == StartNodeName;

    /// 退出。不写去向的种子是 "quit"；写了 `@close` 之类的用去向本身
    static Dictionary<string, object?> Quit(string seed, string? target) => new()
    {
        ["type"] = "QuitAction",
        ["needNotification"] = false,
        ["id"] = Ids.Make("action", seed, target ?? "quit")
    };

    Dictionary<string, object?> Goto(string seed, int next) => new()
    {
        ["variableId"] = DialogueId,
        ["value"] = next,
        ["saveScope"] = "Dialogue",
        ["type"] = "SetVariable",
        ["id"] = Ids.Make("action", seed, "goto", next.ToString())
    };

    /// 开商人界面：`@trade` → 交易页、`@quests`（4.1.6 的写法 `@tasks` 也认）→ 任务页，原生动作现成。
    /// `@services`：原生没有「开服务页」的动作，发开交易界面的那个，再把这句登记进 Screens，客户端看到它再切到服务页
    Dictionary<string, object?> Screen(string target, string seed, string lineId)
    {
        if (target == "@services") Screens[lineId] = "Services";
        return new Dictionary<string, object?>
        {
            ["type"] = target is "@quests" or "@tasks" ? "QuestsScreenAction" : "TradingScreenAction",
            ["needNotification"] = false,
            ["id"] = Ids.Make("action", seed, target)
        };
    }

    // ───────────────────────── 触发条件 ─────────────────────────

    /// 一份的出现条件。原生逻辑是 OR-of-AND：主组把子组 OR 起来、子组内部 AND。一般只要一个子组：状态号 + 可见门 + 这一份的守卫条件；
    /// 只写 `ifitems 任务`、那个任务有几个交物条件时是几个子组（哪个条件有东西可交都算，见 ItemAlternatives）
    Dictionary<string, object?> Trigger(Slot s, Row r)
    {
        var conds = new List<object> { StateCond(s.State) };
        conds.AddRange(VisibleConds(s.Node, s.Line));
        conds.AddRange(r.Conds);
        var alts = ItemAlternatives(s.Line);
        return alts == null ? Group(conds) : Groups(alts.Select(a => conds.Concat(a).ToList()));
    }

    /// 只看状态号（「下一步」用）。
    Dictionary<string, object?> StateTrigger(int state) => Group(new List<object> { StateCond(state) });

    Dictionary<string, object?> StateCond(int state) => VarIs(DialogueId, "==", state);

    static Dictionary<string, object?> VarIs(string variableId, string op, int value) => new()
    {
        ["variableId"] = variableId,
        ["value"] = value,
        ["operator"] = op,
        ["type"] = "VariableValue"
    };

    static Dictionary<string, object?> Group(List<object> conds) => Groups([conds]);

    static Dictionary<string, object?> Groups(IEnumerable<List<object>> subgroups) => new()
    {
        ["type"] = "MainLogicalGroup",
        ["Conditions"] = subgroups
            .Select(c => (object)new Dictionary<string, object?> { ["type"] = "LogicalSubGroup", ["Conditions"] = c })
            .ToList()
    };

    Dictionary<string, object?> VarCond(string expr)
    {
        var eq = expr.IndexOf('=');
        var name = eq < 0 ? expr : expr[..eq];
        var value = eq < 0 ? 1 : int.TryParse(expr[(eq + 1)..], out var v) ? v : 1;
        return VarIs(VarId(name), "==", value);
    }

    /// `set` / `ifvar` 的变量 id：按本剧本算（`Ids.Make("var", 剧本, 名字)`，⚠️ 别改，档案里已有的值靠它对上）；
    /// 别的剧本写、这里只读的按写它的那个剧本算（DlgDocument.VarOwners），不然同一个名字在两个剧本里是两个变量、读不到。
    /// 名字本身是 24 位十六进制就原样当 id：剧本能直接引用原生 / 内容包的变量和变量组（组的值客户端现算成员之和）
    string VarId(string name) =>
        IsHex24(name) ? name.ToLowerInvariant() : Ids.Make("var", doc.VarOwners.GetValueOrDefault(name, doc.IdName), name);

    string Quest(string alias) => doc.Quests.GetValueOrDefault(alias, alias);

    // ───────────────────────── 文案 ─────────────────────────

    /// 对话元素自带的各语言文案（原生对话的文案存在元素里，不用往全局 locales 塞）。
    /// 母语从 `.dlg` 来，其余语言从 `.loc` 来；没有英文的补一份 en（正文抄母语、固定文案用英文）
    Dictionary<string, Dictionary<string, string>> Localization()
    {
        var all = new Dictionary<string, Dictionary<string, string>>();

        var native = new Dictionary<string, string>();
        foreach (var node in doc.Nodes)
            foreach (var l in node.Lines.Where(Speakable))
                native[SubtitleId(node, l)] = l.Text;
        all[doc.NativeLang] = native;

        doc.Translations.TryGetValue("en", out var en);
        foreach (var (lang, rows) in doc.Translations)
            if (lang != doc.NativeLang) all[lang] = Translated(lang, rows, lang == "en" ? null : en);
        // 没有英文：补一份 en（正文抄母语）。服务端拿 en 给没写的语言补，固定文案（「下一步」「（结束）」）这样各语言都是英文、不是中文
        if (!all.ContainsKey("en")) all["en"] = new Dictionary<string, string>(native);
        AddFixedTexts(all);
        return all;
    }

    /// 一种语言的译文：缺的句子逐句退回英文、再退回母语（缺一句游戏里就显示一串 id）。缺几句、有几个键对不上任何一句，按文件各警告一条（WarnLoc）
    Dictionary<string, string> Translated(string lang, Dictionary<string, string> rows, Dictionary<string, string>? en)
    {
        var map = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var node in doc.Nodes)
            foreach (var l in node.Lines.Where(Speakable))
            {
                var key = $"{node.Name}.{l.LocIndex}";
                used.Add(key);
                if (rows.TryGetValue(key, out var text) && text.Length > 0) { map[SubtitleId(node, l)] = text; continue; }
                missing.Add(key);
                map[SubtitleId(node, l)] = en != null && en.TryGetValue(key, out var english) && english.Length > 0 ? english : l.Text;
            }
        WarnLoc(lang, rows, used, missing);
        return map;
    }

    void WarnLoc(string lang, Dictionary<string, string> rows, HashSet<string> used, List<string> missing)
    {
        var file = $"{doc.Name}.{lang}.loc";
        if (missing.Count > 0)
            Warnings.Add(L($"{file} 缺 {missing.Count} 句译文（第一句是 `{missing[0]}`），这几句先用英文、没有英文就用母语原文顶上",
                $"{file} is missing {missing.Count} translation(s) (the first is `{missing[0]}`); those lines fall back to English, or to the original text when there's no English"));
        var stray = rows.Keys.Where(k => !used.Contains(k) && !HeaderLocKey(k)).ToList();
        if (stray.Count > 0)
            Warnings.Add(L($"{file} 有 {stray.Count} 个键对不上任何一句（例如 `{stray[0]}`）—— 多半是改了节点名或句子数量，译文会错位，对一下",
                $"{file} has {stray.Count} key(s) that match no line (e.g. `{stray[0]}`) — most likely a node was renamed or lines were added or removed, so translations may be misaligned; check them"));
    }

    /// `.loc` 里不属于台词的键：商人名 `trader.name`、触发点提示语 `trigger.N`（ZoneEmitter.Label 读）
    bool HeaderLocKey(string key) =>
        key == "trader.name"
        || (key.StartsWith("trigger.", StringComparison.Ordinal) && int.TryParse(key[8..], out var n) && n >= 1 && n <= doc.Triggers.Count);

    /// 编译器自己加的几句：「下一步」、补的「（结束）」（这两样没对应翻译的语言退回英文）、补的「……」、入口路由的空字幕（各语言都是空串）
    void AddFixedTexts(Dictionary<string, Dictionary<string, string>> all)
    {
        if (slots.Any(s => s.Kind == SlotKind.Continue))
            foreach (var (lang, map) in all)
                map[ContinueTextId] = ContinueText.TryGetValue(lang, out var t) ? t : ContinueText["en"];
        if (ends.Count > 0)
            foreach (var (lang, map) in all)
                map[EndTextId] = EndText.TryGetValue(lang, out var e) ? e : EndText["en"];
        foreach (var (node, dots) in ellipses)
            foreach (var map in all.Values)
                map[SubtitleId(node, dots)] = dots.Text;
        if (HasWhen || firstState >= 0)
            foreach (var map in all.Values)
                map[RouterTextId] = string.Empty;
    }

    public int StateCount => stateCount;
    public int LineCount => doc.Nodes.Sum(n => n.Lines.Count(Speakable));
}
