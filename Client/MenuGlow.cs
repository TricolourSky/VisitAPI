using UnityEngine;

namespace VisitAPI.Client;

/// PvE 菜单顶上那盏青色的光（Environment UI/Common/Glow Canvas/TopGlowPve）：它在单独的画布「Glow Canvas」上，排序 3，比对话所在的 Common UI 高，会盖在对话背景上面。
/// 对话背景显示期间把这块画布关掉（只关 Canvas 组件，不动物体），背景收起时还原。由 DialogueBackdrop 调。
static class MenuGlow
{
    const string CanvasName = "Glow Canvas";

    static Canvas glow;
    static bool wasEnabled;
    static bool suppressed;
    /// 这次背景显示期间已经找过、没找到：别每帧扫一遍全场画布；背景收起（Suppress(false)）后下次显示再找
    static bool missing;

    public static void Suppress(bool on)
    {
        if (!on) missing = false;
        if (on == suppressed) return;
        if (on)
        {
            if (missing) return;
            glow = glow != null ? glow : Find();
            if (glow == null) { missing = true; return; }
            wasEnabled = glow.enabled;
            glow.enabled = false;
            suppressed = true;
            return;
        }
        if (glow != null) glow.enabled = wasEnabled;
        suppressed = false;
    }

    static Canvas Find()
    {
        foreach (var c in Object.FindObjectsOfType<Canvas>(true))
            if (c != null && c.name == CanvasName) return c;
        return null;
    }
}
