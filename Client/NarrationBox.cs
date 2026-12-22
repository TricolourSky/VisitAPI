using System;
using EFT.Dialogs;
using EFT.UI;
using Il2CppInterop.Runtime;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace VisitAPI.Client;

/// 旁白框：`>` 旁白显示在游戏自己的字幕框样式里，对话框先藏起来，点击 / 空格 / 回车继续（原生对话没有旁白框：旁白挂在「Storyteller」名下，会被当成没名字没头像的普通 NPC 显示）。
/// 编译器给每句旁白和跟在后面的「下一步」打 narrate 标记（MediaSource）；TraderDialogWindow.Redraw 之后看当前这一屏：
/// 是旁白 → 复制一份原生字幕框放到最上层、填上这句、藏起对话框，玩家点一下就替他执行「下一步」；不是旁白 → 收起字幕框、对话框照常。
public static class NarrationBox
{
    /// 刚换到这一句时的点击不算（秒）：触发上一步的点击和这一句的出现常在同一帧，不拦就会连跳两句
    const float ArmDelay = 0.25f;

    static GameObject root;                       // 全屏一层：吃掉点击 + 字幕框
    static TMP_Text text;
    static TraderDialogWindow hidden;             // 被我们藏起来的对话框
    static CanvasGroup faded;                     // 被我们压成全透明的对话框 CanvasGroup（对话框自带的那个）
    static ClientDialogController controller;
    static BaseTraderDialogLine pending;          // 点一下要执行的「下一步」
    static float armAt;
    static bool broken;                           // 出过错就这段对话退回原生显示（Hide 时清掉，下一段对话再试），绝不能把对话卡住

    /// 旁白框正显示着（这期间对话框是我们故意藏起来的，背景层不能跟着收）
    internal static bool Active => root != null && root.activeSelf;

    /// TraderDialogWindow.Redraw 之后调：判断当前屏是不是旁白，是就显示旁白框、否则收起。
    public static void OnRedraw(TraderDialogWindow window, BaseTraderDialog dialog)
    {
        if (broken || window == null || dialog == null) { Leave(); return; }
        try
        {
            BaseTraderDialogLine npcNarration = null, onlyPlayer = null;
            var players = 0;
            foreach (var line in DialogueBackdrop.Lines(dialog))
            {
                if (line == null || !line.IsActiveAndInteractive) continue;
                var narrate = IsNarration(line.Template?.Id.ToString());
                if (line.DialogSide == EDialogSide.Npc) { if (narrate) npcNarration = line; continue; }
                players++;
                onlyPlayer = narrate ? line : null;
            }

            var ctrl = window.dialogController;
            if (players == 1 && onlyPlayer != null)
                // 旁白后面的「下一步」：这时屏幕上该显示的是刚说完的那句旁白
                Show(window, ctrl, TextOf(ctrl?.LastNpcLine) ?? window._traderText?.text, onlyPlayer);
            else if (players == 0 && npcNarration != null)
                // 旁白本身刚出来、「下一步」还没到：先显示，点击等「下一步」出现了才算
                Show(window, ctrl, TextOf(npcNarration), null);
            else
                Leave();
        }
        catch (Exception e)
        {
            broken = true;
            Plugin.L.LogWarning("VisitAPI: narration box failed, falling back to the plain dialogue window: " + e);
            Leave();
        }
    }

    /// 每帧调（RaidWatcher）：压住对话框、等玩家点击。
    public static void Tick()
    {
        if (root == null || !root.activeSelf) return;
        // 原生每次重绘都会先把对话框显示出来，旁白期间一直压着
        Conceal(hidden);
        if (pending == null || controller == null || Time.unscaledTime < armAt) return;

        bool pressed;
        try
        {
            pressed = Input.GetMouseButtonDown(0) || Input.GetKeyDown(KeyCode.Space)
                   || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
        }
        catch { return; }
        if (!pressed) return;

        var line = pending;
        pending = null;
        armAt = Time.unscaledTime + ArmDelay;
        try { controller.ExecuteLine(line); }
        catch (Exception e)
        {
            broken = true;
            Plugin.L.LogWarning("VisitAPI: could not continue the narration, showing the plain dialogue window: " + e.GetBaseException().Message);
            Leave();
        }
    }

    /// 每帧最后再压一次（RaidWatcher 的 LateUpdate）：原生在我们之后（协程 / 异步续体）又把对话框打开的话，在这一帧画出来之前收回去。
    public static void LateTick()
    {
        if (root == null || !root.activeSelf) return;
        Conceal(hidden);
    }

    /// 对话结束：整个拆掉。对话框不用打开（界面已经关了），但透明度要还回去 —— 这个对话框是常驻的，下一段对话还用它。
    public static void Hide()
    {
        Reveal();
        pending = null;
        controller = null;
        hidden = null;
        text = null;
        broken = false;
        if (root != null) Object.Destroy(root);
        root = null;
    }

    /// 藏对话框：关掉它，同时把它自带的 CanvasGroup 压成全透明。
    /// ⚠️ 只关不压不行：原生会在 Redraw 后置补丁之后（同一帧稍后或接下来几帧）再把它打开，每段旁白开头会闪两三帧；压成透明后再被打开也看不见。
    static void Conceal(TraderDialogWindow window)
    {
        if (window == null) return;
        var go = window.gameObject;
        if (faded != null && faded.gameObject != go) Reveal();   // 换了个对话框：先把上一个还回去
        if (faded == null) faded = go.GetComponent<CanvasGroup>();
        if (faded != null && faded.alpha != 0f) faded.alpha = 0f;
        if (go.activeSelf) go.SetActive(false);
    }

