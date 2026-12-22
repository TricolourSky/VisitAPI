using System;
using EFT;
using EFT.Quests;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 主菜单商人页的「访问」按钮对自定义商人可用：按下去先弹 VisitLoading 的载入屏，再开 2D 对话屏（MainMenuShowOperation.ShowTraderDialogScreen，和藏身处对话点同一条路）。原生商人一概不碰。
/// ⚠️ 原生 SelectTrader 用 TraderHasDialogueWithStartMethod(商人, InLobby) 决定按钮能不能按：只有发过「对话邀请」才亮，章节任务由服务端自动开始、SPT 也不发邀请，自定义商人就永远是灰的；所以不在 TraderIdToType 表里且 Settings.MainDialog 有值就点亮。
/// ⚠️ 自定义商人没有 ETraderType，原生「按邀请找入口 / 3D 访问房间」那条路走不通，不要交回原生。
/// 灰掉（不是藏掉）的两种：被「解锁对话」挡着（DialogueGates）、文件头 `tab` 不放行（VisitTabs）；剧情页「对话」按钮、聊天邀请的「访问」也问同一个 CanVisit。HandlerPatch：对话里开商人页的处理器只放行最新的一个。
static class VisitPatches
{
    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(SelectPatch));
        Try(harmony, typeof(StartPatch));
        try { harmony.PatchAll(typeof(HandlerPatch)); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: patch HandlerPatch not in place, a dialogue @trade may open the trader screen more than once after several visits: {e.GetBaseException().Message}"); }
    }

    static void Try(Harmony harmony, Type patch) => Patch(harmony, patch, "the trader screen's visit button will stay off for custom traders");

    /// 不在原生商人表里的就是自定义商人
    internal static bool IsCustom(string traderId)
    {
        if (string.IsNullOrEmpty(traderId) || traderId.Length != 24) return false;
        MongoID id = traderId;
        return !Profile.TraderInfo.TraderIdToType.ContainsKey(id);
    }

    static bool HasMainDialog(Trader trader)
    {
        var s = trader?.Settings;
        return s?.MainDialog != null && s.MainDialog.HasValue;
    }

    /// 这家自定义商人现在能不能访问：对话没被「解锁对话」奖励挡着，且文件头 tab 放行（info / qc 拿不到的那一半不挡）
    internal static bool CanVisit(string traderId, Profile.TraderInfo info, QuestController qc) =>
        DialogueGates.Open(traderId, info, qc) && VisitTabs.Allows(traderId, qc);

    [HarmonyPatch(typeof(TraderScreensGroup), nameof(TraderScreensGroup.SelectTrader))]
    static class SelectPatch
    {
        static void Postfix(TraderScreensGroup __instance)
        {
            try
            {
                var trader = __instance.Trader;
                if (trader == null || !IsCustom(trader.Id) || !HasMainDialog(trader)) return;
                var button = __instance._dialogueStartButton;
                if (button == null) return;
                // 被「解锁对话」奖励挡着 / tab 不放行：灰掉，也不亮金色
                if (!CanVisit(trader.Id, trader.Info, __instance.QuestController)) { button.Init(false, false); return; }
                var attention = false;
                try { attention = ChatShared.DialogInvitationMessagesStorage.Instance.TraderHasMessageData(trader.Id); }
                catch { }
                // 金色访问：下一步在这家的对话里、点访问走得到（见 TalkBadge）
                attention = attention || TalkBadge.Lit(trader.Info, __instance.QuestController);
                button.Init(true, attention);
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not enable the visit button: " + e.GetBaseException().Message); }
        }
    }

    [HarmonyPatch(typeof(TraderScreensGroup), nameof(TraderScreensGroup.StartDialogue))]
    static class StartPatch
    {
        static bool Prefix(TraderScreensGroup __instance)
        {
            try
            {
                var trader = __instance.Trader;
                if (trader == null || !IsCustom(trader.Id)) return true;
                // 没有主菜单操作时开不了对话，只能交给原生（原生那条路对自定义商人多半走不通）
                if (Menu() == null)
                {
                    Plugin.L.LogWarning($"VisitAPI: visit {trader.Id}: no menu operation, cannot open the dialogue.");
                    return true;
                }
                // 载入屏还开着：连点的那一下吞掉，别开两次
                if (VisitLoading.Busy) return false;
                // 灰着的按钮万一还是点进来了：不开，也不交给原生（自定义商人原生那条路走不通）
                if (!CanVisit(trader.Id, trader.Info, __instance.QuestController))
                {
                    Plugin.L.LogInfo($"VisitAPI: visit {trader.Id}: the visit is closed (unlock-dialogue reward / tab rule), not opening.");
                    return false;
                }
                // 先弹原版访问载入屏（转圈 + 商人名），停一会儿由 VisitLoading 开对话；弹不出来就当场开
                if (VisitLoading.Begin(trader)) return false;
                return !OpenDialogue(trader.Id);
            }
            catch (Exception e)
            {
                // 出错时交给原生（对自定义商人多半走不通，但不让按钮卡死）
                Plugin.L.LogWarning("VisitAPI: opening the trader dialogue failed, falling back to the native path: " + e.GetBaseException().Message);
                return true;
            }
        }
    }

    /// 主菜单（开对话、TimedTasks 补生成聊天邀请都用它）；还没进主菜单是 null
    internal static MainMenuShowOperation Menu() =>
        TarkovApplication.Exist(out var app) ? app?._menuOperation : null;

    /// 开这家商人的 2D 对话屏（MainMenuShowOperation.ShowTraderDialogScreen，和藏身处对话点同一条路）。开不了回 false
    internal static bool OpenDialogue(string traderId)
    {
        var menu = Menu();
        if (menu == null)
        {
            Plugin.L.LogWarning($"VisitAPI: visit {traderId}: no menu operation, cannot open the dialogue.");
            return false;
        }
        // ⚠️ 用 MongoID 的字符串隐式转换；new MongoID(string) 会因为重载里有个 BitPacking 的类型而要多引一个程序集
        MongoID id = traderId;
        menu.ShowTraderDialogScreen(id, new Il2CppSystem.Nullable<MongoID>(), null);
        Plugin.L.LogInfo($"VisitAPI: visit {traderId}: dialogue opened.");
        return true;
    }

    /// 对话里 @trade / @quests / @services 开商人页的，是 ShowTraderDialogScreen 挂在菜单共用对话控制器（OnActionFinished）上的处理器（__c__DisplayClass133_0；⚠️ 编号随游戏版本变）。
    /// ⚠️ 原生每调一次 ShowTraderDialogScreen 就多挂一个、关对话不摘（要等离开主菜单），访问几次后点 @trade 会一下子开好几层商人页。
    /// 所以只放行最后挂上的那一个（就是现在这段对话的，从商人页返回、原生还原对话屏时也还是它），旧的跳过；读不到调用列表就照原生全放行。
    [HarmonyPatch(typeof(MainMenuShowOperation.__c__DisplayClass133_0), nameof(MainMenuShowOperation.__c__DisplayClass133_0.Method_Internal_Void_DialogAction_PDM_0))]
    static class HandlerPatch
    {
        static bool logged;

        static bool Prefix(MainMenuShowOperation.__c__DisplayClass133_0 __instance)
        {
            try
            {
                var latest = LatestHandler(__instance.__4__this);
                if (latest == IntPtr.Zero || latest == __instance.Pointer) return true;
                if (!logged || Plugin.Verbose.Value)
                {
                    logged = true;
                    Plugin.L.LogInfo($"VisitAPI: skipped a stale trader-screen handler (trader {__instance.traderId}) left by an earlier dialogue; only the newest one opens the trader screen.");
                }
                return false;
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: trader-screen handler check failed, letting the game run it: " + e.GetBaseException().Message); return true; }
        }

        /// 菜单共用对话控制器上最后挂上的那个「开商人页」处理器（闭包对象的指针，调用列表按挂上的先后排）；读不到回 Zero
        static IntPtr LatestHandler(MainMenuShowOperation menu)
        {
            var list = menu?.DialogController?.OnActionFinishedField?.GetInvocationList();
            if (list == null) return IntPtr.Zero;
            var latest = IntPtr.Zero;
            foreach (var d in list)
            {
                var c = d?.Target?.TryCast<MainMenuShowOperation.__c__DisplayClass133_0>();
                if (c != null) latest = c.Pointer;
            }
            return latest;
        }
    }
}
