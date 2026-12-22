using System.Collections.Generic;

namespace VisitAPI.Compiler;

/// 新语法的一行台词。
public class DlgLine
{
    public DlgKind Kind;
    /// 母语文本（.dlg 里写的那种语言）
    public string Text = string.Empty;
    /// 跳转目标：节点名，或 `@trade` 这种内置动作。null = 说完就退出。
    public string? Target;
    /// 背景图 / 视频
    public string? Bg;
    public bool BgOnce;
    /// `set 变量=值`
    public List<(string Name, string Value)> Sets = new();
    /// `if <任务别名>=<状态>[/<状态>]`、`ifnot …`、`ifvar <变量>=<值>`：每种都能写几条，全部要满足（原生同一子组 AND）
    public List<string> Ifs = new();
    /// `ifnot 任务=状态[/状态]`：任务不在这些状态才显示
    public List<string> IfNots = new();
    public List<string> IfVars = new();
    /// `done <目标id>`：这个目标打勾了才显示，只写在选项上、能写几条、全部要满足；编成原生 QuestConditionStatus（任务按 QuestKinds.ObjectiveOwner 找）。
    /// 不算作者写了任务门（NativeEmitter.HasQuestGate）：接 / 交的自动门照补。目标打过勾就一直是打勾的，任务交完了还想藏起来要另写 `if`
    public List<string> IfDones = new();
    /// `accept 任务` / `complete 任务`：一个选项最多接一个、交一个（原版一个选项只放一个任务动作），留成列表只为把多写的数出来报错
    public List<string> Accepts = new();
    public List<string> Completes = new();
    /// `setstatus 任务=Started|Success|Fail`。Status 是写的原文，核对在解析器
    public List<(string Quest, string Status)> SetStatuses = new();
    /// `once`：这条选项一个档案只能点一次
    public bool Once;
    /// `always`：不补自动门，接 / 交只在合法时执行
    public bool Always;
    /// `audio 文件`：这句台词 / 旁白的语音
    public string? Audio;
    /// `anim 动作名`：NPC 台词的原版动作（原生 animations 的 animationId，按说话人的模型，原版商人的 3D 房间里才看得到）。
    /// 一句只认一个、旁白 / 选项上写都报错；留成列表只为把多写的数出来报错（同 Accepts），编译只用第一个
    public List<string> Anims = new();
    /// `voice 语音名` / `voice 名字 秒数`：NPC 台词的语音（原生 lipSyncs 的 lipSyncId）。原版商人用原版录音（时长由服务端开服照原版填）；
    /// 自定义商人放包里 `voice\<商人id>\<名字>.wav`（插件放，只放得了 WAV）。只写在 NPC 台词上，和 `audio` 二选一
    public string? Voice;
    /// `voice 名字 秒数` 的秒数原文（没写是 null）：自己录的语音有多长，编进 end、字幕跟着它。存原文，编辑器写回照原样
    public string? VoiceSeconds;
    /// `bgm …` 写在旁白 / 台词 / 选项上：编译报错（只能写在节点头）。同 Anims，只记着给编辑器看
    public string? Bgm;
    /// 这一行写了不止一个的「只认一个」的修饰符（`bg` / `audio` / `bgm` / `voice` / `standing` / `handover` / `ifitems 任务` / `confirm` / `->`，吃到第二个记一次）：编译报错。
    /// 同 Anims 只记着给编辑器看 —— 模型里只放得下一个，改一下这一行另一个就悄悄没了，带它的剧本只能看（ScriptRead）
    public List<string> Twice = new();
    /// `standing +0.01`
    public string? Standing;
    /// `handover 任务`：交物品。编成原生 HandoverItem，客户端弹原生的交物品窗口
    public string? HandoverQuest;
    /// `ifitems [任务]`：身上有能交的东西才显示。没写任务就看同一行的 handover
    public bool IfItems;
    public string? IfItemsQuest;
    /// `confirm 键 [-> 节点]`：关键抉择窗。「是」走这条选项本来的去向，「否」退回选项页或跳到这个节点
    public string? ConfirmKey;
    public string? ConfirmNo;
    /// 本行在所属节点内的编号（1 起），用来对 `.loc` 的键
    public int LocIndex;
    /// 源文件行号，报错用
    public int SourceLine;

    // ── 返回第一条（一个选项最多接一个、交一个）：动作守卫（NativeEmitter.Guards）用 ──
    public string? AcceptQuest => Accepts.Count > 0 ? Accepts[0] : null;
    public string? CompleteQuest => Completes.Count > 0 ? Completes[0] : null;
}

