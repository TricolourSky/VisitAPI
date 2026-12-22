using System;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;

namespace VisitAPI.Client;

/// 现在屏幕上是不是藏身处界面。
/// ⚠️ 从藏身处回主菜单后藏身处世界还挂在后台，「世界在」不等于「人在藏身处」，必须问屏幕。
/// 先读原生 EftScreenManager.Instance.CheckCurrentScreen：第一人称走动时是 BattleUI（HideoutBattleUIScreenController 没重写 ScreenType）、刚进来 / 俯视时是 Hideout，这两种算开着，对话 / 背包 / 商人页盖在上面不算（只在藏身处世界在时问才有意义）；
/// 后备：MenuTaskBar.OnScreenChanged 后置记下的屏；两样都拿不到就当开着。用的是哪种信号，第一次判和换了时各记一行日志。
static class MenuScreen
{
    /// 原生报的当前屏；补丁没挂上 / 还没报过 = null
    static EEftScreenType? reported;
    /// 直接读原生出过错：这次开游戏不再试，只看补丁
    static bool nativeBroken;
    /// 上一次判用的是哪种信号（日志只在换了的时候记）
    static string signal;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(ScreenPatch)); }
        catch (Exception e) { Plugin.L.LogError("VisitAPI: patch MenuScreen.ScreenPatch failed, the hideout screen check relies on the native screen manager alone: " + e.GetBaseException().Message); }
    }

    /// 藏身处的界面开着（人在藏身处里，前面没盖着对话 / 背包 / 商人页这些屏）。判断不出来回 true
    internal static bool HideoutShowing
    {
        get
        {
            var native = ReadNative();
            if (native.HasValue) { Note("the native screen manager (EftScreenManager.CheckCurrentScreen)"); return native.Value; }
            if (reported.HasValue) { Note("the MenuTaskBar.OnScreenChanged patch"); return reported.Value is EEftScreenType.BattleUI or EEftScreenType.Hideout; }
            Note("no screen signal, so the hideout counts as showing (old behaviour)");
            return true;
        }
    }

    /// 原生屏幕管理器的当前屏是不是藏身处那两种；读不到回 null
    static bool? ReadNative()
    {
        if (nativeBroken) return null;
        try
        {
            var m = EftScreenManager.Instance;
            if (m == null) return null;
            return m.CheckCurrentScreen(EEftScreenType.BattleUI) || m.CheckCurrentScreen(EEftScreenType.Hideout);
        }
        catch (Exception e)
        {
            nativeBroken = true;
            Plugin.L.LogWarning("VisitAPI: reading the current screen from EftScreenManager failed, falling back to the MenuTaskBar patch: " + e.GetBaseException().Message);
            return null;
        }
    }

    static void Note(string what)
    {
        if (signal == what) return;
        signal = what;
        Plugin.L.LogInfo($"VisitAPI: hideout screen check uses {what}.");
    }

    [HarmonyPatch(typeof(MenuTaskBar), nameof(MenuTaskBar.OnScreenChanged))]
    static class ScreenPatch
    {
        static void Postfix(EEftScreenType eftScreenType)
        {
            reported = eftScreenType;
            if (Plugin.Verbose.Value) Plugin.L.LogInfo($"VisitAPI: screen changed to {eftScreenType}.");
        }
    }
}
