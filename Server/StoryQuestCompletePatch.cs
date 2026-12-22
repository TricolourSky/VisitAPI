using System;
using System.Reflection;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Quests;

namespace VisitAPI.Server;

/// 挂在 QuestController.CompleteStoryQuest（/client/quest/complete）后面：这次回包（AutoStartQuestsResponse）里已经告诉过客户端的自动开始任务，
/// 从会话共享的物品操作输出里撤掉 —— SPT 也往那份输出里放、没人清，下一次物品操作会再发一遍，章节就再弹一次「剧情已开始」。别的新任务原样留着。
/// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，见 StoryState.HookPatches。
public static class StoryQuestCompletePatch
{
    public static MethodBase Target() =>
        typeof(QuestController).GetMethod(nameof(QuestController.CompleteStoryQuest), BindingFlags.Instance | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(QuestController), nameof(QuestController.CompleteStoryQuest));

    public static void Postfix(MongoId sessionId, AutoStartQuestsResponse __result)
    {
        // DropEchoedAutoStarts 自己会记异常；这里再兜一层，不能让任务完成本身失败
        try { StoryState.Current?.DropEchoedAutoStarts(sessionId, __result); }
        catch { }
    }
}