public enum DlgKind { Narration, Npc, Choice, Comment }

/// `bg none`：这一句明确不要背景（写在节点头 = 这个节点里没自己写 bg 的每一句都不要），插件把上一张撤掉、露出后面的画面。
/// 一个 bg 都没写的句子接着显示上一张（插件为了换句不闪），所以要「空」得明写 none。none 不是文件名，大小写都认
public static class NoBg
{
    public const string Word = "none";
    public static bool Is(string? bg) => string.Equals(bg?.Trim(), Word, System.StringComparison.OrdinalIgnoreCase);
}

public class DlgNode
{
    public string Name = string.Empty;
    public string? Bg;
    public bool BgOnce;
    /// `<节点>  bgm 文件`：节点第一句出现时开始放
    public string? Bgm;
    /// 节点头的 `anim …`：编译报错（动作写在 NPC 台词上，见 DlgLine.Anims）。只记着给编辑器看
    public List<string> Anims = new();
    /// 节点头上编译器看不懂、或者只能写在台词 / 选项上的东西（含 `voice`）、同一种写了两次的（两个 bg）：都报错。
    /// 只记着给编辑器看：带它的节点头编辑器放不下
    public bool HeadUnread;
    public List<DlgLine> Lines = new();
    public int SourceLine;
}

/// 新语法的触发器行（`raid <图> … -> …`）。编译成 `zones\*.json`，归客户端用。
public class DlgTrigger
{
    public string Scope = string.Empty;        // raid / hideout
    /// 地图名 / 藏身处区域。可以写多张图（`.dlg` 里用逗号分隔）：
    /// 中心区就有 `Sandbox`（普通局）和 `Sandbox_start`（新手教程）两张，地形同一套，
    /// 同一个坐标两边都成立，所以一条触发器要能同时挂。
    public List<string> Places = new();
    public (double X, double Y, double Z)? Position;
    /// `enter N秒`：可以带小数；`enter 0s` = 一开打就算。没写是 null
    public double? EnterSeconds;
    public double? Radius;
    public bool Once;
    public bool Auto;
    /// `-> <节点>`；`-> @start` = 打开剧本入口（`first` 只对它生效）
    public string? TargetNode;
    /// accept / finish / fail / start（一条线一个动作）。和 TargetNode 至多一个有值：两样写在同一行编译报错、后写的进 Leftovers
    public string? QuestAction;
    public string? QuestAlias;
    public string? If;
    /// `done <条件id>`：任务状态过了 `if` 之后，还要这个目标已经做完，触发体才放得下去。
    /// 目标由对话完成的任务要用它：任务在对话结束前一直是 Started，只看状态的话，前面的目标没做也能先把对话看了。
    public string? IfDone;
    public string? Label;                      // 藏身处按钮文字
    /// `zone <名字>`：显式指定区域 id。任务条件里引用的是名字（`VisitPlace target: "visitapi_new_trigger"`），
    /// 不写的话编译器按源文件算哈希，就和任务对不上、走进去不打勾。
    public string? ZoneName;
    public int LocIndex;                       // trigger.N
    public int SourceLine;
    /// 触发器里看不懂的词（拼错的 `onec`、空格隔开的第二张图）、认得出却不收的数（`r-3`、`enter -5s`、`(1..2, 2, 3)`）、同一种部件写的第二个、
    /// 开对话和任务动作写在同一行时后写的那截（都报错）。只记着给编辑器看：带它的行编辑器放不下，改一下就会悄悄丢掉
    public List<string> Leftovers = new();
}

/// `when level>=2 standing>=0.2 -> vip`：按玩家等级 / 这家商人的好感换入口，写在前面的先匹配。
public class DlgWhen
{
    public List<DlgWhenCond> Conds = new();
    public string Node = string.Empty;
    public int SourceLine;
}

/// `level` / `standing`，比较只有 `>=` / `<=`
public record DlgWhenCond(string Field, string Op, double Value);

/// `tab if 任务=状态[/状态]`：任务在这些状态时商人页的「访问」才能点（不满足时变灰）。
public record DlgTab(string Quest, string Statuses);

