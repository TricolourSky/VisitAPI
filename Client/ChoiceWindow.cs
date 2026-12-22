using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Dialogs;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using SPTushonka.Common.Http;
using UnityEngine;
using UnityEngine.Events;
using static VisitAPI.Client.Shared;   // Str：读包 JSON；Patch：挂补丁

namespace VisitAPI.Client;

/// 关键抉择窗（`.dlg` 的 `confirm 键 -> 节点`）：借原生 TraderDialogConfirmationWindow，图换成包里 choices\ 的 键_yes / 键_no（/visitapi/confirm 给网址），问题文字换成文案键「键」。
/// 编译器在那句选项的同一个号上多编了 yesLine / noLine 两句（从选项里藏掉）：点那句时插件自己弹窗，「是」执行 yesLine、「否」执行 noLine，原生确认流程不跑；Esc 走原生取消、回到选项。
/// ⚠️ 执行时原生按游戏自己那份对话数据核对：现造的行核对不过，改界面上那句的动作执行时也不读，所以必须走真实存在的两条句子。
static class ChoiceWindow
{
    sealed class Choice
    {
        public string Key, YesLine, NoLine;
        /// 两张图的网址（包里没有这张 = null，窗上留原生默认图）
        public string YesUrl, NoUrl;
    }

    sealed class Data
    {
        public readonly Dictionary<string, Choice> ByLine = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Choice> ByKey = new(StringComparer.Ordinal);
        public readonly HashSet<string> Branches = new(StringComparer.Ordinal);
    }

    static readonly ServerTable<Data> table = new("/visitapi/confirm", "choice windows keep the native behaviour", Parse, () => new Data());
    /// 抉择图：后台预取好的字节（网址 → 字节，建好图就丢）、取不到的网址（这次开游戏不再取）；两张表都锁 art
    static readonly Dictionary<string, byte[]> art = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> artFailed = new(StringComparer.OrdinalIgnoreCase);
    /// 建好的图（网址 → sprite，只在主线程碰）
    static readonly Dictionary<string, Sprite> sprites = new(StringComparer.OrdinalIgnoreCase);

    /// 插件弹的这一次窗：哪条、在哪个对话控制器上、是哪个窗
    static Choice flow;
    static ClientDialogController flowController;
    static TraderDialogConfirmationWindow flowWindow;
    /// 窗的上下文报了「已关闭」（另一个信号：万一关窗只是淡出、物体没隐藏）
    static bool flowClosed;
    /// 窗开着的时候亲眼见过对话屏也开着（之后对话屏没了 = 原生把对话关了，比如战局里挨打）。
    /// ⚠️ 要「窗开着时见过」才算：万一窗弹出来时原生本来就把对话屏藏起来，这个记号永远不立，窗不会被误关
    static bool screenSeen;
    static Il2CppSystem.Action onClose;
    /// 窗关掉之后要执行的那一句（yesLine / noLine），下一帧在当前页上找到它再执行
    static string pending;
    /// 插件自己正在执行的那一句，ExecuteLine 只放行它
    static string allowed;
    static int waited;
    const int MaxWaitFrames = 120;
    static Il2CppSystem.Action onAccept;
    static UnityAction onNo;
    static bool warned;

