using System;
using DialogSystem;
using EFT;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using UnityEngine;

namespace VisitAPI.Client;

/// 访问自定义商人时的载入屏：直接用原版访问商人那一块（转圈的蓝圈 + 商人名）。原版走 NarrateController.Show(ETraderType, …) 加载 3D 访问房间，自定义商人没有 ETraderType，所以弹完载入屏开 2D 对话屏。
/// 流程：弹载入屏 → 停 Hold 秒 → 开对话屏 → 等对话背景有了画面（DialogueBackdrop.Settled；没配背景等第一次重绘完，最多 BackdropWait 秒）再收；配了 3D 场景的还要等场景好了（最多 SceneWait 秒，到点照 2D 开）。
/// ⚠️ 不能在 TraderDialogScreen.Show 那一刻就收：背景要等对话第一次重绘才建、入口视频还要准备零点几秒，中间会露出一帧后面的画面。
/// ⚠️ 兜底：载入屏弹不出来 → 直接开对话；开对话失败或 Timeout 秒还没出来 → 立刻收掉，绝不能让载入屏一直挡着画面。
/// 三个调用方（商人页「访问」、剧情页「对话」按钮、聊天邀请）都只给自定义商人，原版商人不碰。
static class VisitLoading
{
    /// 载入屏先停这么久再开对话（秒）
    const float Hold = 1.5f;
    /// 叫开对话后这么久还没出来就收掉载入屏（秒）
    const float Timeout = 10f;
    /// 对话出来后最多再等背景这么久（秒）
    const float BackdropWait = 3f;
    /// 背景有画面之后再多挡这么几帧（画布重建、视频第一帧传上贴图），收的时候底下一定是背景
    const int SettleFrames = 2;
    /// 这家商人配了 3D 场景时，载入屏最多再挡这么久等场景载好（秒）；到点放弃场景、照 2D 开
    const float SceneWait = 20f;

    enum Stage { Idle, Holding, Opening, Revealing }