public class DlgDocument
{
    /// `-> 商人id:节点`：跳到别家剧本的节点。普通跳转（节点名、`@内置动作`）返回 false
    public static bool TryCrossScript(string? target, out string traderId, out string nodeName)
    {
        traderId = nodeName = string.Empty;
        if (target == null || target.Length < 26 || target[24] != ':') return false;
        for (var i = 0; i < 24; i++)
            if (!System.Uri.IsHexDigit(target[i])) return false;
        traderId = target[..24];
        nodeName = target[25..];
        return true;
    }

    /// 文件名主干，当内容的命名空间用（算 id 的种子之一）
    public string Name = string.Empty;
    public string TraderName = string.Empty;
    public string TraderId = string.Empty;
    public string? StartNode;
    /// 任务别名 → 24 位 id
    public Dictionary<string, string> Quests = new();
    /// 文件头 `trader` / `start` / 每条 `quest` 在源文件的第几行（0 = 没有）。编译用不到：编辑器靠它把文件头每一行认回来，没改的行原样写回
    public int TraderLine, StartLine;
    public Dictionary<string, int> QuestLines = new();
    /// 文件头 `first` / `when` / `tab` / `actor` / `scene`，行号同上（给编辑器认头用）
    public string? First;
    public List<DlgWhen> WhenRules = new();
    public DlgTab? Tab;
    /// `actor`：只存着（编辑器回写用），编译器不产出
    public string? Actor;
    /// `scene 名字`（`auto` = 按商人 id 找）：作者自制的 3D 场景，只在点「访问」时加载
    public string? Scene;
    public int FirstLine, TabLine, ActorLine, SceneLine;
    /// 文件头 `addon`（不带参数）：这份剧本是给原版商人入口页加选项的「加话剧本」，规则见 DlgParser.Addon.cs；行号同上（0 = 没写）
    public bool Addon;
    public int AddonLine;
    /// 内容包名（BuildInputs.PackName 交过来的，编辑器传包文件夹名）：addon 剧本的 id 按它算，见 IdName
    public string PackName = string.Empty;
    /// 算 id 用的剧本名：一般就是 Name；addon 剧本是「包名/剧本名」—— 文件名都是商人 id，两个包给同一个商人加话，id 不带包名就全撞。
    /// ⚠️ 不是 addon 的必须用文件名：玩家存档里的对话进度按这些 id 存，不能变
    public string IdName => Addon && PackName.Length > 0 ? PackName + "/" + Name : Name;
    public List<DlgTrigger> Triggers = new();
    public List<DlgNode> Nodes = new();
    /// 语言码 → (loc 键 → 文本)
    public Dictionary<string, Dictionary<string, string>> Translations = new();
    /// 母语语言码（默认 ch）
    public string NativeLang = "ch";
    /// 背景图目录（BuildInputs.ImageDir：编辑器给包的 `images\dialogue\`，dlgc 是剧本旁边的；没有就是 null）。
    /// 只用来给视频找同名的「剧照」顶替 —— 原生对话播不了视频，见 NativeEmitter.StillFor
    public string? ImageDir;
    /// 语音 / BGM 文件所在目录（BuildInputs.AudioDir，没有就是 null）：只用来核对文件在不在，缺了给警告
    public string? AudioDir;
    /// 抉择图目录（BuildInputs.ChoiceDir，没有就是 null）：只用来核对 `confirm` 的键有没有 键_yes / 键_no 图，缺了给警告
    public string? ChoiceDir;
    /// 任务库里的任务（BuildInputs.QuestDir 下的 `*.json`：任务 id → 原始 JSON）。
    /// 用来判断 `complete <任务>` 该编成「写变量」还是「交任务」（QuestKinds.IsHandIn）、哪些是章节任务等
    public Dictionary<string, System.Text.Json.JsonElement> QuestData = new();
    /// 别的剧本写、这个剧本只读的变量（`ifvar` 的名字）→ 写它的那个剧本算 id 用的名字（IdName）：变量 id 按写的那个剧本算，两边才是同一个档案变量。
    /// 只在本剧本里写的变量不在表里。见 NativeEmitter.VarId、Build.VarOwners
    public Dictionary<string, string> VarOwners = new(System.StringComparer.Ordinal);
    /// 剧情提示「对话结束弹」（包里 `.hints` 的 `hint: talk 商人 节点`）：节点名 → 走到这个节点要写成 1 的档案变量。
    /// 编辑器编 `.hints` 时算好交给 BuildInputs.HintMarks，编译器加在那个节点第一句的动作里（NativeEmitter.HintMarkEffects）
    public Dictionary<string, List<string>> HintMarks = new(System.StringComparer.Ordinal);
}
