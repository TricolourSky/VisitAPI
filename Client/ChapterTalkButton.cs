using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Dialogs;
using EFT.Quests;
using EFT.UI;
using EFT.UI.Quests;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine.Events;

namespace VisitAPI.Client;

/// 剧情页任务目标旁的「对话」按钮：内容包文案写了「条件id talk」，就借原生那行右边的「访问」按钮，
/// 字换成 talk 文案，点了开那家剧本的对话（走原版载入屏）。不在战局里、任务进行中 / 可交、有商人走得到这条任务且现在能访问才亮。
/// ⚠️ 任何一条不满足就什么都不动（原生按钮照原生画），不能整栏藏，否则原版任务的访问按钮没了。
/// ⚠️ 行是池化复用的：只摘我们挂的那个点击、还原我们改过的字，不能 RemoveAllListeners。
static class ChapterTalkButton
{
    /// 我们接管的一颗按钮：挂上的点击、开哪家、改之前的字（按钮的 IL2CPP 指针认）
    sealed class Held
    {
        public UnityAction Click;
        public string Trader, Text;
        public int Size;
        public bool Raw;
    }

    static readonly Dictionary<IntPtr, Held> held = new();
    static bool warned;
    /// 最近一次开对话是哪一帧（同一下点击只开一次，见 Open）
    static int openedFrame = -1;

    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(ShowPatch), typeof(ButtonsPatch), typeof(NativeClickPatch) })
        {
            try { harmony.PatchAll(t); }
            catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch ChapterTalkButton.{t.Name} failed, the chapter page talk button may not show: {e.GetBaseException().Message}"); }
        }
    }

    /// 原生刚画完这一行（Show）或刚重算过它的目标状态和按钮显隐（UpdateConditionStatus）：先还原我们改过的字和点击，该接管再接管
    static void Bind(MainQuestTaskView row)
    {
        var box = row?._dialogButtonsContainer;
        var button = box?._visitTraderButton;
        if (button == null) return;
        Release(button);
        var trader = Wanted(row, out var text);
        if (trader != null) Hook(box, button, trader, text);
    }

    /// 这一行该不该出「对话」按钮：回商人 id（text = 按钮上的字），不该出回 null
    static string Wanted(MainQuestTaskView row, out string text)
    {
        text = null;
        var quest = row._quest;
        if (quest == null || row._condition == null || InRaid()) return null;
        if (quest.QuestStatus is not (EQuestStatus.Started or EQuestStatus.AvailableForFinish)) return null;
        text = TalkText(row._condition.id.ToString());
        if (text == null) return null;
        var trader = TalkBadge.TraderFor(quest.Id);
        if (trader == null || !VisitPatches.CanVisit(trader, DialogueGates.InfoOf(trader), row._questController)) return null;
        return trader;
    }

    /// 内容包文案「条件id talk」；没写（Localized 原样还回键）回 null
    static string TalkText(string conditionId)
    {
        var key = conditionId + " talk";
        try
        {
            var s = key.Localized();
            return string.IsNullOrWhiteSpace(s) || s == key ? null : s;
        }
        catch { return null; }
    }

    /// 在战局里（藏身处不算）：剧情页开着也不出按钮
    static bool InRaid()
    {
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            var location = world?.LocationId;
            return !string.IsNullOrEmpty(location) && location.IndexOf("hideout", StringComparison.OrdinalIgnoreCase) < 0;
        }
        catch { return false; }
    }

    /// 接管：记下原来的字 → 挂点击、开这颗、换字、藏另外两颗
    static void Hook(DialogButtonsContainer box, DefaultUIButton button, string trader, string text)
    {
        var h = new Held { Trader = trader, Text = button._text, Size = button._fontSize, Raw = button._rawText };
        h.Click = DelegateSupport.ConvertDelegate<UnityAction>(new Action(() => Open(trader)));
        held[button.Pointer] = h;
        button.OnClick?.AddListener(h.Click);
        box.gameObject.SetActive(true);
        button.gameObject.SetActive(true);
        button.SetText(text, h.Size > 0 ? h.Size : 14, true);
        box._radioButton?.gameObject.SetActive(false);
        box._visitOnLocationButton?.gameObject.SetActive(false);
    }

    /// 还原：摘掉我们的点击、字改回去（显隐不动：Bind 都是在原生刚重算过显隐之后调的）
    static void Release(DefaultUIButton button)
    {
        if (!held.TryGetValue(button.Pointer, out var h)) return;
        held.Remove(button.Pointer);
        button.OnClick?.RemoveListener(h.Click);
        if (h.Text != null) button.SetText(h.Text, h.Size, h.Raw);
    }

    /// 点了：载入屏开着 / 对话已经开着就不理；照商人页的「访问」开（原版载入屏 → 对话从入口开始），载入屏弹不出来就直接开。
    /// 一下点击会进来两次（我们挂的点击 + 原生那条被拦下后转过来的），同一帧只开一次
    static void Open(string trader)
    {
        if (UnityEngine.Time.frameCount == openedFrame || VisitLoading.Busy || DialogEndFallback.ScreenOpen) return;
        openedFrame = UnityEngine.Time.frameCount;
        Plugin.L.LogInfo($"VisitAPI: chapter page talk button: opening the dialogue of {trader}.");
        if (!VisitLoading.Begin(trader)) VisitPatches.OpenDialogue(trader);
    }

    static void Guard(Action a)
    {
        try { a(); }
        catch (Exception e)
        {
            if (warned) return;
            warned = true;
            Plugin.L.LogWarning("VisitAPI: chapter page talk button failed: " + e.GetBaseException().Message);
        }
    }

    [HarmonyPatch(typeof(MainQuestTaskView), nameof(MainQuestTaskView.Show))]
    static class ShowPatch
    {
        static void Postfix(MainQuestTaskView __instance) => Guard(() => Bind(__instance));
    }

    /// ⚠️ 不能挂 UpdateVisitTraderButtonVisibility：它被内联进了 UpdateConditionStatus，一次都不会被调。
    /// UpdateConditionStatus 有自己的函数体（不和别的方法共用）；行刚画出来、本行任务 / 章节状态变、目标进度变时原生都先调它，挂它一个就够
    [HarmonyPatch(typeof(MainQuestTaskView), nameof(MainQuestTaskView.UpdateConditionStatus))]
    static class ButtonsPatch
    {
        static void Postfix(MainQuestTaskView __instance) => Guard(() => Bind(__instance));
    }

    /// ⚠️ 原生那条点击（走原生的访问，自定义商人走不通）：我们接管的行在这里拦下（前置回 false），转给 Open。
    /// 我们挂的点击和这条都会进来，Open 同一帧只认一次。
    [HarmonyPatch(typeof(MainQuestTaskView), nameof(MainQuestTaskView._InitVisitTraderButton_b__29_0))]
    static class NativeClickPatch
    {
        static bool Prefix(MainQuestTaskView __instance)
        {
            try
            {
                var button = __instance?._dialogButtonsContainer?._visitTraderButton;
                if (button == null || !held.TryGetValue(button.Pointer, out var h)) return true;
                Open(h.Trader);
                return false;
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: chapter page talk button: could not check the native click: " + e.GetBaseException().Message); return true; }
        }
    }
}
