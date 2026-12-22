using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT.Dialogs;
using EFT.UI;
using HarmonyLib;
using UnityEngine;

namespace VisitAPI.Client;

/// `-> @services`：关对话、打开商人界面的「服务」页。原生对话没有「开服务页」的动作：编译器发开交易界面的 TradingScreenAction（同 `@trade`），并把这句台词登记进 `screens\*.json`；服务端合成 GET /visitapi/screens = { "台词id": "Services" }。
/// 客户端：执行到表里那句时（ClientDialogController.ExecuteLine 前置，只记不拦，原生照常关对话、开商人界面）记下「要服务页」；PendingTimeout 秒内商人界面开出来（TraderScreensGroup.Show 后置）就 SetMode(Services)。
/// 服务页页签是灰的就留在交易页、记一行日志：原生服务表按原版商人类型（ETraderType）排，自定义商人一律没有服务，表现为「退回交易页、不报错」。
static class ScreenJump
{
    /// 记下「要服务页」后多少秒内商人界面开出来才算数
    const float PendingTimeout = 10f;

    static readonly ServerTable<Dictionary<string, string>> table = new("/visitapi/screens", "`-> @services` opens the trade tab", Parse,
        () => new Dictionary<string, string>(StringComparer.Ordinal));
    /// 刚执行的那句要的页（"Services"），和记下的时刻
    static string pendingMode;
    static float pendingAt;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} dialogue line(s) open a trader tab (@services)."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: screen jump prefetch failed: " + e.GetBaseException().Message); }
    });

    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(ExecutePatch), typeof(ShowPatch) })
        {
            try { harmony.PatchAll(t); }
            catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch ScreenJump.{t.Name} failed, `-> @services` opens the trade tab: {e.GetBaseException().Message}"); }
        }
    }

    /// 商人界面开出来了：刚才那句要服务页，就切过去（有服务的话）
    static void Switch(TraderScreensGroup screen)
    {
        var mode = pendingMode;
        pendingMode = null;
        if (mode == null || Time.unscaledTime - pendingAt > PendingTimeout) return;
        if (!string.Equals(mode, "Services", StringComparison.OrdinalIgnoreCase)) return;
        var tab = screen._servicesTab;
        var trader = screen.Trader?.Id;
        if (tab == null || !tab.Interactable || !tab.gameObject.activeInHierarchy)
        {
            Plugin.L.LogInfo($"VisitAPI: @services: trader {trader} has no services here, staying on the trade tab.");
            return;
        }
        screen.SetMode(TraderScreensGroup.ETraderMode.Services);
        Plugin.L.LogInfo($"VisitAPI: @services: trader {trader} screen switched to the services tab.");
    }

    /// 「台词 id → 页」表；还没取到时是空的（取法见 ServerTable）
    static Dictionary<string, string> All() => table.Get();

    /// 读服务端回的表：读不动读到多少算多少
    static Dictionary<string, string> Parse(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object) return map;
            foreach (var line in root.EnumerateObject())
                if (line.Value.ValueKind == JsonValueKind.String) map[line.Name] = line.Value.GetString();
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/screens, `-> @services` opens the trade tab this session: " + e.GetBaseException().Message); }
        return map;
    }

    /// 执行到表里的那句：只记下来，不拦（原生照常关对话、开商人界面）
    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.ExecuteLine))]
    static class ExecutePatch
    {
        static void Prefix(BaseTraderDialogLine line)
        {
            try
            {
                var id = line?.Template?.Id.ToString();
                if (id == null || !All().TryGetValue(id, out var mode)) return;
                pendingMode = mode;
                pendingAt = Time.unscaledTime;
                Plugin.L.LogInfo($"VisitAPI: dialogue line {id} opens the trader screen on its {mode} tab.");
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: @services: could not read the executed line: " + e.GetBaseException().Message); }
        }
    }

    [HarmonyPatch(typeof(TraderScreensGroup), nameof(TraderScreensGroup.Show), new[] { typeof(TraderScreensGroup.TraderScreenController) })]
    static class ShowPatch
    {
        static void Postfix(TraderScreensGroup __instance)
        {
            if (pendingMode == null) return;
            try { Switch(__instance); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: @services: switching to the services tab failed, staying on the trade tab: " + e.GetBaseException().Message); }
        }
    }
}
