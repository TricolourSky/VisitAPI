using System;
using EFT.Dialogs;
using EFT.Quests;
using HarmonyLib;
using UnityEngine;

namespace VisitAPI.Client;

/// 改状态类选项点完当场消失：我们商人的对话开着时任务状态一变（QuestController.OnConditionalStatusChangedEvent）就记下，等这一页不锁了，
/// 用原生显示条件（DialogMainConditionGroup.Test）把已不成立的玩家选项从清单里拿掉再 RebuildCurrentPage；拿完一个不剩的不动（空页归 DialogEndFallback），新变得该显示的不补，原版商人不碰。
/// ⚠️ 光调 RebuildCurrentPage 没用：它只把进页时那份清单重画一遍，不重判条件，所以要先改清单。
static class DialogRefresh
{
    /// 记下「要重判」的时刻；-1 = 没有
    static float dirtySince = -1f;
    const float GiveUp = 3f;
    static bool warned;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(StatusPatch)); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: patch DialogRefresh.StatusPatch failed, an option that changes a quest status stays on the page until it is re-entered: " + e.GetBaseException().Message); }
    }

    /// 每帧（RaidWatcher）：有待重判、这一页不锁了就重判一次，有拿掉的才重画
    public static void Tick()
    {
        if (dirtySince < 0f) return;
        var screen = DialogEndFallback.Current;
        if (screen == null || Time.unscaledTime - dirtySince > GiveUp) { dirtySince = -1f; return; }
        var window = screen._dialogWindow;
        var page = window?.dialogController?.CurrentDialog;
        if (page == null || page.IsBlocked) return;
        dirtySince = -1f;
        var removed = DropStale(page);
        if (removed == 0) return;
        window.RebuildCurrentPage();
        if (Plugin.Verbose.Value) Plugin.L.LogInfo($"VisitAPI: dialogue {screen._traderId}: a quest status changed, {removed} option(s) no longer apply, page redrawn.");
    }

    /// 拿掉这一页里显示条件已经不成立的玩家选项，回拿掉了几行；拿完一个玩家选项都不剩就一行都不拿（回 0）
    static int DropStale(BaseTraderDialog page)
    {
        var keep = new Il2CppSystem.Collections.Generic.List<BaseTraderDialogLine>();
        int removed = 0, players = 0;
        foreach (var line in page.Lines)
        {
            if (Stale(line)) { removed++; continue; }
            if (line != null && line.DialogSide == EDialogSide.Player) players++;
            keep.Add(line);
        }
        if (removed == 0 || players == 0) return 0;
        page._Lines_k__BackingField = keep.Cast<Il2CppSystem.Collections.Generic.IEnumerable<BaseTraderDialogLine>>();
        return removed;
    }

    /// 玩家选项、带显示条件、条件现在判出来不成立（判不了当成立，不拿）
    static bool Stale(BaseTraderDialogLine line)
    {
        if (line == null || line.DialogSide != EDialogSide.Player) return false;
        try
        {
            var text = line.TryCast<TraderDialogTextLine>();
            return text?._trigger != null && !text._trigger.Test(line.Context);
        }
        catch { return false; }
    }

    /// 任务状态变了：开着的是我们商人的对话就记下来，等 Tick 重判
    [HarmonyPatch(typeof(QuestController), nameof(QuestController.OnConditionalStatusChangedEvent))]
    static class StatusPatch
    {
        static void Postfix()
        {
            try
            {
                var screen = DialogEndFallback.Current;
                if (screen != null && dirtySince < 0f && VisitPatches.IsCustom(screen._traderId.ToString())) dirtySince = Time.unscaledTime;
            }
            catch (Exception e)
            {
                if (warned) return;
                warned = true;
                Plugin.L.LogWarning("VisitAPI: watching quest status for a dialogue redraw failed: " + e.GetBaseException().Message);
            }
        }
    }
}
