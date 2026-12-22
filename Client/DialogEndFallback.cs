using System;
using System.Collections.Generic;
using EFT;
using EFT.Dialogs;
using EFT.InputSystem;
using EFT.UI;
using HarmonyLib;

namespace VisitAPI.Client;

/// 对话卡死兜底：一页上的选项全被条件藏掉时，原生自己造一句「返回」（DynamicTraderDialog.GenerateFallbackLine），
/// 点了回本对话又落回同一个空页。我们自己的商人（VisitPatches.IsCustom）改成显示「（结束）」（文案键 visitapi/dialog/end，
/// 服务端 LocaleInjector 提供），点它时先给这一页解锁，再调原生 TraderDialogScreen.HandleQuitAction 关窗。原版商人的兜底照原样不动。
/// ⚠️ 不能用 Esc 关：空页上 Esc = 执行原生兜底行 = 回本对话 = 同一个空页，原地打转。
/// ⚠️ 必须在 ExecuteLine 前缀里完全不跑原生；只发 QuitAction 台词不推状态机会让原生执行链卡在半路（人物锁住、鼠标留着）。
static class DialogEndFallback
{
    const string LabelKey = "visitapi/dialog/end";
    /// 我们的对话里原生刚造的兜底行（按 IL2CPP 指针认；只记最新一句，关对话就清）
    static IntPtr fallback;
    /// 当前开着的对话屏（关对话用）
    static TraderDialogScreen live;
    /// Show 补丁挂上了（live 记得住对话屏）；没挂上时「对话屏开着」改读原生的 CommonUI.TraderDialogScreen
    static bool tracked;

    /// 有对话屏开着（不管哪个商人、在战局 / 藏身处 / 菜单哪里开的）。走到就弹的对话点要等它关了再弹（TriggerAuto）
    internal static bool ScreenOpen
    {
        get
        {
            if (!tracked) return NativeScreen() != null;
            try { return live != null && live.gameObject.activeInHierarchy; }
            catch { return false; }
        }
    }

    /// 现在开着的对话屏（没开回 null）。DialogRefresh 重画页面用
    internal static TraderDialogScreen Current
    {
        get
        {
            if (!tracked) return NativeScreen();
            return ScreenOpen ? live : null;
        }
    }

    /// 原生那块对话屏（CommonUI 上那一块），开着才回；读不到回 null。只在 Show 补丁没挂上时用
    static TraderDialogScreen NativeScreen()
    {
        try
        {
            var screen = MonoBehaviourSingleton<CommonUI>.Instance?.TraderDialogScreen;
            return screen != null && screen.gameObject.activeInHierarchy ? screen : null;
        }
        catch { return null; }
    }

    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(FallbackPatch), typeof(RowsPatch), typeof(ExecutePatch), typeof(ShowPatch), typeof(ClosePatch) })
        {
            try
            {
                harmony.PatchAll(t);
                if (t == typeof(ShowPatch)) tracked = true;
            }
            catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch {t.Name} failed, {Consequence(t)}: {e.GetBaseException().Message}"); }
        }
    }

    /// 补丁挂不上的后果（日志用）
    static string Consequence(Type patch)
    {
        if (patch == typeof(ShowPatch))
            return "a dead-end dialogue page keeps the native fallback, and the dialogue-screen-open check falls back to reading CommonUI.TraderDialogScreen";
        return "a dead-end dialogue page keeps the native fallback";
    }

    static string Label()
    {
        try { return LabelKey.Localized(); }
        catch { return "（结束）"; }
    }

    static void Warn(string what, Exception e) =>
        Shared.WarnOnce("DialogEndFallback." + what, $"dead-end fallback ({what}) failed, keeping the native behaviour: {e.GetBaseException().Message}");

    [HarmonyPatch(typeof(DynamicTraderDialog), nameof(DynamicTraderDialog.GenerateFallbackLine))]
    static class FallbackPatch
    {
        static void Postfix(DynamicTraderDialog __instance, TraderDialogTextLine __result)
        {
            try
            {
                var template = __instance?.Template;
                if (__result == null || template == null || !VisitPatches.IsCustom(template.MainTrader.ToString())) return;
                fallback = __result.Pointer;
                Plugin.L.LogInfo($"VisitAPI: dialogue {template.Id}: no option can show on this page, the native fallback becomes {Label()}.");
            }
            catch (Exception e) { Warn("generate", e); }
        }
    }

    /// 画完选项：兜底那一行换字
    [HarmonyPatch]
    static class RowsPatch
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(TraderDialogWindow), nameof(TraderDialogWindow.RenderLines));
            yield return AccessTools.Method(typeof(TraderDialogWindow), nameof(TraderDialogWindow.RenderPaginatedLines));
        }

        static void Postfix(TraderDialogWindow __instance)
        {
            try
            {
                if (fallback == IntPtr.Zero || __instance?.rowsSpawned == null) return;
                foreach (var row in __instance.rowsSpawned)
                    if (row?._dialogLine != null && row._dialogLine.Pointer == fallback && row._text != null) row._text.text = Label();
            }
            catch (Exception e) { Warn("label", e); }
        }
    }

    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.ExecuteLine))]
    static class ExecutePatch
    {
        static bool Prefix(ClientDialogController __instance, BaseTraderDialogLine line, ref Il2CppSystem.Threading.Tasks.Task __result)
        {
            try
            {
                if (fallback == IntPtr.Zero || line == null || line.Pointer != fallback) return true;
                if (!End(__instance)) return true;
                __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
                return false;
            }
            catch (Exception e) { Warn("end", e); return true; }
        }
    }

    /// 点了「（结束）」：解锁这一页，再调原生「退出对话」关窗。关不了就回 false，让原生照常执行它的「返回」
    static bool End(ClientDialogController dc)
    {
        var screen = live;
        if (screen == null || !screen.isActiveAndEnabled) return false;
        var page = dc?.CurrentDialog;
        if (page != null) page.IsBlocked = false;
        dc?.InvokeDialogBlock(false);
        fallback = IntPtr.Zero;
        quitAt = UnityEngine.Time.unscaledTime;
        screen.HandleQuitAction();
        Plugin.L.LogInfo("VisitAPI: dead-end dialogue page: the player picked the end option, dialogue closed with the native quit.");
        return true;
    }

    /// 点「（结束）」的时刻（看门狗用；没点过是负数）
    static float quitAt = -1f;
    const float QuitWatch = 2f;

    /// 看门狗（RaidWatcher 每帧调）：点了「（结束）」2 秒后对话屏还开着就记一条警告，不换别的关法。
    /// ⚠️ 不能改成直接 Close()：会绕过屏幕管理器，鼠标可能留着。
    /// 那块屏一关（ClosePatch）就算看到了：2 秒内紧接着又弹了别的对话（排队的自弹对话点）不算没关上
    public static void Tick()
    {
        if (quitAt < 0f || UnityEngine.Time.unscaledTime - quitAt < QuitWatch) return;
        quitAt = -1f;
        if (ScreenOpen) Plugin.L.LogWarning("VisitAPI: dead-end dialogue page: the dialogue is still open 2 s after the native quit.");
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Show))]
    static class ShowPatch
    {
        static void Postfix(TraderDialogScreen __instance) => live = __instance;
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ClosePatch
    {
        static void Postfix()
        {
            live = null;
            fallback = IntPtr.Zero;
            quitAt = -1f;
        }
    }
}
