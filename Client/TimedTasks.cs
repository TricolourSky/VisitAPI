using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ChatShared;
using Comfort.Common;
using EFT;
using EFT.Hideout;
using EFT.Quests;
using HarmonyLib;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 到点自动开始「定时」章节任务（可接前置写了 availableAfter 的任务，比如前一步完成 60 秒后开始的那种），由客户端替玩家接（原生 AcceptQuest）。
/// ⚠️ 必须客户端来做：服务端把定时任务按状态 9（AvailableAfter）写进档案，客户端到点翻成「可开始」后两边都没人再推一步（GetClientQuests 把状态 > 1 的任务原样回报，CompleteStoryQuest 只自动开始没有时限的后续任务）；服务端 AcceptQuest 对已有记录走 ResetQuestState，客户端照常套用回复。
/// 只管内容包里的章节任务（MainQuest，任务表来自 /visitapi/quests），「可开始」且章节已开门、前置都满足、计时已过才接；一条在途的不重复发，被拒的 60 秒后再试。大厅 / 藏身处用主菜单那份任务控制器，战局里用本机玩家那份。
/// ⚠️ 开着聊天邀请的不接（见 WaitForInvite）：任务留在「可接」，原生在聊天里寄邀请信，玩家从邀请进对话接。
static class TimedTasks
{
    /// 扫一遍到点任务的间隔（秒）
    const float Interval = 2f;
    /// 被拒 / 超时后多少秒再试
    const float RetryAfter = 60f;
    /// 接任务请求多少秒没回应就放掉
    const float AcceptTimeout = 60f;

    static float next;
    /// 大厅那份任务控制器。主菜单建好后交给 HideoutRepresentation.SetupControllers，进战局时被 Dispose
    static QuestControllerClientBackend lobby;
    /// 大厅 / 藏身处那份任务控制器（藏身处的任务动作也用它）；进战局后是 null
    internal static QuestControllerClientBackend Lobby => lobby;

    sealed class Pending
    {
        public Quest Quest;
        public Il2CppSystem.Threading.Tasks.Task Task;
        public float Since;
    }

