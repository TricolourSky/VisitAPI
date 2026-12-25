using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Commerce;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 章节任务「目标都做完了、却没变成已完成」的兜底：收局合并档案后、开服时各过一遍，替玩家交掉，后面的任务才会接着开。
/// 怎么会卡：章节任务是「完成即交」，靠客户端自己发 /client/quest/complete。撤离那一刻才做完的任务（「活着离开」这类），联机时这一下可能没发出来，
/// 也可能发了、服务端也收了，随后又被客户端交回来的旧档案盖掉。SPT 收局只替隐藏任务补交（CompleteQuestsFinishedInRaid），显示的任务就停在「可交」；
/// SPT 开下一条章节任务只认「上一条已完成」，整章从此不动（12/25/26 联机玩家：第一章前四条全打勾，第五条一直不来）。
/// 只管内容包章节里「完成即交」的任务：先做目标、再回来对话交的（DialogueFinishPatcher.HandIn）本来就该停在可交；原版章节不碰。
[Injectable]
public class StuckTasks(ISptLogger<StuckTasks> log, TemplateTable templates, SaveServer saves, EventOutputHolder outputs,
    QuestHelper questHelper, RewardHelper rewards, MainStoryChapterHelper chapterRules, TimeUtil time)
{
    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取。
    internal static StuckTasks? Current;

    readonly HashSet<MongoId> ours = new();
    readonly List<MongoId> chapters = new();

    /// 开服时调一次：内容包的全部任务、其中哪几条是章节
    public void Init(IEnumerable<MongoId> injected, IEnumerable<MongoId> chapterIds)
    {
        ours.Clear();
        ours.UnionWith(injected);
        chapters.Clear();
        chapters.AddRange(chapterIds);
        Current = this;
    }

    /// 开服时把已有存档过一遍（早先已经卡住的，下次登录就通了），改了哪份存哪份；一份档坏了只跳这一份。
    /// ⚠️ 要排在 QuestFailPatcher 后面：它补完失败条件，CannotFail 才认得出哪些任务本来就会失败
    public async Task HandInAllSaved(CancellationToken cancellationToken)
    {
        foreach (var (id, profile) in saves.GetProfiles())
        {
            try
            {
                if (HandIn(id, profile, null) == 0) continue;
                StoryState.Current?.Reconcile(profile.CharacterData?.PmcData);
                await saves.SaveProfileAsync(id, cancellationToken);
            }
            catch (Exception e)
            {
                log.Error($"[VisitAPI] 存档 {id} 开服补交任务失败，这一份跳过 / Handing in finished quests at startup failed for profile {id}; this one is skipped: {e}");
            }
        }
    }

    /// 收局合并档案之后调（PostRaidPatch）；done = 合并之前就已经完成的任务（Finished）。出错只记日志，不能弄坏收局
    internal void AfterRaid(MongoId sessionId, SptProfile? profile, IReadOnlySet<MongoId>? done)
    {
        try { HandIn(sessionId, profile, done); }
        catch (Exception e) { log.Error($"[VisitAPI] 收局后补交任务失败，剧情可能停在这一条 / Handing in finished quests after the raid failed; the story may stay on this quest: {e}"); }
    }

    /// 这份档案里已经完成的内容包任务
    internal HashSet<MongoId> Finished(PmcData? pmc) =>
        pmc?.Quests?.Where(q => q != null && q.Status == QuestStatusEnum.Success && ours.Contains(q.QId)).Select(q => q.QId).ToHashSet() ?? new();

    /// 客户端来交一条早就完成了的章节任务：收局时已经替它交过，迟到的这次不再发一遍奖励。可以重来的任务不拦
    internal bool AlreadyDone(MongoId sessionId, MongoId questId) =>
        ours.Contains(questId) && templates.Quests.TryGetValue(questId, out var task) && !task.Restartable
        && chapters.Any(c => chapterRules.ChapterTasks(c).Contains(questId))
        && Shared.FindProfile(saves, sessionId)?.CharacterData?.PmcData?.GetQuestStatus(questId) == QuestStatusEnum.Success;

    /// 把一份档案里卡住的任务交掉，返回交了几条。按章节里的先后走一遍：交掉一条，后一条当场就开，它的目标要是也早做满了，接着就轮到它
    int HandIn(MongoId sessionId, SptProfile? profile, IReadOnlySet<MongoId>? done)
    {
        var pmc = profile?.CharacterData?.PmcData;
        if (pmc?.Quests == null || pmc.Info == null) return 0;

        var n = 0;
        foreach (var chapterId in chapters)
        {
            var tasks = chapterRules.ChapterTasks(chapterId);
            foreach (var id in tasks)
            {
                if (pmc.GetQuestStatus(chapterId) == QuestStatusEnum.Success || Failed(pmc.GetQuestStatus(chapterId))) break;     // 收了尾的章节不动
                if (!ours.Contains(id) || !templates.Quests.TryGetValue(id, out var task)) continue;
                var record = pmc.Quests.FirstOrDefault(q => q != null && q.QId == id);
                if (record == null || !Stuck(pmc, record, task, tasks)) continue;

                var was = record.Status;
                record.StatusTimers ??= new Dictionary<QuestStatusEnum, double>();      // SPT 改状态时直接往里写，空的会抛
                if (done?.Contains(id) == true) PutBack(sessionId, profile!, pmc, task);
                else questHelper.CompleteQuest(pmc, new CompleteQuestRequestData { Action = "CompleteQuest", QuestId = id, RemoveExcessItems = false }, sessionId);

                var label = Shared.QuestName(templates, id) is { } name ? $"{id}（{name}）" : id.ToString();
                if (pmc.GetQuestStatus(id) != QuestStatusEnum.Success)
                {
                    log.Error($"[VisitAPI] 任务 {label} 目标都做完了却没交掉（存档 {sessionId}，状态 {was}），替它交也没交上 / Quest {label} had all its objectives done but was never handed in (profile {sessionId}, status {was}), and handing it in didn't work either");
                    continue;
                }
                n++;
                log.Warning($"[VisitAPI] 任务 {label} 目标都做完了却没交掉（存档 {sessionId}，状态 {was}），已经替玩家交掉，后面的任务会接着开"
                    + $" / Quest {label} had all its objectives done but was never handed in (profile {sessionId}, status {was}); handed it in, so the next quests can start");
            }
        }
        // SPT 把新开的任务也放进了「下一次菜单操作的回包」；客户端马上会重新载入整份档案，不清掉的话主菜单会再弹一次任务开始（同 StoryState.DropEchoedAutoStarts）
        if (n > 0) outputs.ResetOutput(sessionId);
        return n;
    }

    /// 服务端在局里已经收过、奖励也发过的任务，收局合并时被客户端的旧状态盖了回去：改回已完成（二选一的，另一条照旧记成失败），信和物品不再寄。
    /// 经验 / 技能 / 好感 / 口袋在同一次合并里也换成了客户端那份（没算这笔奖励），把这几样补上；再让 SPT 开下一条
    void PutBack(MongoId sessionId, SptProfile profile, PmcData pmc, Quest task)
    {
        var now = time.GetTimeStamp();
        pmc.SetQuestStatus(task.Id, QuestStatusEnum.Success, now);
        foreach (var other in chapterRules.RunningAlternativesOf(task.Id, pmc)) pmc.SetQuestStatus(other.Id, QuestStatusEnum.Fail, now);
        var lost = (task.Rewards?.GetValueOrDefault("Success") ?? [])
            .Where(r => r?.Type is RewardType.Experience or RewardType.Skill or RewardType.TraderStanding or RewardType.Pockets).ToList();
        rewards.ApplyRewards(lost, "unlockedInGame", profile, pmc, task.Id, outputs.GetOutput(sessionId));
        questHelper.GetClientQuests(sessionId);
    }

    /// 这条任务是不是卡住了：客户端自己判成「可交」的直接算；还是「进行中」的、或者照数据根本不会失败却成了失败的，要目标全做满才算
    bool Stuck(PmcData pmc, QuestStatus record, Quest task, List<MongoId> chapter)
    {
        if (!task.InstantComplete) return false;
        if (record.Status == QuestStatusEnum.AvailableForFinish) return true;
        if (record.Status != QuestStatusEnum.Started && !(Failed(record.Status) && CannotFail(task, chapter))) return false;
        var goals = (task.Conditions?.AvailableForFinish ?? []).Where(c => c != null && c.IsNecessary != false).ToList();     // 可选目标不算
        return goals.Count > 0 && goals.All(c => Done(pmc, c));
    }

    static bool Failed(QuestStatusEnum s) =>
        s is QuestStatusEnum.Fail or QuestStatusEnum.FailRestartable or QuestStatusEnum.MarkedAsFailed or QuestStatusEnum.Expired;

    /// 照数据不会失败的任务：自己没有失败条件，同章也没有哪条拿它当互斥的另一条路（选了那条，SPT 会把这条记成失败）
    bool CannotFail(Quest task, List<MongoId> chapter) =>
        !(task.Conditions?.Fail ?? []).Any(c => c != null)
        && !chapter.Any(id => templates.Quests.TryGetValue(id, out var other)
            && (other.Conditions?.Fail ?? []).Any(c => c?.ConditionType == "Quest" && Shared.FirstTarget(c) == task.Id.ToString()));

    /// 一个目标在档案里做满了没有：变量看变量值，「某任务到了某状态」看那条任务，别的看进度值。
    /// 看不准的当没做满，留给客户端自己判：没有进度值可看的（藏身处、等级……）、还要再等一段时间的（availableAfter）
    bool Done(PmcData pmc, QuestCondition c)
    {
        var need = c.Value is { } v ? Convert.ToDouble(v) : 1d;
        switch (c.ConditionType)
        {
            case "Quest":
                return !(c.AvailableAfter > 0) && Target(c) is { } quest && c.Status?.Contains(pmc.GetQuestStatus(quest)) == true;
            case "GlobalVariableValue":
                if (Target(c) is not { } variable) return false;
                var have = chapterRules.GetVariableValue(pmc, variable);
                return c.CompareMethod switch
                {
                    null or "" or ">=" => have >= need,
                    ">" => have > need,
                    "==" => have == need,
                    _ => false      // < / ≤ / ≠：一开始就成立，看不出做没做过
                };
            default:
                return pmc.TaskConditionCounters?.GetValueOrDefault(c.Id)?.Value is { } count && count >= Math.Max(need, 1);
        }
    }

    /// 条件的目标 id；认不出给 null。⚠️ 别写成 `条件 ? new MongoId(s) : null`：MongoId 有「字符串 → id」的隐式转换，那个 null 会被转成空 id
    static MongoId? Target(QuestCondition c)
    {
        var s = Shared.FirstTarget(c);
        if (s == null || !MongoId.IsValidMongoId(s)) return null;
        return new MongoId(s);
    }
}
