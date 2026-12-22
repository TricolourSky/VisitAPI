using System.Collections.Generic;
using System.Linq;

namespace VisitAPI.Compiler;

/// 产出章节启动器任务（`.dlg` 里 `-> start <章节>` 的触发器），Build 调。章节光被 mainQuestNotes 点名还不会出现，得先被「启动」：原生的做法是
/// 一条隐藏任务，走到某处就完成、一完成章节立刻开始（SPT 的 StarterCompleted：在章节已经在跑时会失败的隐藏任务就是该章节的启动器）。
/// 照抄原版 Batya 那章的启动器 68d68948fa5f24b696041a6d：隐藏、不是剧情任务、挂 Player Trader、AvailableForStart 空、完成 = VisitPlace、Fail = Quest(章节)。
public class StarterEmitter(DlgDocument doc)
{
    /// 剧情专用的假商人（原版 10 个章节和它们的启动器全挂在它名下）。
    /// ⚠️ 启动器要用它，不要用自定义商人：SPT 的 QuestHelper 会把「商人不存在」的任务过滤掉，这个商人是原生的、一定在
    public const string StoryTrader = "67f7af56c117b6140af2a607";

    /// 返回 `{ "<启动器id>": {…} }`，没有启动器就返回 null。没坐标的启动器解析时已经报错（DlgParser.ValidateTrigger），编不到这里
    public Dictionary<string, object?>? Emit()
    {
        var starters = doc.Triggers.Where(t => t.QuestAction == "start").ToList();
        if (starters.Count == 0) return null;

        var all = new Dictionary<string, object?>();
        foreach (var t in starters)
        {
            var id = Ids.Make("starter", doc.IdName, t.QuestAlias!);
            all[id] = Quest(id, t);
        }
        return all;
    }

    Dictionary<string, object?> Quest(string id, DlgTrigger t)
    {
        var chapter = doc.Quests.GetValueOrDefault(t.QuestAlias!, t.QuestAlias!);
        // 键的先后：先固定字段、再这几样（一动编出来的文件就变）
        var q = Header(id, t);
        // 原版启动器三个键都在、值都是 null，照抄
        q["notes"] = new Dictionary<string, object?> { ["Started"] = null, ["Success"] = null, ["Fail"] = null };
        q["rewardsInfo"] = new List<object>();
        q["conditions"] = Conditions(id, t, chapter);
        q["rewards"] = new Dictionary<string, object?>
        {
            ["Started"] = new List<object>(),
            ["Success"] = new List<object>(),
            ["Fail"] = new List<object>()
        };
        q["localization"] = Localization(id, t);
        return q;
    }

    /// 启动器任务的固定字段（照原版启动器）
    Dictionary<string, object?> Header(string id, DlgTrigger t) => new()
        {
            ["_id"] = id,
            ["QuestName"] = $"{t.QuestAlias} 启动器",
            ["traderId"] = StoryTrader,
            ["location"] = "any",
            // 照原版启动器：类型 Discover、instantComplete=true。
            // ⚠️ instantComplete 是关键：不开的话条件满足后只停在 AvailableForFinish，没人去「交任务」，章节就永远不会开始
            ["type"] = "Discover",
            ["side"] = "Pmc",
            ["progressSource"] = "eft",
            ["acceptanceAndFinishingSource"] = "eft",
            ["rankingModes"] = new List<object>(),
            ["gameModes"] = new List<object>(),
            ["arenaLocations"] = new List<object>(),
            ["image"] = "",
            ["icon"] = "",
            // 隐藏：玩家的任务列表里不该看到「启动器」这种东西
            ["notDisplayedQuest"] = true,
            ["isStoryQuest"] = false,
            ["secretQuest"] = false,
            ["isKey"] = false,
            ["restartable"] = false,
            ["instantComplete"] = true,
            ["canShowNotificationsInGame"] = false,
            ["inBufferZoneOnly"] = false,
            ["tierAccessory"] = 0,
            ["status"] = 0,
            ["name"] = $"{id} name",
            ["description"] = $"{id} description",
            ["note"] = "",
            ["startedMessageText"] = "",
            ["successMessageText"] = "",
            ["failMessageText"] = "",
            ["changeQuestMessageText"] = "",
            ["acceptPlayerMessage"] = "",
            ["declinePlayerMessage"] = "",
            ["completePlayerMessage"] = ""
        };

    Dictionary<string, object?> Conditions(string id, DlgTrigger t, string chapter) => new()
    {
        // 空的 —— 一开档就可用，和原版启动器一样
        ["AvailableForStart"] = new List<object>(),
        ["AvailableForFinish"] = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["conditionType"] = "VisitPlace",
                ["id"] = Ids.Make("startercond", doc.IdName, t.QuestAlias!, "visit"),
                ["index"] = 0,
                ["dynamicLocale"] = false,
                ["visibilityConditions"] = new List<object>(),
                ["parentId"] = "",
                ["globalQuestCounterId"] = "",
                // 指向客户端按坐标放下的那个触发区域
                ["target"] = ZoneEmitter.ZoneId(doc, t),
                ["value"] = 1
            }
        },
        // 章节已经在跑就失败 —— 这正是 SPT 认出「谁是启动器」的特征
        ["Fail"] = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["conditionType"] = "Quest",
                ["id"] = Ids.Make("startercond", doc.IdName, t.QuestAlias!, "fail"),
                ["index"] = 0,
                ["dynamicLocale"] = false,
                ["visibilityConditions"] = new List<object>(),
                ["parentId"] = "",
                ["globalQuestCounterId"] = "",
                ["target"] = chapter,
                ["status"] = new List<object> { 2 },   // 只认 Started —— 和原版启动器一字不差
                ["availableAfter"] = 0,
                ["isFinisher"] = false
            }
        }
    };

    /// 隐藏任务不显示，文案给个占位就够了，但键要齐，免得客户端取不到报错。
    Dictionary<string, Dictionary<string, string>> Localization(string id, DlgTrigger t)
    {
        var rows = new Dictionary<string, string>
        {
            [$"{id} name"] = $"{t.QuestAlias} 启动器",
            [$"{id} description"] = "",
            [$"{id} failMessageText"] = "",
            [$"{id} successMessageText"] = "",
            [$"{id} whileAvailableMessageText"] = "",
            [$"{id} acceptPlayerMessage"] = "",
            [$"{id} declinePlayerMessage"] = "",
            [$"{id} completePlayerMessage"] = ""
        };
        return new Dictionary<string, Dictionary<string, string>> { [doc.NativeLang] = rows };
    }

    public int Count => doc.Triggers.Count(t => t.QuestAction == "start" && t.Position != null);
}
