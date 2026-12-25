using System;
using EFT;
using EFT.Communications;
using EFT.UI;
using HarmonyLib;

namespace VisitAPI.Client;

/// 用游戏自带的语音轮盘指挥同伴（不加按键）：只认本机玩家说的，跟着我 / 守原地·停止 / 来集合 / 冲冲冲·向前进，
/// 对应的行为见 EscortFollow.Command；右下角提示用游戏文案表里语音轮盘上的原文。
/// 联机：只听同伴跟着的那个人的；是队友的话他在自己电脑上说、报给房主（FIKA 只把声音传过来，不走 Player.Say）。
static class EscortCommands
{
    /// 挂 Player.Say 后缀（子类都没改写 Say，挂基类就听得到）。
    public static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.Say)), postfix: new HarmonyMethod(typeof(EscortCommands), nameof(SayPostfix)));
            Plugin.L.LogInfo("VisitAPI: AI teammates: voice commands hooked (follow me / hold position / stop / regroup / go go go / go forward).");
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not hook voice lines; AI teammates will not take orders: " + e.GetBaseException().Message); }
    }

    /// 先看这一局有没有同伴、是不是本机玩家（兵也天天在说话），再下令并在右下角提示。
    static void SayPostfix(Player __instance, EPhraseTrigger __0)
    {
        if (!EscortFollow.HasMates && !Room.Joined) return;
        try
        {
            if (__instance == null || !__instance.IsYourPlayer) return;
            var order = OrderOf(__0);
            if (order == null) return;
            if (Room.Joined) { Room.Ask("say", __0.ToString()); return; }
            if (Room.Crowded && EscortRaid.Owner?.IsYourPlayer != true) return;   // 同伴这会儿跟的是队友
            var n = EscortFollow.Command(order.Value, __0.ToString());
            if (n > 0) NotificationManager.DisplayMessageNotification(Label(__0));
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: an AI teammate order failed: " + e.GetBaseException().Message); }
    }

    /// 房主：队友用语音轮盘说了一句。同伴正跟着他才听；听了就回他一声，他那边出提示
    internal static void FromMate(Player who, string phrase)
    {
        if (!EscortFollow.HasMates || EscortRaid.Owner?.ProfileId != who.ProfileId || !Enum.TryParse(phrase, out EPhraseTrigger said) || OrderOf(said) is not { } order) return;
        if (EscortFollow.Command(order, phrase) > 0) Room.Answer(who, "order", phrase);
    }

    /// 客机：房主说同伴听令了
    internal static void Obeyed(string phrase)
    {
        if (Enum.TryParse(phrase, out EPhraseTrigger said)) NotificationManager.DisplayMessageNotification(Label(said));
    }

    static EscortFollow.Order? OrderOf(EPhraseTrigger phrase) => phrase switch
    {
        EPhraseTrigger.FollowMe => EscortFollow.Order.Follow,
        EPhraseTrigger.HoldPosition or EPhraseTrigger.Stop => EscortFollow.Order.Hold,
        EPhraseTrigger.Regroup => EscortFollow.Order.Regroup,
        EPhraseTrigger.Gogogo or EPhraseTrigger.GoForward => EscortFollow.Order.Push,
        _ => null,
    };

    /// 语音轮盘上那几个字（游戏文案表，键 = 语音名大写）；表里没有就用中文
    static string Label(EPhraseTrigger phrase)
    {
        var key = phrase.ToString().ToUpperInvariant();
        try
        {
            var s = key.Localized();
            if (!string.IsNullOrEmpty(s) && s != key) return s;
        }
        catch { }
        return phrase switch
        {
            EPhraseTrigger.FollowMe => "跟着我",
            EPhraseTrigger.HoldPosition => "守原地",
            EPhraseTrigger.Stop => "停止",
            EPhraseTrigger.Regroup => "来集合",
            EPhraseTrigger.Gogogo => "冲冲冲",
            _ => "向前进",
        };
    }
}
