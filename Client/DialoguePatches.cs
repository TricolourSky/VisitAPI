using System;
using EFT.Dialogs;
using EFT.UI;
using HarmonyLib;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 对话背景和旁白框的钩子（4 个补丁：Redraw 时画背景 / 旁白框，StopDialog / StartDialog / 对话屏 Close 时收掉）。背景为什么要插件自己画见 DialogueBackdrop。
/// ⚠️ 要钩 TraderDialogWindow.Redraw，不能钩 ClientDialogController.ExecuteLine：后者在玩家点继续 / 选选项时执行，
/// 那时屏幕上显示的已经是下一句，背景会晚一句；Redraw 才是「这一句出现在屏幕上」的时刻。
static class DialoguePatches
{
    static bool warned;

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(RedrawPatch));
        Try(harmony, typeof(StopDialogPatch));
        Try(harmony, typeof(StartDialogPatch));
        Try(harmony, typeof(ScreenClosePatch));
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "dialogue backgrounds will not show");

    /// 收掉背景和旁白框（各自兜住，一样出错不耽误另一样）
    static void HidePresentation()
    {
        try { DialogueBackdrop.Hide(); } catch { }
        try { NarrationBox.Hide(); } catch { }
    }

    [HarmonyPatch(typeof(TraderDialogWindow), nameof(TraderDialogWindow.Redraw))]
    static class RedrawPatch
    {
        static void Postfix(TraderDialogWindow __instance, BaseTraderDialog dialog)
        {
            try { DialogueBackdrop.OnRedraw(__instance, dialog); }
            catch (Exception e)
            {
                // 背景出错绝不能把对话本身弄坏 —— 只报一次，然后安静
                if (!warned) { Plugin.L.LogWarning("VisitAPI: dialogue background failed: " + e); warned = true; }
            }
            // 旁白框自己兜底：出错就退回原生显示，不会把对话框藏着不还
            NarrationBox.OnRedraw(__instance, dialog);
        }
    }

    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.StopDialog))]
    static class StopDialogPatch
    {
        static void Postfix()
        {
            HidePresentation();
            DialogStartPatches.Clear();
        }
    }

    /// 新对话开始前把上一段留下的背景 / 旁白框清干净：对话结束走的不一定是 StopDialog（切到商店那条路就不走），
    /// 背景层会留到下一次访问。⚠️ 只清画面，不能动 DialogStartPatches 记下的起点，那是给这段对话第一屏用的。
    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.StartDialog))]
    static class StartDialogPatch
    {
        static void Prefix() => HidePresentation();
    }

    /// 对话界面关掉（含切去商店 / 任务页那条路）：背景层跟着收，别留一层黑的盖在后面的界面上。
    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ScreenClosePatch
    {
        static void Postfix() => HidePresentation();
    }
}