    static readonly Dictionary<string, Pending> inFlight = new();
    static readonly Dictionary<string, float> retryAt = new();
    /// 到点了、留给聊天邀请的任务（日志只说一次）；已经让主菜单补生成过邀请的任务（每条只补一次）
    static readonly HashSet<string> waiting = new(), nudged = new();
    /// 内容包里的任务 id（GET /visitapi/quests，取法见 ServerTable）：只替这些接
    static readonly ServerTable<HashSet<string>> packQuests = new("/visitapi/quests", "timed chapter tasks are not started on their own", ReadIds,
        () => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    /// 内容包里的任务 id（动态地图标点也用，见 DynamicMapsLink）
    internal static IEnumerable<string> PackQuests => packQuests.Get();

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(SetupPatch));
        Try(harmony, typeof(DisposePatch));
    }

    /// 开游戏时在后台先取一次包里的任务表（成功不打日志），到点判的时候不用在主线程等网络
    public static void Prefetch() => Task.Run(() =>
    {
        try { packQuests.Get(); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: pack quest list prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 读服务端回的任务 id 数组；读不动读到多少算多少
    static HashSet<string> ReadIds(string json)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) return ids;
            foreach (var id in root.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String) ids.Add(id.GetString());
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/quests, timed chapter tasks are not started on their own this session: " + e.GetBaseException().Message); }
        return ids;
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "timed chapter tasks may not start on their own");

    [HarmonyPatch(typeof(HideoutRepresentation), nameof(HideoutRepresentation.SetupControllers))]
    static class SetupPatch
    {
        static void Postfix(QuestControllerClientBackend questController)
        {
            lobby = questController;
            inFlight.Clear();
        }
    }

    [HarmonyPatch(typeof(QuestControllerClient), nameof(QuestControllerClient.Dispose))]
    static class DisposePatch
    {
        static void Postfix(QuestControllerClient __instance)
        {
            try
            {
                if (lobby != null && __instance != null && __instance.Pointer == lobby.Pointer) lobby = null;
            }
            catch { lobby = null; }
            inFlight.Clear();
        }
    }

    /// 每帧调（自己限到 2 秒一次）。inRaid 是 RaidWatcher 判定的「在战局里」。
    public static void Tick(bool inRaid)
    {
        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + Interval;

        try { Settle(); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: timed task bookkeeping failed: " + e.GetBaseException().Message); }

        var qc = Resolve(inRaid);
        var book = qc?.Quests;
        if (book == null) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var due = new List<Quest>();
        try
        {
            foreach (var quest in book)
            {
                if (quest == null || quest.QuestStatus != EQuestStatus.AvailableForStart) continue;
                var id = quest.Id;
                if (string.IsNullOrEmpty(id) || inFlight.ContainsKey(id)) continue;
                if (retryAt.TryGetValue(id, out var at) && Time.unscaledTime < at) continue;
                if (!IsDue(book, quest, now)) continue;
                if (InvitesInChat(quest)) WaitForInvite(quest, inRaid);
                else due.Add(quest);
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: scanning for due timed tasks failed: " + e.GetBaseException().Message);
            return;
        }

        foreach (var quest in due) Start(qc, quest);
    }

    static QuestControllerClientBackend Resolve(bool inRaid)
    {
        if (!inRaid) return lobby;
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            // 藏身处里用大厅那份（同 TriggerQuest.Resolve）：藏身处玩家身上那份是 LocalGame 副本
            if (lobby != null && (world?.LocationId ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0) return lobby;
            // ⚠️ 战局里只在真正开打之后动手：撤离收尾、结算页那会儿控制器在半拆状态
            if (!Singleton<AbstractGame>.Instantiated || Singleton<AbstractGame>.Instance.Status != GameStatus.Started) return null;
            return world?.MainPlayer?.QuestController?.TryCast<QuestControllerClientBackend>();
        }
        catch { return null; }
    }

    /// 内容包里的章节任务、可开始、章节已开门、可接前置里有带 availableAfter 的任务条件且全部满足、计时已过。
    static bool IsDue(QuestBook book, Quest quest, long now)
    {
        if (quest.QuestStatus != EQuestStatus.AvailableForStart) return false;
        var main = quest.TryCast<MainQuest>();
        if (main == null) return false;                       // 章节本身（QuestChapter）和普通任务不动
        var template = quest.Template;
        if (template == null) return false;
        // ⚠️ 只管内容包里的任务（挂在原版商人名下的也算）：原版剧情里有在对话中接的定时任务，替它接了会让那段对话卡死，原版的流程归 SPT 管
        if (!packQuests.Get().Contains(quest.Id)) return false;
        var chapter = main.Chapter;
        if (chapter != null && !Begun(chapter.QuestStatus)) return false;

        var conditions = template.Conditions;
        if (conditions == null) return false;
        ConditionCollection start;
        if (!conditions.TryGetValue(EQuestStatus.AvailableForStart, out start) || start == null) return false;

        var timed = false;
        foreach (var c in start)
        {
            var cq = c?.TryCast<ConditionQuest>();
            if (cq == null) continue;
            var target = string.IsNullOrEmpty(cq.target) ? null : book.GetConditional(cq.target);
            if (target == null) return false;                 // 前置还不在任务书里
            if (!StatusMatches(cq.statuses, target.QuestStatus)) return false;
            if (cq.availableAfter <= 0) continue;
            timed = true;
            // 到点时间 = 前置进入当前状态的时间 + availableAfter（服务端写的 availableAfter 时间戳就是这个值）
            var stamps = target.StatusStartTimestamps;
            double at;
            if (stamps == null || !stamps.TryGetValue(target.QuestStatus, out at)) return false;
            if (now < at + cq.availableAfter) return false;
        }
        return timed;
    }

    /// 要求「失败」的前置，本地的 MarkedAsFailed / FailRestartable 也算失败（引擎在大厅里把服务端的 Fail 记成 MarkedAsFailed）
    static bool StatusMatches(IEnumerable<EQuestStatus> wanted, EQuestStatus status)
    {
        if (wanted == null) return true;
        var list = wanted.ToList();
        if (list.Count == 0) return true;
        if (list.Contains(status)) return true;
        return list.Contains(EQuestStatus.Fail) && status is EQuestStatus.MarkedAsFailed or EQuestStatus.FailRestartable;
    }

    static bool Begun(EQuestStatus s) =>
        s is EQuestStatus.Started or EQuestStatus.AvailableForFinish or EQuestStatus.Success;

    /// 任务模板上的聊天邀请开着（服务端已经把没选发信商人、开了「自动接」的邀请关掉了，这里只看开没开，判法同编译器 QuestKinds.HasChatInvite）
    static bool InvitesInChat(Quest quest)
    {
        try
        {
            var invite = quest.Template?.DialogInvitationMessageSettings;
            return invite != null && invite.IsEnabled && !string.IsNullOrEmpty(invite.FromTraderId);
        }
        catch { return false; }
    }

    /// 到点了、留给邀请：日志说一次；原生邀请仓库里还没有这封就让主菜单照原生重新生成一次（UpdateDialogueInvitationMessages：原生每回主菜单都调它，重复调不会多出信；到点翻成可接那一下原生会不会自己生成没核实过）。
    /// 只在大厅 / 藏身处里补（战局里等回主菜单原生自己生成），每条只补一次。
    static void WaitForInvite(Quest quest, bool inRaid)
    {
        var id = quest.Id;
        var from = quest.Template.DialogInvitationMessageSettings.FromTraderId;
        if (waiting.Add(id)) Plugin.L.LogInfo($"VisitAPI: timed task {id} ({quest.Name}) is due; it has a chat invite from {from}, so it waits for the player to answer it.");
        if (InRealRaid(inRaid) || nudged.Contains(id) || HasInvite(from, id)) return;
        var menu = VisitPatches.Menu();
        if (menu == null) return;
        nudged.Add(id);
        try
        {
            menu.UpdateDialogueInvitationMessages();
            Plugin.L.LogInfo($"VisitAPI: timed task {id}: its invite was not built yet, asked the main menu to build the invites again (now {(HasInvite(from, id) ? "there" : "still missing")}).");
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: timed task {id}: could not rebuild the invites: {e.GetBaseException().Message}"); }
    }

    /// 真在战局里：⚠️ RaidWatcher 的 inRaid 在藏身处世界里（含回主菜单后挂在后台时）也是真，所以要排除藏身处世界。判不出来当在战局（不补）
    static bool InRealRaid(bool inRaid)
    {
        if (!inRaid) return false;
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            return (world?.LocationId ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) < 0;
        }
        catch { return true; }
    }

    /// 原生邀请仓库里有没有这个商人为这条任务寄的邀请
    static bool HasInvite(string trader, string questId)
    {
        try
        {
            var list = DialogInvitationMessagesStorage.Instance?.GetMessagesDataBySenderId(trader);
            if (list == null) return false;
            foreach (var data in list)
                if (data != null && data.QuestId == questId) return true;
            return false;
        }
        catch { return false; }
    }

    static void Start(QuestControllerClientBackend qc, Quest quest)
    {
        var id = quest.Id;
        try
        {
            var task = qc.AcceptQuest(quest, false);
            inFlight[id] = new Pending { Quest = quest, Task = task, Since = Time.unscaledTime };
            Plugin.L.LogInfo($"VisitAPI: timed task {id} ({quest.Name}) is due, starting it.");
        }
        catch (Exception e)
        {
            retryAt[id] = Time.unscaledTime + RetryAfter;
            Plugin.L.LogWarning($"VisitAPI: timed task {id}: could not start it ({e.GetBaseException().Message}), retrying in {RetryAfter:0} s.");
        }
    }

    /// 在途的接任务请求：完成了看结果，超时的放掉
    static void Settle()
    {
        if (inFlight.Count == 0) return;
        foreach (var (id, p) in inFlight.ToList())
        {
            var done = p.Task == null || p.Task.IsCompleted;
            if (!done)
            {
                if (Time.unscaledTime - p.Since < AcceptTimeout) continue;
                inFlight.Remove(id);
                retryAt[id] = Time.unscaledTime + RetryAfter;
                Plugin.L.LogWarning($"VisitAPI: timed task {id}: no answer after {AcceptTimeout:0} s, will retry (a late answer still takes effect).");
                continue;
            }

            inFlight.Remove(id);
            string error = null;
            try
            {
                if (p.Task != null && p.Task.IsFaulted) error = p.Task.Exception?.GetBaseException()?.Message ?? "faulted";
                else if (p.Quest.QuestStatus == EQuestStatus.AvailableForStart) error = "the quest is still available for start";
            }
            catch (Exception e) { error = e.GetBaseException().Message; }

            if (error == null)
            {
                Plugin.L.LogInfo($"VisitAPI: timed task {id} started (now {p.Quest.QuestStatus}).");
                retryAt.Remove(id);
            }
            else
            {
                retryAt[id] = Time.unscaledTime + RetryAfter;
                Plugin.L.LogWarning($"VisitAPI: timed task {id}: start rejected ({error}), retrying in {RetryAfter:0} s.");
            }
        }
    }
}
