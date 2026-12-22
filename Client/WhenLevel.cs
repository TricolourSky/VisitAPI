using System;
using EFT;
using EFT.Dialogs;
using HarmonyLib;

namespace VisitAPI.Client;

/// 剧本文件头 `when level>=N -> 节点`：按玩家等级换入口。原生对话条件里有好感、没有「玩家等级」，编译器把等级改成读一个档案变量，这里在每次组装对话之前把玩家现在的等级写进去。
/// ⚠️ 不写的话 `level>=` 的规则永远不中、`level<` 的永远中。
/// 挂在 BaseTraderDialogController.AssembleDialog 前置（菜单访问、藏身处、战局对话点、跨剧本跳转组装第一屏都经过它，DialogStartPatches 也挂在这里），入口路由是在这之后判的。
/// 写进上下文自己那份档案（_profile.ProfileVariables：对话读变量最后查的就是它）。只写本地、不发服务端；值没变就不写（不惊动原生的变量事件）；不管剧本写没写 when 都写。
static class WhenLevel
{
    /// 编译器的等级变量 id（同编译器 NativeEmitter.LevelVariable）
    const string LevelVariable = "288ca5a20a9fe5fd75588e77";
    static bool warned;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(AssemblePatch)); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch WhenLevel.AssemblePatch failed, `when level` entries of dialogue scripts will never match: {e.GetBaseException().Message}"); }
    }

    /// 上下文是对话控制器（菜单 / 藏身处 / 战局都是）就写；别的上下文（原生预载之类）不管
    static void Write(IDialogContext context)
    {
        var profile = context?.TryCast<BaseTraderDialogController>()?._profile;
        var store = profile?.ProfileVariables;
        if (store == null || profile.Info == null) return;
        MongoID id = LevelVariable;   // 字符串隐式转换（见 EscortParty.SetLocal）
        var level = profile.Info.Level;
        if (store.GetVariableValue(id) != level) store.SetVariableValue(id, level);
    }

    [HarmonyPatch(typeof(BaseTraderDialogController), nameof(BaseTraderDialogController.AssembleDialog))]
    static class AssemblePatch
    {
        static void Prefix(IDialogContext context)
        {
            try { Write(context); }
            catch (Exception e)
            {
                if (warned) return;
                warned = true;
                Plugin.L.LogWarning("VisitAPI: could not write the player level for `when level` entries: " + e.GetBaseException().Message);
            }
        }
    }
}
