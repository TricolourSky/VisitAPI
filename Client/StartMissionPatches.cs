using System;
using EFT;
using HarmonyLib;

namespace VisitAPI.Client;

/// 钩原生开场控制器 EFT.StartMissionController 的 OnFinishRaising（起身动画播完的动画事件），拿「玩家真正拿到控制权」的那一刻（见 RaidTriggers.OnPlayerReady）。
/// ⚠️ 只钩这一个（普通的 void 动画回调）：钩 Init / ShowMainQuestNotification（异步，教程收尾要等它）会让新手教程撤离时卡黑屏
/// （LocalGame.Status 停在 Stopping，撤离请求没发出去，全程无报错）。
static class StartMissionPatches
{
    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(FinishRaisingPatch)); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: get-up hook failed, chapter start falls back to the timer: {e.GetBaseException().Message}"); }
    }

    [HarmonyPatch(typeof(StartMissionController), nameof(StartMissionController.OnFinishRaising))]
    static class FinishRaisingPatch
    {
        static void Postfix()
        {
            try { RaidTriggers.OnPlayerReady("get-up animation finished"); }
            catch (Exception e) { Shared.WarnOnce("get-up", "the get-up hook failed, chapter start falls back to the timer: " + e.GetBaseException().Message); }
        }
    }
}
