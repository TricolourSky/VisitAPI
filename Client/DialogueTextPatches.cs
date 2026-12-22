using System;
using EFT;
using EFT.Dialogs;
using HarmonyLib;

namespace VisitAPI.Client;

/// 对话文本里的 {playerName} 换成玩家昵称。原生占位符由 DialogLineTextConstructor 处理（ResolveTags 找 {名字}、ResolveTagValue 给替换值），
/// 但原生只认 {salesSum} / {loyaltyLevel} / {standing}，没有玩家名。两层：ResolveTagValue 遇到 playerName 返回昵称，
/// 再在最终文本 GetDialogLine 里把漏网的换掉；对话框、历史记录、玩家选项都走这里。
static class DialogueTextPatches
{
    const string Tag = "playerName";
    const string Literal = "{playerName}";

    public static void Apply(Harmony harmony)
    {
        Try(harmony, typeof(ResolveTagValuePatch));
        Try(harmony, typeof(GetDialogLinePatch));
    }

    static void Try(Harmony harmony, Type patch)
    {
        try { harmony.PatchAll(patch); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: patch {patch.Name} failed, {{playerName}} will show literally: {e.GetBaseException().Message}"); }
    }

    static string Nickname()
    {
        try
        {
            if (TarkovApplication.Exist(out var app) && app?.Session?.Profile != null)
                return app.Session.Profile.Nickname;
        }
        catch { }
        return null;
    }

    [HarmonyPatch(typeof(DialogLineTextConstructor), nameof(DialogLineTextConstructor.ResolveTagValue))]
    static class ResolveTagValuePatch
    {
        static void Postfix(string tagName, ref string __result)
        {
            if (!string.Equals(tagName, Tag, StringComparison.OrdinalIgnoreCase)) return;
            var name = Nickname();
            if (!string.IsNullOrEmpty(name)) __result = name;
        }
    }

    [HarmonyPatch(typeof(DialogLineTextConstructor), nameof(DialogLineTextConstructor.GetDialogLine))]
    static class GetDialogLinePatch
    {
        static void Postfix(ref string __result)
        {
            if (__result == null || __result.IndexOf(Literal, StringComparison.OrdinalIgnoreCase) < 0) return;
            var name = Nickname();
            if (!string.IsNullOrEmpty(name)) __result = __result.Replace(Literal, name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
