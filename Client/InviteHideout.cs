using System;
using System.Collections.Generic;
using ChatShared;
using Comfort.Common;
using EFT;
using EFT.Dialogs;
using UnityEngine;

namespace VisitAPI.Client;

/// 聊天邀请的「回复」（ViaRadio / ViaNotebook）进藏身处：去藏身处情报中心前的对话点替玩家开对话。由 DialogStartRouter 调 TryStart。
/// 触发条件：发信商人剧本里有个藏身处对话点挂着这封信的任务（`hideout … -> 节点 if 任务=AvailableForStart`）；没有就回 false，调用方当场开对话。
/// 流程：进藏身处 → 界面开够 Settle 秒、点放好 → 把人放到点前 1 米面朝它 → 替玩家点菜单；超时 / 失败提示「现在接不通」。
static class InviteHideout
{
    /// 等藏身处起来、那个点放好，最多这么久（秒）
    const float Wait = 90f;
    /// 同一封邀请这么久（秒）内再点就吞掉：藏身处加载慢，玩家会连点
    const float Repeat = 120f;
    /// 藏身处界面连续开着这么久（秒）才开对话，从主菜单回来时原生还要切第一人称
    const float Settle = 1f;

    static string pendingZone;
    static float until, startedAt = -Repeat;
    /// 这次等待里藏身处界面从几时起一直开着（-1 = 现在没开着）
    static float shownAt = -1f;

    /// 回复：剧本里有挂这封信任务的藏身处对话点 → 去藏身处开它，回 true；没有回 false（调用方当场开对话）
    public static bool TryStart(string trader, EDialogEntryPoint entry)
    {
        var zone = FindZone(trader, entry);
        if (zone == null) return false;
        if (pendingZone == zone.Id && Time.unscaledTime - startedAt < Repeat)
        {
            Plugin.L.LogInfo($"VisitAPI: invite reply from {trader}: already on the way to the hideout, ignoring the repeated click.");
            return true;
        }
        pendingZone = zone.Id;
        startedAt = Time.unscaledTime;
        until = startedAt + Wait;
        Plugin.L.LogInfo($"VisitAPI: invite reply from {trader}: going to the hideout, dialog point {zone.Id} ({zone.HideoutArea}).");
        shownAt = -1f;
        // 藏身处世界在、但界面没开着（人在主菜单 / 商人页，藏身处挂在后台）也要原生进一次藏身处
        if (!InHideout(out _) || !MenuScreen.HideoutShowing) OpenHideout(zone);
        return true;
    }

    /// RaidWatcher.TickEverywhere（0.25 秒）：有待办就等藏身处、那个点都好了，把人带到跟前、替他开
    public static void Tick()
    {
        if (pendingZone == null) return;
        if (Time.unscaledTime > until) { Fail($"dialog point {pendingZone} did not come up in the hideout within {Wait:0} s"); return; }
        if (!Showing(out var world)) return;
        if (!RaidTriggers.HideoutPointReady(pendingZone, world, out var position)) return;
        var zone = pendingZone;
        pendingZone = null;
        if (position.HasValue) Stand(world.MainPlayer, position.Value);
        if (RaidTriggers.FireHideoutZone(zone, world)) Plugin.L.LogInfo($"VisitAPI: invite reply: dialog point {zone} opened in the hideout.");
        else Fail($"dialog point {zone} vanished");
    }

    /// 人在藏身处、界面连续开够 Settle 秒、前面没有对话屏 / 访问载入屏。
    /// ⚠️ 不能只看「藏身处世界在」：回主菜单后藏身处世界还挂在后台，要看界面（MenuScreen.HideoutShowing）。
    static bool Showing(out GameWorld world)
    {
        if (!InHideout(out world) || !MenuScreen.HideoutShowing || DialogEndFallback.ScreenOpen || VisitLoading.Busy) { shownAt = -1f; return false; }
        if (shownAt < 0f) shownAt = Time.unscaledTime;
        return Time.unscaledTime - shownAt >= Settle;
    }

    /// 这封邀请（发信商人 + 入口）挂的任务里，有一个被藏身处对话点的门（`if 任务=AvailableForStart`）挂着的点
    static Zone FindZone(string trader, EDialogEntryPoint entry)
    {
        var quests = InvitedQuests(trader, entry);
        if (quests.Count == 0) return null;
        foreach (var z in ZoneSource.For("hideout"))
            if (z.IsHideout && z.IsDialogPoint && z.Trader == trader && z.HasQuestGate && quests.Contains(z.RequiresQuestId)
                && z.RequiresQuestStatus.Exists(s => string.Equals(s, "AvailableForStart", StringComparison.OrdinalIgnoreCase))) return z;
        return null;
    }

    /// 原生邀请库里这家商人、这个入口的邀请挂的任务 id
    static HashSet<string> InvitedQuests(string trader, EDialogEntryPoint entry)
    {
        var quests = new HashSet<string>();
        if (!DialogInvitationMessagesStorage.Instance.TraderHasDialogueWithStartMethod(trader, entry, out var list) || list == null) return quests;
        foreach (var m in list)
        {
            var q = m?._QuestId_k__BackingField;
            if (!string.IsNullOrEmpty(q)) quests.Add(q);
        }
        return quests;
    }

    static bool InHideout(out GameWorld world)
    {
        world = null;
        try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
        return world?.MainPlayer != null && (world.LocationId ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// 原生进藏身处：区域名认得出就 OpenHideoutAtAreaSync 到那块区域前，认不出 / 走不通就 OpenHideoutAtMainPointSync（主菜单「藏身处」按钮走的那条）
    static void OpenHideout(Zone zone)
    {
        var menu = TarkovApplication.Exist(out var app) ? app?._menuOperation : null;
        if (menu == null) { Fail("the main menu is not ready"); return; }
        try
        {
            if (Enum.TryParse<EAreaType>(zone.HideoutArea, true, out var area)) { menu.OpenHideoutAtAreaSync(area); return; }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: invite reply: opening the hideout at its area failed, trying the main entrance: " + e.GetBaseException().Message); }
        try { menu.OpenHideoutAtMainPointSync(); }
        catch (Exception e) { Fail("opening the hideout failed: " + e.GetBaseException().Message); }
    }

    /// 站到点前 1 米（从玩家原来那一侧，免得卡进电台后面的墙）、向下探地面（探不到按 1.45 米眼高往下减）、面朝点；传送失败就原地开
    static void Stand(Player player, Vector3 point)
    {
        try
        {
            var side = player.Transform.position - point;
            side.y = 0f;
            if (side.sqrMagnitude < 0.01f) side = Vector3.back;
            side.Normalize();
            var stand = point + side;
            if (Physics.Raycast(stand + Vector3.up * 0.5f, Vector3.down, out var hit, 4f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) stand.y = hit.point.y;
            else stand.y = point.y - 1.45f;
            player.Teleport(stand, false);
            var look = point - stand;
            player.MovementContext?.SetRotation(new Vector2(Mathf.Atan2(look.x, look.z) * Mathf.Rad2Deg, 0f));
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: invite reply: moving the player to the dialog point failed, opening it where the player stands: " + e.GetBaseException().Message); }
    }

    static void Fail(string why)
    {
        pendingZone = null;
        Plugin.L.LogWarning("VisitAPI: invite reply: " + why + ".");
        DialogStartRouter.Unreachable();
    }
}