    /// 透明度还回去（原生平时就是 1）。
    static void Reveal()
    {
        if (faded == null) return;
        try { faded.alpha = 1f; } catch { }
        faded = null;
    }

    // ─────────────────────────────────────────────────────────

    static bool IsNarration(string lineId) => lineId != null && MediaSource.TryGet(lineId, out var m) && m.Narrate;

    static string TextOf(BaseTraderDialogLine line)
    {
        try { return line?.LineTextConstructor?.GetDialogLine(); }
        catch { return null; }
    }

    static void Show(TraderDialogWindow window, ClientDialogController ctrl, string value, BaseTraderDialogLine next)
    {
        // 没地方放字幕框就别藏对话框 —— 宁可显示成对话框，也不能让玩家看不到字
        if (ctrl == null || !EnsureRoot(window)) { Leave(); return; }

        text.text = value ?? string.Empty;
        root.transform.SetAsLastSibling();        // 压在背景层上面；对话框反正藏着
        root.SetActive(true);
        controller = ctrl;
        hidden = window;
        Conceal(window);
        if (next == null || pending == null || next.Pointer != pending.Pointer) armAt = Time.unscaledTime + ArmDelay;
        pending = next;
    }

    static void Leave()
    {
        pending = null;
        if (root != null) root.SetActive(false);
        Reveal();
        if (hidden != null && !hidden.gameObject.activeSelf) hidden.gameObject.SetActive(true);
        hidden = null;
    }

    static bool EnsureRoot(TraderDialogWindow window)
    {
        if (root != null) return true;
        var host = DialogueBackdrop.HostOf(window);
        if (host == null) return false;

        root = new GameObject();
        root.name = "VisitAPI.NarrationBox";
        var rect = root.AddComponent<RectTransform>();
        root.transform.SetParent(host, false);
        DialogueBackdrop.Stretch(rect);
        // 全屏透明一层吃掉点击：旁白期间点哪儿都是「继续」，别点穿到后面的界面上
        var blocker = root.AddComponent<Image>();
        blocker.color = new Color(0f, 0f, 0f, 0f);
        blocker.raycastTarget = true;

        if (!CloneNativeBox() && !BuildBox(window))
        {
            Object.Destroy(root);
            root = null;
            return false;
        }
        return true;
    }

    /// 复制一份原生字幕框（Preloader UI/UIContext/SubtitlesController/SubtitlesView）：先放在关着的物体底下复制、拆掉 SubtitlesView 脚本再挪过来。
    /// ⚠️ 必须拆脚本：只要它的样子，不要它的逻辑（它会去订阅全局字幕事件）。
    static bool CloneNativeBox()
    {
        SubtitlesView template = null;
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<SubtitlesView>()))
        {
            var v = o.TryCast<SubtitlesView>();
            if (v == null) continue;
            template ??= v;
            if (v.transform.parent != null && v.transform.parent.name == "SubtitlesController") { template = v; break; }
        }
        if (template == null) return false;

        var holder = new GameObject();
        holder.SetActive(false);
        var box = Object.Instantiate(template.gameObject, holder.transform, false);
        var script = box.GetComponent<SubtitlesView>();
        if (script != null) Object.DestroyImmediate(script);
        box.transform.SetParent(root.transform, false);
        Object.Destroy(holder);

        box.name = "Box";
        box.SetActive(true);
        Place(box.GetComponent<RectTransform>());
        text = box.GetComponentInChildren<TMP_Text>(true);
        if (text == null) { Object.Destroy(box); return false; }
        text.raycastTarget = false;
        return true;
    }

    /// 找不到原生字幕框时的替补：同样的位置、底色和字色，字体借对话框的。
    static bool BuildBox(TraderDialogWindow window)
    {
        var box = new GameObject();
        box.name = "Box";
        var rect = box.AddComponent<RectTransform>();
        box.transform.SetParent(root.transform, false);
        Place(rect);
        rect.sizeDelta = new Vector2(800f, 80f);
        var bg = box.AddComponent<Image>();
        bg.color = new Color(0f, 0f, 0f, 0.7f);
        bg.raycastTarget = false;
        var layout = box.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(16, 16, 12, 12);
        layout.childControlWidth = true;
        layout.childControlHeight = true;
        box.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var label = new GameObject();
        label.name = "Text";
        label.AddComponent<RectTransform>();
        label.transform.SetParent(box.transform, false);
        var t = label.AddComponent<TextMeshProUGUI>();
        if (window._traderText != null) t.font = window._traderText.font;
        t.fontSize = 18f;
        t.color = new Color(0.843f, 0.851f, 0.851f, 1f);
        t.raycastTarget = false;
        text = t;
        return true;
    }

    static void Place(RectTransform r)
    {
        if (r == null) return;
        r.anchorMin = new Vector2(0.5f, 0f);
        r.anchorMax = new Vector2(0.5f, 0f);
        r.pivot = new Vector2(0.5f, 0f);
        r.anchoredPosition = new Vector2(0f, 100f);
    }
}
