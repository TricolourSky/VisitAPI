using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 金色访问：任务的下一步在对话里、点「访问」真能走到那个选项，就点亮商人卡上的金色电话（TraderAvatar._availableDialogueIcon）；自定义商人的「访问」按钮也跟着变金（DialogStartButton._attentionObject，VisitPatches），原版商人只有电话。
/// ⚠️ 原生只在商人发了对话邀请时点亮，我们的任务不走邀请，所以打开 _traderHasDialogue 再调 UpdateDialogueStatus；TraderInfo.DialogAvailable 是 false 也不挡，也不会被原生冲掉。
/// 什么时候亮由编译器算好、服务端 /visitapi/talk 端过来：这家剧本从访问入口走得到的接 / 交 / 上交选项，任务正处在选项出现的状态；触发点后面的选项、商人没解锁、被 DialogueGates / VisitTabs 挡着（「访问」是灰的）都不亮。
/// talk 表里 `badge:false` 的条目不亮金色、但点访问走得到：金色只看没写 badge 的，剧情页「对话」按钮（ChapterTalkButton）两种都看（TraderFor）。
static class TalkBadge
{
    sealed class Option
    {
        public string Quest;
        /// false = 不亮金色、只给剧情页「对话」按钮用（没有这个键 = true）
        public bool Badge = true;
        public readonly HashSet<string> Status = new(StringComparer.OrdinalIgnoreCase);
    }

    /// 服务端的表：商人 id → 选项；商人 id 按 Ordinal 排好的清单（读表时排一次，TraderFor 用）
    sealed class Table
    {
        public readonly Dictionary<string, List<Option>> ByTrader = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Sorted = new();
    }

    static readonly ServerTable<Table> table = new("/visitapi/talk", "no gold call icons or chapter page talk buttons", Parse, () => new Table());
    static bool warned;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().ByTrader.Count; Plugin.L.LogInfo($"VisitAPI: talk badges ready for {n} trader(s)."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: talk badge prefetch failed: " + e.GetBaseException().Message); }
    });

    public static void Apply(Harmony harmony)
    {
        Patch(harmony, typeof(AvatarShowPatch), "trader cards will not show the gold call icon");
    }

    /// 这家商人现在该不该亮：剧本里点访问走得到的选项，有一条对应的任务正处在它出现的状态。
    public static bool Wanted(string traderId, QuestController qc)
    {
        if (string.IsNullOrEmpty(traderId) || qc?.Quests == null) return false;
        if (!All().ByTrader.TryGetValue(traderId, out var options)) return false;
        foreach (var o in options)
        {
            if (!o.Badge) continue;   // 不亮金色的条目只给剧情页「对话」按钮用
            var quest = qc.Quests.GetConditional(o.Quest);
            if (quest != null && o.Status.Contains(quest.QuestStatus.ToString())) return true;
        }
        return false;
    }

    /// 这家现在该不该亮金色（商人卡 / 访问按钮）：解锁了、对话没被挡着、tab 放行、下一步在对话里
    public static bool Lit(Profile.TraderInfo info, QuestController qc)
    {
        if (info == null || !info.Unlocked) return false;
        var id = info.Id;
        return DialogueGates.Open(id, info, qc) && VisitTabs.Allows(id, qc) && Wanted(id, qc);
    }

    /// 剧情页这条任务的「对话」按钮开哪家：按商人 id 排序，取第一家有这条任务「进行中 / 可交」条目的自定义商人（金色、不亮金色的都算）。
    /// 原版商人不算：那一行留给原生（原版商人走我们的路开出来的是没有 3D 房间的平面对话屏）。只看点访问走不走得到，不细看选项此刻显不显示。
    /// ⚠️ 只在主线程调（IsCustom 读 IL2CPP 的商人表）
    public static string TraderFor(string questId)
    {
        if (string.IsNullOrEmpty(questId)) return null;
        var all = All();
        foreach (var t in all.Sorted)
        {
            if (!VisitPatches.IsCustom(t)) continue;
            foreach (var o in all.ByTrader[t])
                if (o.Quest == questId && (o.Status.Contains("Started") || o.Status.Contains("AvailableForFinish"))) return t;
        }
        return null;
    }

    /// talk 表；还没取到时是空的（取法见 ServerTable）
    static Table All() => table.Get();

    /// 读服务端回的表（读不动读到多少算多少），再把商人 id 排好
    static Table Parse(string json)
    {
        var t = new Table();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind == JsonValueKind.Object)
                foreach (var trader in root.EnumerateObject())
                    if (trader.Value.ValueKind == JsonValueKind.Array) t.ByTrader[trader.Name] = Read(trader.Value);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: could not read /visitapi/talk, no gold call icons this session: " + e.GetBaseException().Message);
        }
        t.Sorted.AddRange(t.ByTrader.Keys);
        t.Sorted.Sort(StringComparer.Ordinal);
        return t;
    }

    static List<Option> Read(JsonElement array)
    {
        var list = new List<Option>();
        foreach (var e in array.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("quest", out var q) || q.ValueKind != JsonValueKind.String) continue;
            var o = new Option { Quest = q.GetString() };
            o.Badge = !(e.TryGetProperty("badge", out var b) && b.ValueKind == JsonValueKind.False);
            if (e.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Array)
                foreach (var s in st.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String) o.Status.Add(s.GetString());
            list.Add(o);
        }
        return list;
    }

    /// 商人卡（商人页顶上那排、交易中间页）的头像。原生先按对话邀请算好，这里只在该亮而没亮时打开。
    [HarmonyPatch(typeof(TraderAvatar), nameof(TraderAvatar.Show))]
    static class AvatarShowPatch
    {
        static void Postfix(TraderAvatar __instance, Profile.TraderInfo trader, QuestController questController)
        {
            try
            {
                if (trader == null || __instance._traderHasDialogue || !Lit(trader, questController)) return;
                __instance._traderHasDialogue = true;
                __instance.UpdateDialogueStatus();
            }
            catch (Exception e)
            {
                if (!warned) { Plugin.L.LogWarning("VisitAPI: could not light the gold call icon: " + e.GetBaseException().Message); warned = true; }
            }
        }
    }
}
