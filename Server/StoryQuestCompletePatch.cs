using System;
using System.Collections.Generic;
using System.Reflection;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;

namespace VisitAPI.Server;

/// 挂在 QuestController.CompleteStoryQuest（/client/quest/complete）前后。
/// 后面：这次回包（AutoStartQuestsResponse）里已经告诉过客户端的自动开始任务，从会话共享的物品操作输出里撤掉 ——
/// SPT 也往那份输出里放、没人清，下一次物品操作会再发一遍，章节就再弹一次「剧情已开始」。别的新任务原样留着。
/// 前面：已经完成的章节任务又来交一次，不再发一遍奖励（SPT 只对章节本身这么拦，见 QuestHelper.CompleteQuest 开头）。
/// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，见 StoryState.HookPatches。
public static class StoryQuestCompletePatch
{
    public static MethodBase Target() =>
        typeof(QuestController).GetMethod(nameof(QuestController.CompleteStoryQuest), BindingFlags.Instance | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(QuestController), nameof(QuestController.CompleteStoryQuest));

    /// 收局时服务端替玩家交过（StuckTasks），迟到的那次才到：照 SPT「没有新任务」的样子回。出错就照常处理
    public static bool Prefix(MongoId sessionId, CompleteStoryQuestRequest request, ref AutoStartQuestsResponse __result)
    {
        try
        {
            if (request == null || StuckTasks.Current?.AlreadyDone(sessionId, request.QuestId) != true) return true;
            __result = new AutoStartQuestsResponse { Templates = new List<Quest>(), DeletedQuestItems = new List<MongoId>() };
            return false;
        }
        catch { return true; }
    }

    public static void Postfix(MongoId sessionId, AutoStartQuestsResponse __result)
    {
        // DropEchoedAutoStarts 自己会记异常；这里再兜一层，不能让任务完成本身失败
        try { StoryState.Current?.DropEchoedAutoStarts(sessionId, __result); }
        catch { }
    }
}
