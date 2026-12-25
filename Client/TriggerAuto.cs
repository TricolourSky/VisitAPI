using System;
using System.Collections.Generic;
using EFT;
using EFT.Interactive;
using EFT.UI;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace VisitAPI.Client;

/// 走到就自动弹对话（`.dlg` 的对话点写了 `auto` 或 `enter N`）：`auto` 走进半径就弹（战局量镜头到坐标的距离、不看朝向），不出按 F 提示；`enter N` 开打 N 秒后不看人在哪就弹（门晚开就门开那一刻弹），藏身处从界面能操作那一刻起数。
/// 门（`if`）不开不弹；一局只弹一次（藏身处 = 一次进藏身处），Esc 关掉这一局也不再弹，开失败不重试；屏幕被占着时先等（见 Busy）。藏身处的任务动作写了 auto / enter N 也走这里的到点判断（做的是 TriggerQuest）。
/// 战局里开对话走原生 RaidDialogEntryPoint（OpenRaid），「从这个点的节点开始」和 once 都走现成的；藏身处直接调点菜单那一下（RaidTriggers 的 Fire）。
static class TriggerAuto
{
    /// 开过一次对话后多久（秒）内不再弹别的点：对话屏要过一两帧才算开着，两个自动点挨在一起时别一起开
    const float OpenGap = 3f;

    /// 这一局（这次进藏身处）已经弹过的点（区域 id），RaidTriggers.Clear 进图 / 出图时清
    static readonly HashSet<string> Fired = new();
    static float lastOpenAt = -OpenGap;

    public static void Clear() => Fired.Clear();

    /// 战局：这个点现在该弹了吗（distance = 镜头到坐标，reach = 半径）。触发区开始算数（RaidTriggers.ZonesLive）才判
    public static bool RaidDue(Zone z, float distance, float reach) =>
        distance <= reach && RaidTriggers.ZonesLive && !Fired.Contains(z.Id) && !Busy(inRaid: true) && !Room.Occupied(z.Id);

    /// 藏身处：这个点现在该弹了吗（near = 菜单该出这个选项的那个判断；`enter N` 的点传 EnterReady）
    public static bool HideoutDue(Zone z, bool near) =>
        near && !Fired.Contains(z.Id) && !Busy(inRaid: false);

    /// `enter N` 的点：起点（开打 / 进藏身处）以后过了 N 秒（还没到起点时 SecondsInControl 是 -1，永远不到）
    public static bool EnterReady(Zone z) => RaidTriggers.SecondsInControl >= z.EnterSeconds;

    /// 战局：`enter N` 的对话点到点了吗。不看距离、不看朝向，门由调用方判；普通地图从开打起数，不等出生补检
    public static bool EnterDue(Zone z) =>
        EnterReady(z) && !Fired.Contains(z.Id) && !Busy(inRaid: true) && !Room.Occupied(z.Id);

    /// 战局：替玩家按那一下 F（执行入口的 _InteractionStates_b__9_0()，里面就是 StartDialog()）。先记「弹过了」，开失败也不重试。
    /// ⚠️ 按之前要先调原生 InteractionStates(玩家的 GamePlayerOwner)：它顺手记下「谁在操作」（_gamePlayerOwner），开对话要用；
    /// 自动点准星从没对上过、原生不会替我们调它，不调的话按下去不报错、对话也不开。建出的菜单不挂到玩家身上，屏幕上不出提示。
    public static void OpenRaid(Zone z, RaidDialogEntryPoint ep, Player player, float distance)
    {
        Fired.Add(z.Id);
        Room.WatchOpen(() => Fired.Remove(z.Id));   // 联机：被队友抢先占了这个点就过一会再弹
        lastOpenAt = Time.unscaledTime;
        try
        {
            var owner = player?.gameObject.GetComponent(Il2CppType.Of<GamePlayerOwner>())?.TryCast<GamePlayerOwner>();
            if (owner == null)
            {
                Plugin.L.LogWarning($"VisitAPI: auto dialog point {z.Id}: the player's GamePlayerOwner was not found, dialogue not opened.");
                return;
            }
            ep.InteractionStates(owner);
            ep._InteractionStates_b__9_0();
            var why = z.EnterTimed ? $"{z.EnterSeconds:0.#}s {RaidTriggers.ClockText}, wherever the player is" : $"player walked in ({distance:0.0} m)";
            Plugin.L.LogInfo($"VisitAPI: auto dialog point {z.Id}: {why}, opening the dialogue without F.");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: auto dialog point {z.Id}: opening the dialogue failed, it won't retry this raid: {e.GetBaseException().Message}");
        }
    }

    /// 藏身处：记「弹过了」；开对话 / 做任务动作由 RaidTriggers 调点菜单那一下
    public static void MarkHideout(Zone z)
    {
        Fired.Add(z.Id);
        lastOpenAt = Time.unscaledTime;
        var when = z.EnterTimed ? $"{z.EnterSeconds:0.#}s {RaidTriggers.ClockText}, wherever the player is" : "player is at the spot";
        var what = z.HasQuestAction ? $"doing its quest action ({z.QuestAction})" : "opening the dialogue";
        Plugin.L.LogInfo($"VisitAPI: auto {(z.HasQuestAction ? "quest" : "dialog")} point {z.Id}: {when}, {what} without the menu.");
    }

    /// 战局 NPC 自动开口（RaidNpcs 的 auto）用：屏幕现在能不能开对话（同对话点的判断）
    internal static bool ScreenBusy(bool inRaid) => Busy(inRaid);

    /// 战局 NPC 自动开口刚开过一次对话：这几秒里对话点别再弹
    internal static void MarkOpened() => lastOpenAt = Time.unscaledTime;

    /// 有别的东西占着屏幕：访问载入屏、刚开过对话、旁白框、战局 NPC 对话、对话框；战局里不是正常战斗界面；藏身处里藏身处界面没开着
    static bool Busy(bool inRaid)
    {
        // ⚠️ 载入屏在等 3D 场景 / 开对话时还没有对话屏，不看它的话两段对话会一起开，房间被另一块屏的 Close 卸掉
        if (VisitLoading.Busy) return true;
        if (Time.unscaledTime - lastOpenAt < OpenGap) return true;
        if (NarrationBox.Active || NpcTalk.Active || DialogEndFallback.ScreenOpen) return true;
        // ⚠️ 回主菜单后藏身处世界还挂在后台，不看屏幕的话藏身处的自动点会在主菜单上弹
        if (!inRaid) return !MenuScreen.HideoutShowing;
        try
        {
            var battle = MonoBehaviourSingleton<CommonUI>.Instance?.EftBattleUIScreen;
            return battle != null && !battle.gameObject.activeInHierarchy;
        }
        catch { return true; }
    }
}
