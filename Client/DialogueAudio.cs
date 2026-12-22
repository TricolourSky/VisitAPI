using System;
using System.Collections.Generic;
using EFT.Dialogs;
using EFT.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;
using static VisitAPI.Client.Shared;   // Patch：挂补丁

namespace VisitAPI.Client;

/// 对话里的台词语音和 BGM：原生语音靠 3D 商人身上的口型包、music 只有事件对话屏放，2D 对话屏都没有，所以插件放（音量走游戏自己的混音组）。
/// 语音来自 `.dlg` 的 `audio x`（media 表）或包商人原生对话每句的 lipSyncs，两样都有用 media，新的一句有语音才打断旧的；BGM 挂在节点第一句上，换曲才从头放，放时主菜单音乐暂停。
/// 收尾：StopDialog / 对话屏 Close / 对话屏没了超过 1 秒，音源停、解出来的声音销毁、主菜单音乐恢复。原版商人的台词不碰。
/// ⚠️ 不能在 StartDialog 收尾：跨剧本跳转走它，BGM 会被掐。
static class DialogueAudio
{
    const string Scope = "dialogue";
    /// 对话屏没了多久算对话结束（兜底：没走 StopDialog / Close 的路）
    const float ScreenGrace = 1f;

    /// 排着队等放的一段语音
    sealed class Cue
    {
        public string Name;
        public float At;
        public float Volume;
        public AudioClip Clip;
    }

