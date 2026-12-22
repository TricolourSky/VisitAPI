using System;
using ChatShared;
using EFT;
using EFT.Communications;
using EFT.Dialogs;
using EFT.UI;
using EFT.UI.Chat;
using HarmonyLib;

namespace VisitAPI.Client;

/// 聊天里的对话邀请（「访问」/「回复」）接住自定义商人：原生 MainMenuShowOperation.OnDialogStart 的两条路（InLobby 进 3D 房间、ViaRadio / ViaNotebook 走电台 / 笔记本）都要原版商人类型，自定义商人走不通。
/// 前置只接自定义商人（VisitPatches.IsCustom）：先关聊天窗；「回复」且有挂这封信任务的藏身处对话点就进藏身处开（InviteHideout），否则当场开（原版载入屏 + 对话，VisitLoading）。
/// 不能访问或开不了就弹「现在接不通」；聊天对象上的邀请数据由 InviteFillPatch 补齐。
static class DialogStartRouter
{
    /// 「现在接不通」的文案键（服务端 LocaleInjector 有中 / 英；缺时用下面的中文）
    const string UnreachableKey = "visitapi/invite/unreachable";
    const string UnreachableText = "现在接不通，看 BepInEx 日志里 VisitAPI 的 invite 那几行";
    static bool fillWarned;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(OnDialogStartPatch)); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch DialogStartRouter.OnDialogStartPatch failed, chat invites of custom traders will do nothing: {e.GetBaseException().Message}"); }
        try { harmony.PatchAll(typeof(InviteFillPatch)); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: patch DialogStartRouter.InviteFillPatch failed, chats of custom traders show no visit button: {e.GetBaseException().Message}"); }
    }

    /// 选中我们商人的聊天：聊天对象上的邀请照原生仓库里这家现在的 InLobby 邀请对齐（有就填第一条，没了就清掉我们填过的）。
    /// 原生自己给的（ViaRadio / ViaNotebook「回复」那种）不碰；原版商人不碰。
    static void FillInvite(UpdatableChatDialogue dialogue)
    {
        var trader = dialogue?._id;
        if (!VisitPatches.IsCustom(trader)) return;
        var held = dialogue.DialogueInvitationMessageData;
        if (held != null && held.HasValue && held.Value.EntryPoint != EDialogEntryPoint.InLobby) return;
        var storage = DialogInvitationMessagesStorage.Instance;
        DialogInvitationMessageData invite = null;
        if (storage != null && storage.TraderHasDialogueWithStartMethod(trader, EDialogEntryPoint.InLobby, out var list) && list != null && list.Count > 0) invite = list[0];
        var had = held != null && held.HasValue;
        if (invite == null && !had) return;
        dialogue.DialogueInvitationMessageData = invite != null
            ? new Il2CppSystem.Nullable<DialogInvitationMessageData>(invite)
            : new Il2CppSystem.Nullable<DialogInvitationMessageData>();
        if (invite != null && !had) Plugin.L.LogInfo($"VisitAPI: chat with {trader}: attached its visit invite (quest {invite.QuestId}), the chat shows the visit button.");
    }

    /// 自定义商人的邀请由这里接（回 true = 原生不跑）；原版商人回 false
    static bool Route(DialogStartData data)
    {
        var trader = data?._TraderId_k__BackingField.ToString();
        if (!VisitPatches.IsCustom(trader)) return false;
        var entry = data._EntryPoint_k__BackingField;
        Plugin.L.LogInfo($"VisitAPI: dialogue invite from {trader} ({entry}).");
        if (VisitLoading.Busy || DialogEndFallback.ScreenOpen) return true;   // 连点 / 对话已经开着：吞掉
        CloseChat();
        if (!VisitPatches.CanVisit(trader, DialogueGates.InfoOf(trader), TimedTasks.Lobby))
        {
            Plugin.L.LogInfo($"VisitAPI: dialogue invite from {trader}: the visit is closed (unlock-dialogue reward / tab rule).");
            Unreachable();
            return true;
        }
        var reply = entry is EDialogEntryPoint.ViaRadio or EDialogEntryPoint.ViaNotebook;
        if (reply && InviteHideout.TryStart(trader, entry)) return true;
        if (!VisitLoading.Begin(trader) && !VisitPatches.OpenDialogue(trader)) Unreachable();
        return true;
    }

    /// 关聊天窗再去开对话 / 进藏身处（免得对话叠在聊天窗底下）
    static void CloseChat()
    {
        try
        {
            var chat = MonoBehaviourSingleton<CommonUI>.Instance?.ChatScreen;
            if (chat != null && chat.gameObject.activeInHierarchy) chat.Close();
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: dialogue invite: could not close the chat window: " + e.GetBaseException().Message); }
    }

    /// 右上角「现在接不通」
    internal static void Unreachable()
    {
        try
        {
            var text = UnreachableKey.Localized();
            if (string.IsNullOrEmpty(text) || text == UnreachableKey) text = UnreachableText;
            NotificationManager.DisplayMessageNotification(text);
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: dialogue invite: could not show the notice: " + e.GetBaseException().Message); }
    }

    /// 聊天选中某条对话（ChatScreen.DialogueSelected）之前补邀请：原生按聊天对象上的 DialogueInvitationMessageData 出标题栏，
    /// 自定义商人的 InLobby 邀请在原生仓库里、聊天对象上却是空的，标题栏就不出「访问」；点「访问」= 原生 OnDialogStart(InLobby)，由 Route 接住。
    [HarmonyPatch(typeof(ChatScreen), nameof(ChatScreen.DialogueSelected))]
    static class InviteFillPatch
    {
        static void Prefix(UpdatableChatDialogue dialogue)
        {
            try { FillInvite(dialogue); }
            catch (Exception e)
            {
                if (fillWarned) return;
                fillWarned = true;
                Plugin.L.LogWarning("VisitAPI: chat: could not attach the visit invite of a custom trader: " + e.GetBaseException().Message);
            }
        }
    }

    [HarmonyPatch(typeof(MainMenuShowOperation), nameof(MainMenuShowOperation.OnDialogStart))]
    static class OnDialogStartPatch
    {
        static bool Prefix(DialogStartData dialogStart)
        {
            try { return !Route(dialogStart); }
            catch (Exception e)
            {
                Plugin.L.LogWarning("VisitAPI: dialogue invite: could not route it, leaving it to the native path: " + e.GetBaseException().Message);
                return true;
            }
        }
    }
}
