using System.Linq;

namespace VisitAPI.Compiler;

/// 选项图标按用途，照原版 templates\dialogue.json 玩家选项的习惯（按「这一句做什么」统计，取最多的）：接任务 IndexFinger、交任务 QuestIcon、
/// 写变量让任务完成 / 上交物品 / 普通跳转 / 「下一步」DialogBubble、退出 QuitIcon（接任务又退出也是）、开交易 ShoppingCart、开任务页 QuestionMark、「返回」BackArrow。
/// 图标看这句写了什么，不看这次执行了什么（拆成几份的行用同一个图标）。
public partial class NativeEmitter
{
    string Icon(DlgLine l)
    {
        if (l.Kind != DlgKind.Choice) return "DialogBubble";
        if (l.HandoverQuest != null) return "DialogBubble";
        var finishes = l.Completes.Select(Quest)
            .Concat(l.SetStatuses.Where(s => DlgParser.SetStatusKind(s.Status) == QuestStatuses.Success).Select(s => Quest(s.Quest)))
            .ToList();
        if (finishes.Any(IsHandIn)) return "QuestIcon";
        if (finishes.Count > 0) return "DialogBubble";
        var accepts = l.Accepts.Count > 0 || l.SetStatuses.Any(s => DlgParser.SetStatusKind(s.Status) == QuestStatuses.Started);
        if (accepts) return Quits(l) ? "QuitIcon" : "IndexFinger";
        return TargetIcon(l);
    }

    static bool Quits(DlgLine l) => l.Target == null || IsQuit(l.Target);

    /// 只看去向：退出 / 开交易（服务页同在商人界面）/ 开任务页 / 回入口（原版「返回」）/ 其余（跳节点、跨剧本）
    static string TargetIcon(DlgLine l) => l.Target switch
    {
        null or "@close" or "@leave" or "@visit" => "QuitIcon",
        "@trade" or "@services" => "ShoppingCart",
        "@quests" or "@tasks" => "QuestionMark",
        "@start" => "BackArrow",
        _ => "DialogBubble"
    };
}