    static GameObject host;
    static AudioSource voice, music;
    static readonly List<Cue> cues = new();
    /// 上一次放过语音的那一句（台词 id）。玩家点了任何一行就清，绕回同一句会重播
    static string lastLine;
    /// BGM：想放的（还在取）/ 正在放的（网址）
    static string bgmWant, bgmPlaying;
    /// 我们暂停了的主菜单音乐（对话结束要恢复）
    static bool pausedMenu;
    static AudioSource pausedShop;
    static float screenGoneAt = -1f;
    static AudioMixerGroup traderVoice;
    static bool searchedVoiceGroup;

    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(RedrawPatch), typeof(ExecutePatch), typeof(StopPatch), typeof(ClosePatch) })
            Patch(harmony, t, "dialogue voices / music may not play or stop");
    }

    // ───────────────────────── 这一屏 ─────────────────────────

    /// 这一屏画出来了：NPC 那一句（旁白也算 NPC 那边）有语音就放；它的 media 带 BGM 就换曲
    static void OnRedraw(BaseTraderDialog dialog)
    {
        var line = NpcLine(dialog);
        if (line == null) return;
        var id = line.Template?.Id.ToString();
        MediaSource.TryGet(id, out var media);
        if (media?.Bgm != null) WantBgm(media.BgmUrl, media.Bgm);
        if (id == null || id == lastLine) return;
        lastLine = id;
        cues.Clear();   // 上一句还没放出来的作废（换句了）；已经在放的不打断：新的一句有语音才打断
        if (media?.Voice != null) Say(new[] { (media.VoiceUrl, media.Voice, 0f, 1f) });
        else SayLipSyncs(line, dialog);
    }

    static BaseTraderDialogLine NpcLine(BaseTraderDialog dialog)
    {
        foreach (var line in DialogueBackdrop.Lines(dialog))
            if (line != null && line.IsActiveAndInteractive && line.DialogSide == EDialogSide.Npc) return line;
        return null;
    }

    /// 包商人的原生 lipSyncs：每段 Key = 包里 voice\商人id\ 下的文件名（去扩展名），Start 秒后放，音量照它
    static void SayLipSyncs(BaseTraderDialogLine line, BaseTraderDialog dialog)
    {
        var lips = line.Template?.AnimationData?.lipSyncKeysWithParams;
        if (lips == null || lips.Count == 0) return;
        var trader = SpeakerOf(line, dialog);
        if (trader == null || !VisitPatches.IsCustom(trader)) return;
        var parts = new List<(string, string, float, float)>();
        for (var i = 0; i < lips.Count; i++)
        {
            var lip = lips[i];
            if (lip == null || string.IsNullOrEmpty(lip.Key)) continue;
            parts.Add((PackAudio.VoiceRoute(trader, lip.Key), null, lip.Start, lip.Volume > 0f ? lip.Volume : 1f));
        }
        if (parts.Count > 0) Say(parts);
    }

    /// 说这句的商人：台词自己记着的（一段对话里可以有别的商人插话），没有就是这段对话的商人
    static string SpeakerOf(BaseTraderDialogLine line, BaseTraderDialog dialog)
    {
        try
        {
            var own = line.Template?.TraderId;
            if (own != null && own.HasValue) return own.Value.ToString();
            return dialog.TryCast<DynamicTraderDialog>()?.Template?.MainTrader.ToString();
        }
        catch { return null; }
    }

    /// 这一句有语音：一段段按网址去取（Name 只写日志）；到点由 Tick 放（打断正在放的）
    static void Say(IEnumerable<(string Route, string Name, float Start, float Volume)> parts)
    {
        var now = Time.unscaledTime;
        foreach (var (route, name, start, volume) in parts)
        {
            var cue = new Cue { Name = name ?? route, At = now + Mathf.Max(0f, start), Volume = volume };
            cues.Add(cue);
            PackAudio.Get(route, name, Scope, clip => cue.Clip = clip);
        }
    }

    // ───────────────────────── 放 ─────────────────────────

    /// 每帧（RaidWatcher，菜单里也跑）：到点的语音放出来；对话屏没了（没走 StopDialog / Close 的路）也收
    internal static void Tick()
    {
        if (cues.Count > 0) PlayDueCue();
        if (!Active() || DialogEndFallback.ScreenOpen) { screenGoneAt = -1f; return; }
        if (screenGoneAt < 0f) { screenGoneAt = Time.unscaledTime; return; }
        if (Time.unscaledTime - screenGoneAt < ScreenGrace) return;
        Plugin.L.LogInfo("VisitAPI: the dialogue screen is gone, dialogue voice / music stopped.");
        Hide();
    }

    static bool Active() => cues.Count > 0 || pausedMenu || pausedShop != null || bgmPlaying != null || (voice != null && voice.isPlaying);

    /// 到点、而且解好了的那一段里最晚的那段（一句好几段时后面的盖前面的）；它和比它早的都算放过了
    static void PlayDueCue()
    {
        Cue due = null;
        foreach (var c in cues)
            if (c.Clip != null && c.At <= Time.unscaledTime && (due == null || c.At > due.At)) due = c;
        if (due == null || !EnsureSources()) return;
        cues.RemoveAll(c => c.At <= due.At);
        voice.Stop();
        voice.clip = due.Clip;
        voice.loop = false;
        voice.volume = Mathf.Clamp01(due.Volume * Plugin.VoiceVolume.Value);
        voice.outputAudioMixerGroup = VoiceGroup();
        voice.Play();
        Plugin.L.LogInfo($"VisitAPI: voice {due.Name} playing ({due.Clip.length:0.0} s).");
    }

    /// 节点写了 BGM：和正在放的是同一首（同一个网址）就不动（绕回同一首不重开），否则去取，取到了从头放；没网址的取不了（PackAudio 报一次）
    static void WantBgm(string url, string name)
    {
        if (url != null && string.Equals(url, bgmPlaying, StringComparison.OrdinalIgnoreCase)) { bgmWant = null; return; }
        if (url != null && string.Equals(url, bgmWant, StringComparison.OrdinalIgnoreCase)) return;
        bgmWant = url;
        PackAudio.Get(url, name, Scope, clip =>
        {
            if (string.Equals(bgmWant, url, StringComparison.OrdinalIgnoreCase)) PlayBgm(url, name, clip);
        });
    }

    static void PlayBgm(string url, string name, AudioClip clip)
    {
        if (!EnsureSources()) return;
        bgmWant = null;
        bgmPlaying = url;
        music.Stop();
        music.clip = clip;
        music.loop = true;
        music.volume = Mathf.Clamp01(Plugin.BgmVolume.Value);
        music.outputAudioMixerGroup = PackAudio.Group("music");
        music.Play();
        PauseMenuMusic();
        Plugin.L.LogInfo($"VisitAPI: bgm {name ?? url} playing (looping, {clip.length:0.0} s).");
    }

    /// 两个常驻音源（都是 2D）。⚠️ 要无参 GameObject 构造 + HideAndDontSave + DontDestroyOnLoad，同 Plugin.AttachWatcher
    static bool EnsureSources()
    {
        if (host != null && voice != null && music != null) return true;
        try
        {
            if (host != null) Object.Destroy(host);
            host = new GameObject();
            host.name = "VisitAPI.DialogueAudio";
            host.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(host);
            voice = host.AddComponent<AudioSource>();
            music = host.AddComponent<AudioSource>();
            voice.playOnAwake = music.playOnAwake = false;
            voice.spatialBlend = music.spatialBlend = 0f;
            return true;
        }
        catch (Exception e)
        {
            Shared.WarnOnce("dialogue-sources", "could not create the dialogue audio sources: " + e.GetBaseException().Message);
            return false;
        }
    }

    // ───────────────────────── 混音组 / 主菜单音乐 ─────────────────────────

    /// 语音挂哪个组：原版商人说话那组（每场对话最多找一次）；找不到用「界面」
    static AudioMixerGroup VoiceGroup()
    {
        if (traderVoice != null) return traderVoice;
        if (!searchedVoiceGroup)
        {
            searchedVoiceGroup = true;
            traderVoice = FindTraderVoiceGroup();
            if (traderVoice != null)
            {
                Plugin.L.LogInfo($"VisitAPI: dialogue voices use the native trader voice mixer group '{traderVoice.name}'.");
                return traderVoice;
            }
            Shared.WarnOnce("dialogue-voice-group", $"the native trader voice mixer group '{TraderVoiceGroup}' was not found, dialogue voices use the interface mixer group.");
        }
        return PackAudio.Group("ui");
    }

    /// 原版商人说话的那个混音组名（主混音器 MasterMixer 里）
    const string TraderVoiceGroup = "NPC";

    /// 按名字从主混音器找原版商人说话的「NPC」组（借「界面」组拿到混音器，不用先进原版房间；商人头上的 Head_audiosource 挂的就是它）。
    /// ⚠️ 「NPC」底下还挂着别的组（按名字匹配会连 VehicleInSpeech 一起出来），只认名字正好是它的那个。
    static AudioMixerGroup FindTraderVoiceGroup()
    {
        try
        {
            var found = PackAudio.Group("ui")?.audioMixer?.FindMatchingGroups(TraderVoiceGroup);
            if (found != null)
                foreach (var g in found)
                    if (g != null && g.name == TraderVoiceGroup) return g;
        }
        catch (Exception e) { Shared.WarnOnce("dialogue-voice-find", "looking for the native trader voice mixer group failed: " + e.GetBaseException().Message); }
        return null;
    }

    /// BGM 响的时候暂停主菜单音乐：只停真在放的、记下来，对话结束恢复（藏身处 / 战局没有主菜单音乐，不碰）。
    /// 背景音乐走原生 PauseMenuBackgroundMusic；商人页的商店音乐原生没有暂停接口，直接暂停音源、恢复时接着放。
    static void PauseMenuMusic()
    {
        if (pausedMenu || pausedShop != null) return;
        try
        {
            if (!GUISounds.Exist(out var g) || g == null) return;
            if (g._backgroundMusicAudioSource?.isPlaying == true) { g.PauseMenuBackgroundMusic(); pausedMenu = true; }
            var shop = g._shopMusicAudioSource;
            if (shop != null && shop.isPlaying) { shop.Pause(); pausedShop = shop; }
            if (pausedMenu || pausedShop != null) Plugin.L.LogInfo("VisitAPI: main menu music paused while the dialogue music plays.");
        }
        catch (Exception e) { Shared.WarnOnce("dialogue-menu-pause", "could not pause the main menu music: " + e.GetBaseException().Message); }
    }

    static void ResumeMenuMusic()
    {
        if (!pausedMenu && pausedShop == null) return;
        try
        {
            if (pausedMenu && GUISounds.Exist(out var g) && g != null) g.ResumeMenuBackgroundMusic();
            if (pausedShop != null) pausedShop.UnPause();
            Plugin.L.LogInfo("VisitAPI: main menu music resumed.");
        }
        catch (Exception e) { Shared.WarnOnce("dialogue-menu-resume", "could not resume the main menu music: " + e.GetBaseException().Message); }
        pausedMenu = false;
        pausedShop = null;
    }

    // ───────────────────────── 收尾 ─────────────────────────

    /// 对话结束：两个音源停、排着的作废、这场对话解出来的声音全部销毁、主菜单音乐恢复
    internal static void Hide()
    {
        cues.Clear();
        lastLine = null;
        bgmWant = bgmPlaying = null;
        screenGoneAt = -1f;
        searchedVoiceGroup = false;
        if (voice != null) { voice.Stop(); voice.clip = null; }
        if (music != null) { music.Stop(); music.clip = null; }
        ResumeMenuMusic();
        PackAudio.Release(Scope);
    }

    [HarmonyPatch(typeof(TraderDialogWindow), nameof(TraderDialogWindow.Redraw))]
    static class RedrawPatch
    {
        static void Postfix(BaseTraderDialog dialog)
        {
            try { if (dialog != null) OnRedraw(dialog); }
            catch (Exception e) { Shared.WarnOnce("dialogue-redraw", "dialogue voice / music failed (the dialogue itself is unaffected): " + e.GetBaseException().Message); }
        }
    }

    /// 玩家点了任何一行（旁白框替他点「下一步」也算）：清掉「上一句」，绕回同一句会重播
    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.ExecuteLine))]
    static class ExecutePatch
    {
        static void Prefix() => lastLine = null;
    }

    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.StopDialog))]
    static class StopPatch
    {
        static void Postfix()
        {
            try { Hide(); }
            catch (Exception e) { Shared.WarnOnce("dialogue-stop", "stopping the dialogue sound failed: " + e.GetBaseException().Message); }
        }
    }

    /// 对话屏关掉（含切去商店 / 任务页那条路，不走 StopDialog）
    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ClosePatch
    {
        static void Postfix()
        {
            try { Hide(); }
            catch (Exception e) { Shared.WarnOnce("dialogue-close", "stopping the dialogue sound failed: " + e.GetBaseException().Message); }
        }
    }
}
