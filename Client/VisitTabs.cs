using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT.Quests;

namespace VisitAPI.Client;

/// 剧本文件头 `tab if 任务=状态`：任务在这些状态时商人页的「访问」才能点；不满足时变灰，金色访问 / 金色电话也不亮（别指向一个点不了的按钮）。
/// 数据：编译器写在 `talk\*.json` 的 `tab`，服务端合成 GET /visitapi/tabs = { "商人id": { "quest": "任务id", "status": ["Success", …] } }。没写 tab 的商人不在表里 = 照旧能点。
/// 任务书里没有这条任务 = 不满足；任务控制器拿不到 = 判不了，放行。
static class VisitTabs
{
    sealed class Rule
    {
        public string Quest;
        public readonly HashSet<string> Status = new(StringComparer.OrdinalIgnoreCase);
    }

    static readonly ServerTable<Dictionary<string, Rule>> table = new("/visitapi/tabs", "every visit button stays on", Parse,
        () => new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase));
    /// 读任务书出错的警告记过了（商人卡、访问按钮、剧情页每画一行都会问，只报一次）
    static bool warned;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} trader(s) have a visit tab rule."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: visit tab prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 这家商人的「访问」现在能不能点（没写 tab 的一律能）
    public static bool Allows(string traderId, QuestController qc)
    {
        if (string.IsNullOrEmpty(traderId) || !All().TryGetValue(traderId, out var rule)) return true;
        try
        {
            if (qc?.Quests == null) return true;
            var quest = qc.Quests.GetConditional(rule.Quest);
            return quest != null && rule.Status.Contains(quest.QuestStatus.ToString());
        }
        catch (Exception e)
        {
            if (!warned) { warned = true; Plugin.L.LogWarning($"VisitAPI: could not read the visit tab rule of {traderId}, letting it through (logged once): {e.GetBaseException().Message}"); }
            return true;
        }
    }

    /// tab 表；还没取到时是空的（取法见 ServerTable）
    static Dictionary<string, Rule> All() => table.Get();

    /// 读服务端回的 tab 表：读不动读到多少算多少
    static Dictionary<string, Rule> Parse(string json)
    {
        var map = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object) return map;
            foreach (var trader in root.EnumerateObject())
            {
                var rule = Read(trader.Value);
                if (rule != null) map[trader.Name] = rule;
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/tabs, every visit button stays on this session: " + e.GetBaseException().Message); }
        return map;
    }

    static Rule Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("quest", out var q) || q.ValueKind != JsonValueKind.String) return null;
        var rule = new Rule { Quest = q.GetString() };
        if (e.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Array)
            foreach (var s in st.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String) rule.Status.Add(s.GetString());
        return rule;
    }
}