    /// 开游戏时后台取表，再把所有抉择图的字节取好
    public static void Prefetch() => Task.Run(() =>
    {
        try
        {
            var data = All();
            Plugin.L.LogInfo($"VisitAPI: {data.ByLine.Count} choice window(s) ready.");
            PrefetchArt(data);
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: choice window prefetch failed: " + e.GetBaseException().Message); }
    });

    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(WindowShowPatch), typeof(ExecuteLinePatch), typeof(RowsPatch) })
            Patch(harmony, t, "the choice window may keep the native behaviour");
    }

    // ───────────────────────── 流程 ─────────────────────────

    /// 点了带抉择窗的那句：插件自己弹窗。弹不出来就交还原生（原生照样弹窗：「是」照常，「否」退回选项）
    static bool Open(ClientDialogController dc, Choice c)
    {
        var ui = ItemUiContext.Instance;
        if (ui == null) return false;
        Reset();
        flow = c;
        flowController = dc;
        var ctx = ui.ShowTraderDialogConfirmationWindow(c.Key);
        if (ctx == null) { flow = null; return false; }
        onAccept ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(new Action(() => pending = flow?.YesLine));
        onClose ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(new Action(() => flowClosed = true));
        ctx.add_OnAccept(onAccept);
        ctx.add_OnClose(onClose);
        Plugin.L.LogInfo($"VisitAPI: choice {c.Key}: window opened by the plugin.");
        return true;
    }

    /// 我们的窗上点了「否」：记下 noLine，再照原生取消把窗关掉（窗是插件弹的，取消不会碰对话）
    static void PickNo(TraderDialogConfirmationWindow w)
    {
        pending = flow?.NoLine;
        w.Decline();
    }

    /// RaidWatcher 每帧调：插件弹的窗关掉了（是 / 否 / Esc）就收尾；对话屏先没了就关窗、什么都不执行
    public static void Tick()
    {
        if (flow == null) return;
        var w = flowWindow;
        var screen = DialogEndFallback.ScreenOpen;
        if (!screen && screenSeen) { Abandon(w); return; }
        if (!flowClosed && w != null && w.gameObject.activeInHierarchy) { screenSeen |= screen; return; }   // 窗还开着
        if (!flowClosed && w == null && ++waited < MaxWaitFrames) return;         // 窗还没弹出来（正常一帧内就有）
        Finish();
    }

    /// 窗还开着、对话屏已经被原生关了（战局里挨打 / 死了会关对话屏）：照原生取消把窗关掉，选了什么都不执行（控制器已经停了）
    static void Abandon(TraderDialogConfirmationWindow w)
    {
        var key = flow?.Key;
        Reset();
        try { if (w != null && w.gameObject.activeInHierarchy) w.Decline(); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: choice {key}: could not close the window after the dialogue closed: {e.GetBaseException().Message}"); }
        Plugin.L.LogInfo($"VisitAPI: choice {key}: the dialogue screen closed while the window was open; window closed, nothing executed.");
    }

    /// 窗关了：先给这一页解锁，再执行选中的那句（没选就到此为止，玩家可以重新点）。
    /// ⚠️ 点选项时原生先把这一页锁上（IsBlocked），本来等它自己的执行流程跑完再解；那个流程被插件接手跳过了，
    /// 不替它解对话就卡死在这一页（不能用 Esc 关、不能只发 QuitAction）。
    static void Finish()
    {
        var dc = flowController;
        var id = pending;
        var key = flow?.Key;
        Reset();
        var page = dc?.CurrentDialog;
        if (page == null) return;
        page.IsBlocked = false;
        dc.InvokeDialogBlock(false);
        if (id == null) { Plugin.L.LogInfo($"VisitAPI: choice {key}: window closed without a pick."); return; }
        var line = Find(page, id);
        if (line == null) { Plugin.L.LogWarning($"VisitAPI: choice {key}: line {id} is not on the dialogue page; nothing executed."); return; }
        allowed = id;
        try { dc.ExecuteLine(line); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: choice {key}: executing the picked line failed: {e.GetBaseException().Message}"); }
        finally { allowed = null; }
        Plugin.L.LogInfo($"VisitAPI: choice {key}: executed {id}.");
    }

    static void Reset()
    {
        UnwireNo();
        pending = null;
        waited = 0;
        flow = null;
        flowController = null;
        flowWindow = null;
        flowClosed = false;
        screenSeen = false;
    }

    /// 摘掉换到「否」按钮上的监听（窗关了 / 换下一次之前）：留着的话，之后原版的抉择窗点「否」会多跑一次取消
    static void UnwireNo()
    {
        var w = flowWindow;
        if (w == null || onNo == null) return;
        try { w.CancelButton?.OnClick?.RemoveListener(onNo); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: choice: could not take our \"No\" listener off the window: " + e.GetBaseException().Message); }
    }

    /// 拦下了一条去路（数字快捷键点到藏着的那两行）：像 Finish 一样给这一页解锁，否则对话卡死在这一页。
    /// 插件的窗开着时不动（关窗时 Finish 会解）；页没锁着也不动。
    static void UnblockSkipped(ClientDialogController dc)
    {
        if (flow != null) return;
        try
        {
            var page = dc?.CurrentDialog;
            if (page == null || !page.IsBlocked) return;
            page.IsBlocked = false;
            dc.InvokeDialogBlock(false);
            Plugin.L.LogInfo("VisitAPI: choice: a hidden branch line was picked directly; skipped it and unlocked the page.");
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: choice: could not unlock the page after skipping a branch line: " + e.GetBaseException().Message); }
    }

    static BaseTraderDialogLine Find(BaseTraderDialog page, string id)
    {
        foreach (var l in page.Lines)
            if (l?.Template != null && l.Template.Id.ToString() == id) return l;
        return null;
    }

    // ───────────────────────── 窗的样子 ─────────────────────────

    /// 窗刚弹出来：是我们的键就换图换字（插件弹的那一次用它自己那条，两个包同键不串）；是插件弹的那一次，再把「否」按钮换成我们的
    static void Dress(TraderDialogConfirmationWindow w, string key)
    {
        Choice choice = null;
        if (flow != null && flow.Key == key) choice = flow;
        else All().ByKey.TryGetValue(key, out choice);
        if (choice == null) return;   // 原生自己的抉择窗，一律不动
        var yes = SpriteFor(choice.YesUrl);
        var no = SpriteFor(choice.NoUrl);
        if (yes != null && w._leftImage != null) w._leftImage.sprite = yes;
        if (no != null && w._rightImage != null) w._rightImage.sprite = no;
        if (w._confirmationText != null) w._confirmationText.text = Text(key);
        if (flow == null || flow.Key != key) return;
        flowWindow = w;
        RewireNo(w);
    }

    /// 原生每次弹窗都给「否」按钮现挂一个取消监听（没有持久监听），整个换成我们的
    static void RewireNo(TraderDialogConfirmationWindow w)
    {
        var button = w.CancelButton;
        if (button?.OnClick == null) return;
        var window = w;
        onNo = DelegateSupport.ConvertDelegate<UnityAction>(new Action(() =>
        {
            try { PickNo(window); }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: choice: \"No\" failed: " + e.GetBaseException().Message); }
        }));
        button.OnClick.RemoveAllListeners();
        button.OnClick.AddListener(onNo);
    }

    /// 问题文字：文案键翻成当前语言（内容包 locales 里有），翻不出来就显示键本身
    static string Text(string key)
    {
        try
        {
            var s = key.Localized();
            return string.IsNullOrEmpty(s) ? key : s;
        }
        catch { return key; }
    }

    /// 网址 → 抉择图（主线程建、按网址缓存）；没网址 / 取不到 / 不是图回 null（窗上留原生默认图）
    static Sprite SpriteFor(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (sprites.TryGetValue(url, out var cachedSprite) && cachedSprite != null) return cachedSprite;
        var bytes = ArtBytes(url);
        if (bytes == null) return null;
        lock (art) art.Remove(url);   // 建好就丢，字节不再占内存
        // ⚠️ 三个参数的 LoadImage 是 interop 补出来的、一调就抛：用两个参数那个，再 Apply 丢掉内存里那份像素
        var tex = new Texture2D(2, 2);
        if (!ImageConversion.LoadImage(tex, bytes))
        {
            UnityEngine.Object.Destroy(tex);
            lock (art) artFailed.Add(url);
            Plugin.L.LogWarning($"VisitAPI: choice picture {url} is not a readable image.");
            return null;
        }
        tex.Apply(false, true);
        // ⚠️ 必须 HideAndDontSave：只有托管这边引用，不标的话原生出局时的 UnloadUnusedAssets 会把它收掉
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sprite = Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), new Vector2(0.5f, 0.5f));
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return sprites[url] = sprite;
    }

    /// 一张抉择图的字节：预取好的直接给，还没取过就当场取一次（⚠️ GetData 会卡住调用的线程）；取不到的记下、报一次、不再取
    static byte[] ArtBytes(string url)
    {
        lock (art)
        {
            if (art.TryGetValue(url, out var have)) return have;
            if (artFailed.Contains(url)) return null;
        }
        byte[] bytes = null;
        var why = "empty";
        try { bytes = RequestHandler.GetData(url); }
        catch (Exception e) { why = e.GetBaseException().Message; }
        var ok = bytes != null && bytes.Length > 0;
        lock (art)
        {
            if (ok) art[url] = bytes;
            else if (artFailed.Add(url)) Plugin.L.LogWarning($"VisitAPI: choice picture {url} could not be fetched, the window keeps the native picture: {why}.");
        }
        return ok ? bytes : null;
    }

    /// 后台把表里所有抉择图的字节取好（按网址存），弹窗时不用等
    static void PrefetchArt(Data data)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in data.ByKey.Values) AddUrls(urls, c);
        foreach (var c in data.ByLine.Values) AddUrls(urls, c);
        var n = 0;
        foreach (var url in urls) if (ArtBytes(url) != null) n++;
        if (urls.Count > 0) Plugin.L.LogInfo($"VisitAPI: {n} of {urls.Count} choice picture(s) fetched.");
    }

    static void AddUrls(HashSet<string> urls, Choice c)
    {
        if (!string.IsNullOrEmpty(c.YesUrl)) urls.Add(c.YesUrl);
        if (!string.IsNullOrEmpty(c.NoUrl)) urls.Add(c.NoUrl);
    }

    /// 选项列表画完以后，把两条去路那两行藏掉
    static void HideBranchRows(TraderDialogWindow window)
    {
        var rows = window?.rowsSpawned;
        if (rows == null) return;
        var branches = All().Branches;
        if (branches.Count == 0) return;
        foreach (var row in rows)
        {
            var id = row?._dialogLine?.Template?.Id.ToString();
            if (id != null && branches.Contains(id) && row.gameObject.activeSelf) row.gameObject.SetActive(false);
        }
    }

    // ───────────────────────── 数据 ─────────────────────────

    /// 抉择窗表；还没取到时是空的（取法见 ServerTable）
    static Data All() => table.Get();

    /// 读 `/visitapi/confirm` 的回包：台词 id → { key, yesLine, noLine, yesUrl, noUrl, … }；读不动读到多少算多少
    static Data Parse(string json)
    {
        var data = new Data();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d)) root = d;
            if (root.ValueKind != JsonValueKind.Object) return data;
            foreach (var line in root.EnumerateObject())
                Add(data, line.Name, line.Value);
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/confirm; choice windows keep the native behaviour: " + e.GetBaseException().Message); }
        return data;
    }

    static void Add(Data data, string lineId, JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return;
        var c = new Choice { Key = Str(e, "key"), YesLine = Str(e, "yesLine"), NoLine = Str(e, "noLine"), YesUrl = Str(e, "yesUrl"), NoUrl = Str(e, "noUrl") };
        if (string.IsNullOrEmpty(c.Key)) return;
        data.ByKey.TryAdd(c.Key, c);
        if (c.YesLine == null) return;   // 老数据没有两条去路：只换图换字，流程照原生
        data.ByLine[lineId] = c;
        data.Branches.Add(c.YesLine);
        if (c.NoLine != null) data.Branches.Add(c.NoLine);
    }

    // ───────────────────────── 补丁 ─────────────────────────

    [HarmonyPatch(typeof(TraderDialogConfirmationWindow), nameof(TraderDialogConfirmationWindow.Show), new[] { typeof(string) })]
    static class WindowShowPatch
    {
        static void Postfix(TraderDialogConfirmationWindow __instance, string selectionKey)
        {
            try
            {
                if (!string.IsNullOrEmpty(selectionKey)) Dress(__instance, selectionKey);
            }
            catch (Exception e)
            {
                if (warned) return;
                warned = true;
                Plugin.L.LogWarning("VisitAPI: could not dress the choice window: " + e.GetBaseException().Message);
            }
        }
    }

    /// 点那句选项 → 插件弹窗、原生不跑；两条去路只放行插件自己执行的那一次
    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.ExecuteLine))]
    static class ExecuteLinePatch
    {
        static bool Prefix(ClientDialogController __instance, BaseTraderDialogLine line, ref Il2CppSystem.Threading.Tasks.Task __result)
        {
            try
            {
                var id = line?.Template?.Id.ToString();
                if (id == null) return true;
                var data = All();
                if (data.Branches.Contains(id) && id != allowed)
                {
                    __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
                    UnblockSkipped(__instance);
                    return false;
                }
                if (!data.ByLine.TryGetValue(id, out var c) || !Open(__instance, c)) return true;
                __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
                return false;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("VisitAPI: choice: could not take over the line, running it natively: " + e.GetBaseException().Message);
                flow = null;
                return true;
            }
        }
    }

    [HarmonyPatch]
    static class RowsPatch
    {
        /// ⚠️ 选项列表画完的两处。不能挂 HideUnusedRows：它被内联进了 AssemblePlayerRows，挂上也永远不会跑
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(TraderDialogWindow), nameof(TraderDialogWindow.RenderLines));
            yield return AccessTools.Method(typeof(TraderDialogWindow), nameof(TraderDialogWindow.RenderPaginatedLines));
        }

        static void Postfix(TraderDialogWindow __instance)
        {
            try { HideBranchRows(__instance); }
            catch (Exception e)
            {
                if (warned) return;
                warned = true;
                Plugin.L.LogWarning("VisitAPI: could not hide the choice branch rows: " + e.GetBaseException().Message);
            }
        }
    }
}
