using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Quests;

namespace VisitAPI.Client;

/// 任务奖励「解锁对话」（`visitapi.unlockDialogue`）挡着的自定义商人：「访问」灰掉，金色电话也不亮。服务端把它翻成原生奖励 TraderDialogueUnlock，并端出 GET /visitapi/dialoguegates = { "商人id": ["点名它的任务id", …] }。
/// 没被点名 = 一直能访问；被点名 = 档案里这家的 TraderInfo.DialogAvailable 为真，或点名的任务在任务书里有一条已完成
/// （后一条让对话里刚交完的当场生效：奖励写进档案要等下一次物品操作的回包才到客户端）。
static class DialogueGates
{
    static readonly ServerTable<Dictionary<string, List<string>>> table = new("/visitapi/dialoguegates", "no trader waits for an unlock-dialogue reward", Parse,
        () => new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
    /// 读档案 / 任务书出错的警告记过了（商人卡、访问按钮、剧情页每画一行都会问，只报一次）
    static bool warned;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} trader(s) wait for an unlock-dialogue reward."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: dialogue gate prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 这家商人的对话没被挡着（能访问、能亮金色）。info / qc 拿不到的那一半当「不知道」，只看另一半
    public static bool Open(string traderId, Profile.TraderInfo info, QuestController qc)
    {
        if (string.IsNullOrEmpty(traderId) || !All().TryGetValue(traderId, out var quests) || quests.Count == 0) return true;
        try
        {
            if (info != null && info.DialogAvailable) return true;
            foreach (var q in quests)
                if (qc?.Quests?.GetConditional(q)?.QuestStatus == EQuestStatus.Success) return true;
        }
        catch (Exception e)
        {
            if (!warned) { warned = true; Plugin.L.LogWarning($"VisitAPI: could not read the dialogue gate of {traderId}, treating it as open (logged once): {e.GetBaseException().Message}"); }
            return true;
        }
        return false;
    }

    /// 菜单那份档案里这家商人的记录（剧情页按钮、聊天邀请手上只有商人 id 时用）；拿不到回 null
    internal static Profile.TraderInfo InfoOf(string traderId)
    {
        try
        {
            if (string.IsNullOrEmpty(traderId) || traderId.Length != 24 || !TarkovApplication.Exist(out var app)) return null;
            var infos = app?.Session?.Profile?.TradersInfo;
            MongoID id = traderId;   // 字符串隐式转换（见 VisitPatches.IsCustom）
            return infos != null && infos.TryGetValue(id, out var info) ? info : null;
        }
        catch { return null; }
    }

    /// 门表；还没取到时是空的（取法见 ServerTable）
    static Dictionary<string, List<string>> All() => table.Get();

    /// 读服务端回的门表：读不动读到多少算多少
    static Dictionary<string, List<string>> Parse(string json)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object) return map;
            foreach (var trader in root.EnumerateObject())
            {
                if (trader.Value.ValueKind != JsonValueKind.Array) continue;
                var list = new List<string>();
                foreach (var q in trader.Value.EnumerateArray())
                    if (q.ValueKind == JsonValueKind.String) list.Add(q.GetString());
                map[trader.Name] = list;
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: could not read /visitapi/dialoguegates, no trader waits for an unlock-dialogue reward this session: " + e.GetBaseException().Message);
        }
        return map;
    }
}