    static Stage stage;
    /// 排着队等开对话的商人（载入屏已经弹了）
    static string pendingTrader;
    /// 到这个时间点做下一步（Holding：开对话；Opening：对话还没出来就放弃；Revealing：背景还没好也收）
    static float until;
    /// 对话屏出来的那一帧（看背景在这之后有没有画过）
    static int shownFrame;
    /// 背景第一次有画面的那一帧（-1 = 还没有）
    static int readyFrame = -1;
    static NarrateLoadingScreen shown;
    /// 等 3D 场景等到几时（SceneWait）
    static float sceneUntil;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(ShowPatch)); }
        catch (Exception e) { Plugin.L.LogError("VisitAPI: patch VisitLoading.ShowPatch failed, the visit loading screen closes on its timeout instead: " + e.GetBaseException().Message); }
    }

    /// 载入屏开着（还没开对话、对话还没出来、或者在等背景）
    public static bool Busy => stage != Stage.Idle;

    /// 点了「访问」：弹原版载入屏，排队开对话。弹不出来回 false，调用方直接开对话
    public static bool Begin(Trader trader) => Begin(trader.Id, NameOf(trader));

    /// 剧情页「对话」按钮、聊天邀请「访问」用：手上只有商人 id，名字查文案表的 `商人id Nickname`（商人模组都会写这个键）
    public static bool Begin(string traderId) => Begin(traderId, NameOf(traderId));

    static bool Begin(string traderId, string name)
    {
        var screen = Screen();
        if (screen == null) return false;
        try { screen.Show(name); }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: visit {traderId}: the native loading screen did not open, opening the dialogue straight away: {e.GetBaseException().Message}");
            return false;
        }
        shown = screen;
        pendingTrader = traderId;
        stage = Stage.Holding;
        until = Time.unscaledTime + Hold;
        Plugin.L.LogInfo($"VisitAPI: visit {traderId}: loading screen shown ({name}).");
        // 配了 3D 场景就趁载入屏挡着开始载（免得对话先浮在空背景上）
        sceneUntil = Time.unscaledTime + SceneWait;
        DialogueScene.Prepare(traderId);
        return true;
    }

    /// 每帧（菜单里也跑，RaidWatcher；排在 DialogueBackdrop.Tick 后面，同一帧里看得到背景刚开播）
    public static void Tick()
    {
        switch (stage)
        {
            case Stage.Holding:
                if (Time.unscaledTime >= until && SceneSettled()) Open();
                break;
            case Stage.Opening:
                if (Time.unscaledTime >= until) Finish($"the dialogue did not show up within {Timeout:0} s");
                break;
            case Stage.Revealing:
                TickRevealing();
                break;
        }
    }

    /// 对话已经出来：背景有画面（再多挡 SettleFrames 帧）就收；等太久也收
    static void TickRevealing()
    {
        if (readyFrame < 0 && BackdropReady()) readyFrame = Time.frameCount;
        if (readyFrame >= 0 && Time.frameCount >= readyFrame + SettleFrames)
        {
            Finish(null);
            return;
        }
        if (Time.unscaledTime < until) return;
        Plugin.L.LogInfo($"VisitAPI: visit: the dialogue background had no picture after {BackdropWait:0} s, closing the loading screen anyway.");
        Finish(null);
    }

    /// 3D 场景好了（或者这家没配场景）；等过了 SceneWait 就放弃场景、照 2D 开，载入屏不能一直挡着
    static bool SceneSettled()
    {
        if (!DialogueScene.Busy) return true;
        if (Time.unscaledTime < sceneUntil) return false;
        DialogueScene.Close($"not ready after {SceneWait:0} s, the dialogue opens with 2D backgrounds");
        return true;
    }

    /// 背景有画面了；或者对话出来后已经画过一次、这次对话没配背景
    static bool BackdropReady() =>
        DialogueBackdrop.Settled || (DialogueBackdrop.RedrawFrame >= shownFrame && !DialogueBackdrop.HasBackdrop);

    static void Open()
    {
        var id = pendingTrader;
        pendingTrader = null;
        // ⚠️ 先记下在等再开：对话屏有可能在 ShowTraderDialogScreen 里面当场就 Show 了
        stage = Stage.Opening;
        until = Time.unscaledTime + Timeout;
        try
        {
            if (!VisitPatches.OpenDialogue(id)) Finish("the dialogue could not be opened");
        }
        catch (Exception e) { Finish("opening the dialogue failed: " + e.GetBaseException().Message); }
    }

    /// 对话屏出来了：开始等背景
    static void Revealing()
    {
        stage = Stage.Revealing;
        shownFrame = Time.frameCount;
        readyFrame = -1;
        until = Time.unscaledTime + BackdropWait;
    }

    /// 收载入屏。why 为 null 是正常收
    static void Finish(string why)
    {
        stage = Stage.Idle;
        pendingTrader = null;
        var screen = shown;
        shown = null;
        if (screen == null) return;
        try { screen.Close(); }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: closing the visit loading screen failed, hiding it directly: " + e.GetBaseException().Message);
            try { screen.gameObject.SetActive(false); }
            catch { }
        }
        if (why != null) Plugin.L.LogWarning("VisitAPI: visit loading screen closed early: " + why + ".");
    }

    static NarrateLoadingScreen Screen()
    {
        try { return MonoBehaviourSingleton<PreloaderUI>.Instance?.NarrateLoadingScreen; }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: the native visit loading screen is not reachable: " + e.GetBaseException().Message);
            return null;
        }
    }

    /// 商人页上显示的名字；取不到就用 id
    static string NameOf(Trader trader)
    {
        try
        {
            var name = trader.LocalizedName;
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { }
        return trader.Id;
    }

    /// 只有 id 时的名字：文案表 `商人id Nickname`（查不到原样回键 = 没有，用 id）
    static string NameOf(string traderId)
    {
        try
        {
            var key = traderId + " Nickname";
            var name = key.Localized();
            if (!string.IsNullOrWhiteSpace(name) && name != key) return name;
        }
        catch { }
        return traderId;
    }

    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Show))]
    static class ShowPatch
    {
        static void Postfix()
        {
            try { if (stage == Stage.Opening) Revealing(); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: visit loading screen close-up failed: " + e.GetBaseException().Message); }
        }
    }
}
