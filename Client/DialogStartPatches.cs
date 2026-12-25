using System;
using EFT;
using EFT.Dialogs;
using EFT.Interactive;
using HarmonyLib;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 局内对话点从「它要去的节点」开始，而不是从对话的 0 号开始：玩家对着我们的对话点开对话时记下区域 id，组装第一屏时替原生带上起点。
/// ⚠️ 原生按 F 之后 RaidDialogEntryPoint.StartDialogOffline → … → AssembleDialog(上下文, 对话 id, 起点) 整条链不带起点（空 = 从 0 号开始）；
/// 一份 .dlg 编成一组对话、多个对话点共用：起点表是编译器登记在 StartPoints 里的「区域 id → 节点」，原生 AssembleDialog 自己按它设状态号。
static class DialogStartPatches
{
    /// 玩家刚对着哪个（我们的）对话点开了对话：区域 id
    static string pending;
    static float pendingAt;
    /// 记下之后多久内有效。开对话是排队打开界面，正常一两帧就到；放宽一点，过期作废，免得误用到后面别的对话
    const float PendingTimeout = 10f;

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(ShowScreenPatch));
        Try(harmony, typeof(AssemblePatch));
    }

    /// 接下来要开的对话从这个对话点的节点开始（藏身处对话点自己开对话前调，见 RaidTriggers）。
    public static void Expect(string zoneId)
    {
        pending = zoneId;
        pendingAt = Time.unscaledTime;
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "in-raid dialog points will all open at the first node");

    /// 对话结束：没用掉的作废。
    public static void Clear() => pending = null;

    /// 这个对话点写的是 `-> @start`（打开入口）
    static bool OpensEntry(string point) =>
        ZoneSource.All().Exists(z => z.Id == point && z.Node == "@start");

    /// 这份对话的起点表（编译器的 StartPoints）里有没有这个对话点。模板拿不到当「有」
    static bool HasStartPoint(MongoID dialogId, string point)
    {
        try
        {
            var storage = DialogStorage.Instance;
            if (storage == null || !storage.TryGetTemplate(dialogId, out var template) || template?.StartPoints == null) return true;
            MongoID id = point;
            return template.StartPoints.ContainsKey(id);
        }
        catch { return true; }
    }

    [HarmonyPatch(typeof(RaidDialogEntryPoint), nameof(RaidDialogEntryPoint.ShowRaidTraderDialogScreen))]
    static class ShowScreenPatch
    {
        static void Prefix(RaidDialogEntryPoint __instance, RaidDialogEntryPoint entryPoint)
        {
            try
            {
                Room.Opened();
                var id = (entryPoint ?? __instance)?._pointId;
                if (!RaidTriggers.IsDialogPoint(id)) return;   // 原生的对话点不管
                pending = id;
                pendingAt = Time.unscaledTime;
                TriggerOnce.Opened(RaidTriggers.DialogPointZone(id));   // 只触发一次的点：对话框关掉时判要不要记
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read the dialog point being opened: " + e.GetBaseException().Message); }
        }
    }

    [HarmonyPatch(typeof(BaseTraderDialogController), nameof(BaseTraderDialogController.AssembleDialog))]
    static class AssemblePatch
    {
        static bool Prefix(IDialogContext context, MongoID dialogId, Il2CppSystem.Nullable<MongoID> startingPoint, ref BaseTraderDialog __result)
        {
            if (pending == null) return true;
            // 原生自己带了起点的（对话里的「切换对话」之类）不动，只接管开场那一下
            if (startingPoint != null && startingPoint.HasValue) return true;
            if (Time.unscaledTime - pendingAt > PendingTimeout) { pending = null; return true; }
            var point = pending;
            if (!HasStartPoint(dialogId, point))
            {
                // 这段对话的起点表里没有这个点：不是它要开的那段（原生别的组装），留着给真正那段；
                // `-> @start` 的对话点例外：编译器不登记起点 = 从入口开始，用掉，别硬塞一个表里没有的起点
                if (!OpensEntry(point)) return true;
                pending = null;
                Plugin.L.LogInfo($"VisitAPI: dialog point {point}: opens at the dialogue entry.");
                return true;
            }
            pending = null;

            try
            {
                // 再调一次原方法，这回带上起点（会再进这个前置补丁，但 pending 已清空，直接放行）。
                // ⚠️ 用 MongoID 的「字符串 → MongoID」隐式转换；new MongoID(string) 的重载含 BitPacking 类型，要多引一个程序集
                MongoID id = point;
                __result = BaseTraderDialogController.AssembleDialog(context, dialogId, new Il2CppSystem.Nullable<MongoID>(id));
                Plugin.L.LogInfo($"VisitAPI: dialog point {point}: dialogue opens at its own node.");
                return false;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"VisitAPI: dialog point {point}: could not open at its node, falling back to the first node: {e.GetBaseException().Message}");
                return true;
            }
        }
    }
}
