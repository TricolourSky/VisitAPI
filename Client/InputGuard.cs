using System;
using Comfort.Common;
using EFT;
using EFT.UI;
using HarmonyLib;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 藏身处里和自定义商人对话时锁住玩家输入，镜头不跟着鼠标转；挂在对话屏的 Show / Close 上，局内对话和原生商人不碰。
/// ⚠️ 对话屏控制器写死 IgnorePlayerInput = Disabled，原生不替它关输入；要用 GamePlayerOwner.SetIgnoreInputInNPCDialog。
/// ⚠️ 不要改成在「开对话」的某个入口上锁：入口很多，从商人页返回时原生还会再 Show 一遍对话屏，只有挂屏幕的开 / 关才全覆盖。
static class InputGuard
{
    /// 屏幕刚开时可能还没激活，这段时间（秒）不查
    const float Grace = 2f;

    static bool blocked;
    static float since;
    static TraderDialogScreen live;

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(ScreenShowPatch));
        Try(harmony, typeof(ScreenClosePatch));
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "the camera will follow the mouse during hideout dialogues");

    /// 兜底：对话屏没走 Close 就没了（比如随场景卸载）也要放开，绝不能把玩家锁死。
    public static void Tick()
    {
        if (blocked && Time.unscaledTime - since > Grace && !ScreenOpen()) Release();
    }

    static bool ScreenOpen()
    {
        try { return live != null && live.isActiveAndEnabled; }
        catch { return false; }
    }

    static bool InHideout()
    {
        if (!Singleton<GameWorld>.Instantiated) return false;
        var location = Singleton<GameWorld>.Instance?.LocationId;
        return location != null && location.IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static void Block(TraderDialogScreen screen)
    {
        GamePlayerOwner.SetIgnoreInputInNPCDialog(true);
        blocked = true;
        since = Time.unscaledTime;
        live = screen;
        Plugin.L.LogInfo("VisitAPI: player input locked for the hideout dialogue.");
    }

    static void Release()
    {
        if (!blocked) return;
        blocked = false;
        live = null;
        GamePlayerOwner.SetIgnoreInputInNPCDialog(false);
        Plugin.L.LogInfo("VisitAPI: player input released after the hideout dialogue.");
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Show))]
    static class ScreenShowPatch
    {
        static void Postfix(TraderDialogScreen __instance, TraderDialogScreen.TraderDialogScreenController controller)
        {
            try { if (InHideout() && VisitPatches.IsCustom(controller?.TraderId)) Block(__instance); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not lock player input for the dialogue: " + e.GetBaseException().Message); }
        }
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ScreenClosePatch
    {
        static void Postfix()
        {
            try { Release(); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not release player input after the dialogue: " + e.GetBaseException().Message); }
        }
    }
}
