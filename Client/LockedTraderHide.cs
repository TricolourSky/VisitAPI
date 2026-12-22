using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using NativeTraderList = Il2CppSystem.Collections.Generic.List<EFT.Trading.Trader>;
using NativeTraders = Il2CppSystem.Collections.Generic.IEnumerable<EFT.Trading.Trader>;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 剧情商人没解锁时不出现在商人列表（原版会显示灰卡，等于提前剧透）：只管内容包任务解锁的非原版商人，原版商人照旧灰卡。
/// 商人表来自服务端 /visitapi/traders（服务端 HiddenTraders 算）；解锁奖励会当场同步，下次打开商人页就有。
/// ⚠️ 过滤放在屏幕 Show 之前改 controller.TradersList，不要去补 TraderScreenController 的构造函数：IL2CPP 上补构造函数，包装层可能重新分配原生对象，原来那个对象晾着（构造函数没跑、字段全空）。
static class LockedTraderHide
{
    static readonly ServerTable<HashSet<string>> table = new("/visitapi/traders", "locked story traders stay visible", Parse,
        () => new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = PackTraders().Count; Plugin.L.LogInfo($"VisitAPI: {n} story trader(s) known."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: trader list prefetch failed: " + e.GetBaseException().Message); }
    });

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(TraderScreenPatch));
        Try(harmony, typeof(MerchantsListPatch));
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "locked story traders will show as grey cards");

    /// 解锁前要藏的剧情商人；还没取到时是空的（取法见 ServerTable）
    static HashSet<string> PackTraders() => table.Get();

    /// 读服务端回的商人表：读不动读到多少算多少
    static HashSet<string> Parse(string json)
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
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: could not read /visitapi/traders, locked story traders stay visible this session: " + e.GetBaseException().Message);
        }
        return ids;
    }

    static bool Hidden(Trader trader)
    {
        try { return trader?.Info != null && !trader.Info.Available && PackTraders().Contains(trader.Id); }
        catch { return false; }
    }

    /// 滤掉没解锁的剧情商人。⚠️ 全被滤掉时原样放行：只开一家商人的那条路列表里只有它自己，空列表会让原生取第一家时出错。
    static NativeTraders Filter(NativeTraders list)
    {
        if (list == null) return null;
        var all = new NativeTraderList(list);
        var kept = new NativeTraderList();
        for (var i = 0; i < all.Count; i++)
            if (!Hidden(all[i])) kept.Add(all[i]);
        if (kept.Count == 0 || kept.Count == all.Count) return list;
        Plugin.L.LogInfo($"VisitAPI: {all.Count - kept.Count} locked story trader(s) hidden from the trader list.");
        return kept.Cast<NativeTraders>();
    }

    [HarmonyPatch(typeof(TraderScreensGroup), nameof(TraderScreensGroup.Show))]
    static class TraderScreenPatch
    {
        static void Prefix(TraderScreensGroup.TraderScreenController controller)
        {
            try { if (controller != null) controller.TradersList = Filter(controller.TradersList); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not filter the trader list: " + e.GetBaseException().Message); }
        }
    }

    [HarmonyPatch(typeof(MerchantsList), nameof(MerchantsList.Show))]
    static class MerchantsListPatch
    {
        static void Prefix(ref NativeTraders tradersList)
        {
            try { tradersList = Filter(tradersList); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not filter the merchants list: " + e.GetBaseException().Message); }
        }
    }
}
