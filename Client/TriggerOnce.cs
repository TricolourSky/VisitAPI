using System;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Common.Http;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 对话点的「只触发一次」（`.dlg` 触发线的 `once`）。对话框关掉时，对话里还有此刻能推进任务的选项（接 / 交 / 上交）就不记，
/// 否则记进档案、这个存档以后不再出现；记过的点对话里又有能推进的步骤（门开着）时照样放出来。
/// 编译器把「从这个节点走得到的任务步骤」（任务 id → 还能推进的状态）写进区域的 onceQuests，记号是区域 once 那个档案变量。
/// ⚠️ 记的时候本局档案 + 菜单档案各写一笔，再发 /visitapi/once 让服务端存档：藏身处不撤离，不发的话重新登录记号就丢了。
static class TriggerOnce
{
    /// 我们的哪个只触发一次的对话点正开着对话（关掉时判要不要记）
    static Zone opened;

    public static void Apply(Harmony harmony)
    {
        Patch(harmony, typeof(ClosePatch), "once-only dialog points will keep showing");
    }

    /// 我们的对话点开了对话（藏身处菜单 / 局内按 F）
    public static void Opened(Zone z)
    {
        if (z == null || string.IsNullOrEmpty(z.OnceVar)) return;
        opened = z;
    }

    /// 进图 / 出图（RaidTriggers.Clear）：忘掉开着对话的那个点
    public static void Clear() => opened = null;

    /// 这个点该不该收起来：记过了，而且对话里没有能推进的步骤了
    public static bool Hidden(Zone z, GameWorld world) =>
        !string.IsNullOrEmpty(z?.OnceVar) && Used(z.OnceVar, world) && !Unresolved(z, world);

    /// 本局（或藏身处）档案 / 菜单档案里这个变量 ≥ 1。读不到当没记
    static bool Used(string variable, GameWorld world)
    {
        try
        {
            MongoID id = variable;   // ⚠️ MongoID 要用字符串隐式转换
            return world?.MainPlayer?.Profile?.ProfileVariables?.GetVariableValue(id) >= 1
                || Shared.MenuVariables()?.GetVariableValue(id) >= 1;
        }
        catch { return false; }
    }

    /// 对话里还有没做完的步骤吗：门开着，而且对话里还有一个任务步骤正处在能推进的状态
    static bool Unresolved(Zone z, GameWorld world)
    {
        if (z.HasQuestGate && !RaidTriggers.GatesOpen(z, world)) return false;
        foreach (var (quest, statuses) in z.OnceQuests)
        {
            var status = QuestStatus(world, quest);
            if (status == null) continue;
            foreach (var s in statuses)
                if (string.Equals(s, status, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// 档案里这条任务的状态名（Started / AvailableForFinish…）；没有这条任务回 null
    static string QuestStatus(GameWorld world, string questId)
    {
        var quests = world?.MainPlayer?.Profile?.QuestsData;
        if (quests == null) return null;
        foreach (var q in quests)
            if (q != null && q.Id == questId) return q.Status.ToString();
        return null;
    }

    static void Closed()
    {
        var z = opened;
        opened = null;
        if (z == null) return;
        GameWorld world = null;
        try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
        if (Unresolved(z, world))
        {
            Plugin.L.LogInfo($"VisitAPI: dialog point {z.Id}: the conversation still has a quest step to take, once not recorded.");
            return;
        }
        Mark(z, world);
    }

    static void Mark(Zone z, GameWorld world)
    {
        MongoID id = z.OnceVar;
        foreach (var store in new[] { world?.MainPlayer?.Profile?.ProfileVariables, Shared.MenuVariables() })
        {
            try { store?.SetVariableValue(id, 1); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: dialog point {z.Id}: could not remember it as used locally: {e.GetBaseException().Message}"); }
        }
        var body = "{\"variable\":\"" + z.OnceVar + "\"}";
        Task.Run(() =>
        {
            try
            {
                // 服务端按白名单拒了也要留日志，不然记号丢了查不出来
                var refused = Refusal(RequestHandler.PostJson("/visitapi/once", body));
                if (refused != null) Plugin.L.LogWarning($"VisitAPI: dialog point {z.Id}: the server refused the once mark {z.OnceVar}: {refused}");
            }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: dialog point {z.Id}: the server did not get the once mark: {e.GetBaseException().Message}"); }
        });
        Plugin.L.LogInfo($"VisitAPI: dialog point {z.Id}: used once, it won't show again on this profile.");
    }

    /// 解析服务端 /visitapi/once、/visitapi/questvar 的回包（SPT 外面包一层 data）：ok == false 时回 error（没写回 "rejected"）；
    /// 收下了 / 读不懂回 null（读不懂不当成被拒）。TriggerQuest 也用。
    internal static string Refusal(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.False) return null;
            return root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : "rejected";
        }
        catch { return null; }
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ClosePatch
    {
        static void Postfix()
        {
            try { Closed(); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: once-only dialog point check after the dialogue failed: " + e.GetBaseException().Message); }
        }
    }
}
