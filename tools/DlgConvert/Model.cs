using System.Collections.Generic;

namespace VisitAPI.DlgConvert;

/// 一句可本地化的文本：母语写在 Text，译文按语言码挂在 Loc。
public class Localized
{
    public string Text = string.Empty;
    public Dictionary<string, string> Loc = new();
}

public enum LineKind { Narration, Npc, Choice, Comment }

/// 修饰符保序存原样（`bg` / `set` / `if` / `ifvar` / `accept` / `complete` / `standing` / `always` …）。
/// `always` 这种没有值的，Value 是 null。
public record Modifier(string Key, string? Value);

public class Line
{
    public LineKind Kind;
    public Localized Text = new();
    /// 选项的跳转目标：节点名，或 `@trade` 这种内置动作。没有就是「说完退出」。
    /// 旁白 / 台词上的是 4.1.6 节点末尾的 `-> X`（说完自动跳，见 OldDlgParser.PlaceJump）。
    public string? Target;
    public List<Modifier> Modifiers = new();
    /// 本行在所属节点内的本地化编号（1 起）。注释行是 0。
    public int LocIndex;
}

public class Node
{
    public string Name = string.Empty;
    /// 节点级背景（`<节点> bg: X.png`）
    public string? Bg;
    public bool BgOnce;
    /// 节点 BGM（`<节点> bg: X.png | bgm: theme.ogg`）
    public string? Bgm;
    public List<Line> Lines = new();
    /// 4.1.6 节点体里单独一行 `-> X`（这一屏播完自动切到 X）和它在源文件的行号
    public string? JumpTo;
    public int JumpLine;
}

/// 触发器。旧语法的形态太多，这里按字段拆开存，写出去时再拼。
/// 4.1.6 一条线能同时写 accept / finish / fail，5.0 一条线一个动作 —— 读的时候就拆成几条（OldDlgParser.Expand）。
public class Trigger
{
    /// `raid` 或 `hideout`
    public string Scope = string.Empty;
    /// 地图名 或 藏身处区域名
    public string Place = string.Empty;
    /// 有坐标就填，`enter` 式的没有
    public (double X, double Y, double Z)? Position;
    /// `enter <秒>`：小数照留（4.1.6 是浮点），`enter 0` 也是「有 enter」
    public double? EnterSeconds;
    /// `dist <n>` → 新语法写 `r<n>`；有坐标却没写 dist 的按 4.1.6 默认 3 米
    public double? Radius;
    public bool Once;
    public bool Auto;
    /// `node <名字>` → 新语法统一成 `-> <名字>`；4.1.6 不写节点、也没有任务动作的 = 打开入口，写 `-> @start`
    public string? TargetNode;
    /// `accept <任务>` / `finish <任务>` / `fail <任务>`
    public string? QuestAction;
    public string? QuestId;
    /// `if <任务id>=<状态>[/<状态>]`
    public string? IfExpr;
    /// 藏身处触发的按钮文字，可本地化
    public Localized? Label;
    /// 没能识别的部分原样留着，绝不丢
    public string? Unparsed;
}

public class Document
{
    public string TraderId = string.Empty;
    public Localized TraderName = new();
    public string? StartNode;
    /// 文件头 `first:` / `when:` / `tab:` / `scene:`。when 存的是已经排成新语法的 `条件  -> 节点`
    public string? First;
    public List<string> When = new();
    /// `tab: if <任务>=<状态>` 里 `if` 后面那截
    public string? Tab;
    public string? Scene;
    /// 4.1.6 文件头 `quest 别名 = id`：剧本自己起的任务别名，转换时先换回 id、再换成任务名
    public Dictionary<string, string> LocalQuests = new();
    public List<Trigger> Triggers = new();
    public List<Node> Nodes = new();
    /// 头部（trader / start / trigger 之前）出现的注释，原样保留
    public List<string> HeaderComments = new();
    /// 文件里出现过的所有语言码，按首次出现顺序
    public List<string> Languages = new();
}
