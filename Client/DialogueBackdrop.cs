using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using EFT.Dialogs;
using EFT.UI;
using Il2CppInterop.Runtime;
using SPTushonka.Common.Http;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace VisitAPI.Client;

/// 对话背景：在对话窗口正后方垫一层全屏的图片或视频（原生 2D 对话屏没有图片面板，局内的媒体呈现器我们的对话点也没有，所以插件画）。
/// Redraw 之后按当前 NPC 那句的台词 id 查 MediaSource，StopDialog 时整个拆掉；图片在后台取、主线程只解 PNG / JPG；视频先读本机包里那份，读不到按网址下到 BepInEx\cache\VisitAPI\video\包\（VideoPlayer 要文件路径），下载期间海报顶着。
/// 载了作者自制 3D 场景时，这一层贴场景相机的贴图（DialogueScene），整场对话不按台词换图。
public static class DialogueBackdrop
{
    static GameObject root;
    static TraderDialogWindow window;            // 背景跟着这个对话窗口走：它不显示了背景也收
    static RawImage picture;
    static AspectRatioFitter fitter;
    static VideoPlayer video;
    static RenderTexture videoTarget;
    static bool videoStarted;
    static bool videoPrepareRequested;
    static float videoAskedAt;
    static string showing;                       // 现在显示的是哪个（按网址认：两个包同名的图不串；同一个就不重复加载）
    /// 显示的是 3D 场景的画面（贴图归 DialogueScene，这里不销毁）
    const string SceneKey = "<scene>";            // 网址 / 路径里不会有尖括号，不会和图片 / 视频撞
    static readonly Dictionary<string, Texture2D> textures = new(StringComparer.OrdinalIgnoreCase);
    /// 图片：这次开游戏取到的字节（网址 → 字节；对话结束只销毁贴图，同一张图不再取）、正在后台取的（网址 → 任务 + 文件名）
    static readonly Dictionary<string, byte[]> imageBytes = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (Task<byte[]> Task, string Name)> imageFetches = new(StringComparer.OrdinalIgnoreCase);
    /// 图还在后台取、先保持上一张等它的那一条（取到了 Tick 里换上）
    static LineMedia waitingImage;
    /// 这次开游戏取不到的网址（图片 / 视频）：不再取，SPT 客户端取不到会连试 4 次、每次一条红字
    static readonly HashSet<string> failed = new(StringComparer.OrdinalIgnoreCase);
    /// 视频：这次开游戏按网址下好的（网址 → 缓存里的文件）、正在后台下的（网址 → 下完存下的路径）、海报顶着等它下完的那一条
    static readonly Dictionary<string, string> videoFiles = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, Task<string>> downloads = new(StringComparer.OrdinalIgnoreCase);
    static LineMedia waiting;
    static bool warnedLookup;

    /// 最近一次对话窗口重绘（带着对话）的帧号。访问载入屏要等对话第一次画出来再收，见 VisitLoading
    internal static int RedrawFrame { get; private set; } = -1;
    /// 这次对话配了背景（背景层已经建了）
    internal static bool HasBackdrop => root != null;
    /// 背景已经有画面了：图片 / 视频海报显示着，或者视频已经开播（没海报的视频准备好之前只有黑底，不算）
    internal static bool Settled => root != null && root.activeInHierarchy && picture != null && picture.enabled;

    /// TraderDialogWindow.Redraw 之后调。
    public static void OnRedraw(TraderDialogWindow window, BaseTraderDialog dialog)
    {
        if (window == null || dialog == null) return;
        RedrawFrame = Time.frameCount;
        if (ShowScene(window)) return;             // 3D 场景显示期间不按台词换图（场景和 bg 互斥）
        var media = PickMedia(dialog);
        if (media == null) return;                 // 这一屏没配背景：保持上一张，不闪
        if (media.None) { Clear(); return; }       // 剧本写了 `bg none`：撤掉，露出后面的画面

        var key = KeyOf(media);
        if (key == null && media.HasPicture) NoAddress(media.Video ?? media.Image);   // 服务端没给网址：报一次，当没图
        if (key == null) return;
        if (key == showing && root != null) { waitingImage = null; return; }   // 要的就是正显示着的：之前在等的那张不用换了

        if (!EnsureRoot(window)) return;
        DialogueBackdrop.window = window;
        if (!root.activeSelf) root.SetActive(true);
        Show(media, key);
    }

    /// 换成这一条（视频的话带海报）；它的图还在后台取就先保持上一张、记下等它（PollImages 取到了再换）。
    /// 对话开场那一张：背景层已经建了（黑底），载入屏等它有画面再收（VisitLoading）
    static void Show(LineMedia media, string key)
    {
        waitingImage = null;
        if (Pending(media.ImageUrl, media.Image)) { waitingImage = media; return; }
        if (media.Video != null && ShowVideo(media)) { showing = key; return; }
        if (media.Image != null && ShowImage(media)) { showing = key; return; }
    }

    /// 这一条背景按什么认（同一个就不重复加载）：视频按视频网址（没有再用本机文件 / 海报网址），图片按图片网址；都没有回 null
    static string KeyOf(LineMedia m) => m.Video != null ? m.VideoUrl ?? m.VideoFile ?? m.ImageUrl : m.ImageUrl;

    /// 有文件名、服务端却没给网址（包里没有这个文件）：每个文件报一次
    static void NoAddress(string name) =>
        Shared.WarnOnce("backdrop-" + name, $"background {name} has no address on the server (not in its content pack), it is not shown.");

    /// 对话结束：整个拆掉，贴图、视频、渲染目标全部释放（这些图一张十几 MB 显存）；图片字节留着，下次用到不再取。
    public static void Hide()
    {
        Clear();
        foreach (var t in textures.Values) if (t != null) Object.Destroy(t);
        textures.Clear();
    }

    /// 对话中途撤掉背景（`bg none`）：背景层整个拆掉（连黑底），露出后面的画面。
    /// 加载过的贴图留着（后面可能用回来），对话结束 Hide 再释放；之后没写 bg 的句子继续空着，直到哪一句配了图。
    static void Clear()
    {
        MenuGlow.Suppress(false);
        StopVideo();
        if (root != null) Object.Destroy(root);
        root = null; picture = null; fitter = null; showing = null; window = null; waiting = null; waitingImage = null;
    }

    /// 每帧调（RaidWatcher）：后台取完的图 / 下完的视频收下；视频准备好了就开播；对话界面没了就收掉。
    public static void Tick()
    {
        if (imageFetches.Count > 0) PollImages();
        if (downloads.Count > 0) PollDownloads();
        if (root == null)
        {
            if (showing != null) Hide();           // 界面被整个销毁了（父物体没了）
            return;
        }
        if (showing == SceneKey && DialogueScene.Texture == null) DropScene();   // 场景卸了：别贴着一张已经释放的贴图
        // 对话窗口不显示的时候背景也别显示（切去商店、界面正在关的那一两秒），旁白期间除外 —— 那时窗口是我们自己藏的
        try
        {
            var visible = NarrationBox.Active || (window != null && window.gameObject.activeInHierarchy);
            if (root.activeSelf != visible) root.SetActive(visible);
            // PvE 菜单顶上那盏光盖在背景上面，背景显示期间关掉（见 MenuGlow）
            MenuGlow.Suppress(visible);
            if (!visible) return;
        }
        catch { }
        TickVideo();
    }

    /// 视频：界面那一支激活了就准备，准备好了就开播
    static void TickVideo()
    {
        // ⚠️ VideoPlayer 没激活时 Prepare 会被拒（"Cannot Prepare a disabled VideoPlayer"），要等界面那一支激活了再准备
        if (video != null && !videoPrepareRequested && video.gameObject.activeInHierarchy)
        {
            video.Prepare();
            videoPrepareRequested = true;
            videoAskedAt = Time.unscaledTime;
            Plugin.L.LogInfo($"VisitAPI: video {showing}: preparing.");
        }
        if (video != null && !videoStarted && video.isPrepared)
        {
            var w = (int)video.width; var h = (int)video.height;
            if (w > 0 && h > 0)
            {
                videoTarget = new RenderTexture(w, h, 0);
                videoTarget.Create();
                ClearToBlack(videoTarget);        // 新建的渲染目标内容是随机的，第一帧出来之前别闪
                video.targetTexture = videoTarget;
                picture.texture = videoTarget;
                picture.enabled = true;
                SetAspect(w, h);
            }
            video.Play();
            videoStarted = true;
            Plugin.L.LogInfo($"VisitAPI: video {showing}: playing {w}x{h}, {video.length:0.0}s, ready after {Time.unscaledTime - videoAskedAt:0.0}s.");
        }
    }

    // ───────────────────────── 选哪一句 ─────────────────────────

    /// 当前显示的台词里，优先用 NPC 那一句的背景；NPC 那句没配，再看玩家选项（选项继承节点背景）。
    /// 只配了声音的条目（没图没视频、也不是旁白）对背景来说等于没配；不跳过的话，NPC 句一配语音就把「退回选项背景」这条路弄坏了
    static LineMedia PickMedia(BaseTraderDialog dialog)
    {
        LineMedia fromPlayer = null;
        foreach (var line in Lines(dialog))
        {
            if (line == null || !line.IsActiveAndInteractive) continue;
            var id = line.Template?.Id.ToString();
            if (!MediaSource.TryGet(id, out var m) || (!m.SetsBackdrop && !m.Narrate)) continue;
            if (line.DialogSide == EDialogSide.Npc) return m;
            fromPlayer ??= m;
        }
        return fromPlayer;
    }

    internal static IEnumerable<BaseTraderDialogLine> Lines(BaseTraderDialog dialog)
    {
        var src = dialog.Lines;
        if (src == null) yield break;
        var list = src.TryCast<Il2CppSystem.Collections.Generic.List<BaseTraderDialogLine>>();
        if (list != null)
        {
            for (var i = 0; i < list.Count; i++) yield return list[i];
            yield break;
        }
        var en = src.GetEnumerator();
        var it = en.TryCast<Il2CppSystem.Collections.IEnumerator>();
        if (it == null) yield break;
        while (it.MoveNext()) yield return en.Current;
    }

    // ───────────────────────── 画 ─────────────────────────

    /// 在对话窗口所在的根画布底下建背景层，紧挨在对话窗口那一支前面（根画布全屏所以能铺满，放在那一支前面对话框才压得住它）。
    /// ⚠️ 不能挂在窗口的父物体上：战局里对话窗口的父物体 DialogContainer 只有对话框那么大，背景会缩成对话框大小、藏在它后面。
    /// 找画布要带 includeInactive：重绘发生时那一支可能还没激活。
    static bool EnsureRoot(TraderDialogWindow window)
    {
        if (root != null) return true;

        var host = HostOf(window);
        if (host == null)
        {
            if (!warnedLookup) { Plugin.L.LogWarning("VisitAPI: dialogue window is not under any canvas, cannot place a background."); warnedLookup = true; }
            return false;
        }

        var branch = window.transform;
        while (branch.parent != null && branch.parent != host) branch = branch.parent;
        var index = branch.parent == host ? branch.GetSiblingIndex() : 0;

        root = new GameObject();
        root.name = "VisitAPI.DialogueBackdrop";
        var rootRect = root.AddComponent<RectTransform>();
        root.transform.SetParent(host, false);
        root.transform.SetSiblingIndex(index);
        Stretch(rootRect);
        // 黑底：图片加载出来之前、或者长宽比和屏幕不一样时，别露出后面的游戏画面
        var black = root.AddComponent<Image>();
        black.color = Color.black;
        black.raycastTarget = false;
        MakePicture();

        if (Plugin.Verbose.Value)
            Plugin.L.LogInfo($"VisitAPI: dialogue background placed under '{host.name}' at sibling {index} (before '{branch.name}').");
        return true;
    }

    /// 背景层里放图 / 视频的那一格（居中、按长宽比铺满）
    static void MakePicture()
    {
        var pic = new GameObject();
        pic.name = "Picture";
        var picRect = pic.AddComponent<RectTransform>();
        pic.transform.SetParent(root.transform, false);
        picRect.anchorMin = new Vector2(0.5f, 0.5f);
        picRect.anchorMax = new Vector2(0.5f, 0.5f);
        picRect.pivot = new Vector2(0.5f, 0.5f);
        picture = pic.AddComponent<RawImage>();
        picture.raycastTarget = false;          // 不能挡住对话选项的点击
        picture.color = Color.white;
        // ⚠️ 没有贴图之前别画：RawImage 没贴图时画的是纯白（没配海报的视频准备好之前会白屏）。先关着露出下面的黑底，有贴图了再开。
        picture.enabled = false;
        fitter = pic.AddComponent<AspectRatioFitter>();
        fitter.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;   // 铺满，多出来的裁掉
        fitter.aspectRatio = 16f / 9f;
    }

    /// 对话窗口所在的根画布（全屏）。找画布要带 includeInactive：重绘发生时那一支可能还没激活。
    internal static Transform HostOf(TraderDialogWindow window)
    {
        var canvas = window.GetComponentInParent(Il2CppType.Of<Canvas>(), true)?.TryCast<Canvas>();
        return canvas != null ? canvas.rootCanvas.transform : window.transform.root;
    }

    internal static void Stretch(RectTransform r)
    {
        r.anchorMin = Vector2.zero;
        r.anchorMax = Vector2.one;
        r.offsetMin = Vector2.zero;
        r.offsetMax = Vector2.zero;
        r.pivot = new Vector2(0.5f, 0.5f);
    }

    static void SetAspect(int w, int h)
    {
        if (fitter != null && w > 0 && h > 0) fitter.aspectRatio = w / (float)h;
    }

    static void ClearToBlack(RenderTexture rt)
    {
        try
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            GL.Clear(true, true, Color.black);
            RenderTexture.active = prev;
        }
        catch { }
    }

    /// 作者自制的 3D 场景显示着（DialogueScene 独立相机画进的贴图）→ 背景层贴它、铺满，这场对话不再按台词换图。
    /// 贴图归场景那边管：Hide 只拆背景层、不销毁它。回 false = 没有场景，照常按台词画。
    static bool ShowScene(TraderDialogWindow window)
    {
        var tex = DialogueScene.Texture;
        if (tex == null) return false;
        if (showing == SceneKey && root != null) return true;
        if (!EnsureRoot(window)) return true;
        DialogueBackdrop.window = window;
        if (!root.activeSelf) root.SetActive(true);
        StopVideo();
        picture.texture = tex;
        picture.enabled = true;
        SetAspect(tex.width, tex.height);
        showing = SceneKey;
        waitingImage = null;   // 场景和 bg 互斥：还在等的图不用再换上
        return true;
    }

    /// 场景卸了（对话还开着的话）：摘下它的贴图，退回黑底
    static void DropScene()
    {
        if (picture != null) { picture.texture = null; picture.enabled = false; }
        showing = null;
    }

    static bool ShowImage(LineMedia m)
    {
        var tex = LoadTexture(m.ImageUrl, m.Image);
        if (tex == null) return false;
        StopVideo();
        picture.texture = tex;
        picture.enabled = true;
        SetAspect(tex.width, tex.height);
        return true;
    }

    /// 网址的图解成贴图（贴图按网址缓存，对话结束 Hide 释放；主线程只解 PNG / JPG，字节由后台取好）；
    /// 没网址的报一次、不是图的记下不再取、字节还没到的（开始在后台取）都回 null
    static Texture2D LoadTexture(string url, string name)
    {
        if (url == null) { NoAddress(name); return null; }
        if (textures.TryGetValue(url, out var cached) && cached != null) return cached;
        if (Pending(url, name) || !imageBytes.TryGetValue(url, out var bytes)) return null;

        // ⚠️ 三个参数的 LoadImage 是 interop 补出来的、一调就抛：用游戏本体有的两个参数那个，再 Apply 丢掉内存里那份像素
        var tex = new Texture2D(2, 2);
        if (!ImageConversion.LoadImage(tex, bytes))
        {
            Object.Destroy(tex);
            failed.Add(url);
            imageBytes.Remove(url);
            Plugin.L.LogWarning($"VisitAPI: background {name} ({url}) is not a readable image.");
            return null;
        }
        tex.Apply(false, true);
        tex.name = name ?? url;
        textures[url] = tex;
        return tex;
    }

    /// 这张图的字节还在后台取（没取过的现在开始取）；没网址 / 字节已经到了 / 取不到过回 false。
    /// ⚠️ 后台只调 GetData（会卡住调用的线程），不碰任何 Unity 对象
    static bool Pending(string url, string name)
    {
        if (url == null || textures.ContainsKey(url) || imageBytes.ContainsKey(url) || failed.Contains(url)) return false;
        if (!imageFetches.ContainsKey(url)) imageFetches[url] = (Task.Run(() => RequestHandler.GetData(url)), name);
        return true;
    }

    /// 后台取完的图：字节留下（取不到的记下、报一句、不再取）；先保持上一张等着的那一条到齐了就换上
    static void PollImages()
    {
        foreach (var url in new List<string>(imageFetches.Keys))
        {
            var (task, name) = imageFetches[url];
            if (!task.IsCompleted) continue;
            imageFetches.Remove(url);
            if (task.IsCompletedSuccessfully && task.Result is { Length: > 0 } bytes) { imageBytes[url] = bytes; continue; }
            failed.Add(url);
            var why = task.Exception?.GetBaseException().Message ?? "empty";
            Plugin.L.LogWarning($"VisitAPI: background {name} could not be fetched from {url}, it won't be retried this session: {why}");
        }
        var m = waitingImage;
        if (m != null && root != null && !Pending(m.ImageUrl, m.Image)) Show(m, KeyOf(m));
    }

    /// 视频：本机读得到（包里那份 / 这次下过的）就放、海报先顶着；读不到交给 Download。回 false = 放不了、退回海报
    static bool ShowVideo(LineMedia m)
    {
        var path = VideoPath(m);
        if (path == null) return Download(m);

        StopVideo();
        // 海报先顶着，视频准备好（Tick 里）再换成视频画面，不然会黑一下
        if (m.Image != null) ShowImage(m);

        video = picture.gameObject.AddComponent<VideoPlayer>();
        video.playOnAwake = false;
        video.source = VideoSource.Url;
        video.url = path;
        video.renderMode = VideoRenderMode.RenderTexture;
        video.isLooping = !m.Once;               // once：播完停在最后一帧（RenderTexture 会留着最后那帧）
        // ⚠️ VideoPlayer 的声音接口（audioOutputMode、静音、音量、音轨）在游戏里全是 interop 补出来的、一调就抛：声音照引擎默认放，要静音只能去掉视频里的音轨
        videoPrepareRequested = false;          // 由 Tick 在界面激活后调 Prepare
        videoStarted = false;
        return true;
    }

    /// 本机读得到的那份：内容包里的（服务端在这台机器上，videoFile）→ 这次开游戏按网址下好的
    static string VideoPath(LineMedia m)
    {
        var local = Shared.ServerFile(m.VideoFile);
        if (local != null) return local;
        return m.VideoUrl != null && videoFiles.TryGetValue(m.VideoUrl, out var got) && File.Exists(got) ? got : null;
    }

    /// 本机没有：按网址后台下到缓存、海报先顶着（下完还停在这一条就开播，见 PollDownloads）；没网址 / 下载失败过回 false
    static bool Download(LineMedia m)
    {
        var url = m.VideoUrl;
        if (url == null) Shared.WarnOnce("backdrop-video-" + m.Video, $"video {m.Video} has no address on the server (not in its content pack); showing its poster instead.");
        if (url == null || failed.Contains(url)) return false;
        if (!downloads.ContainsKey(url))
        {
            var path = Shared.CacheFile("video", url);
            downloads[url] = Task.Run(() => SaveVideo(url, path));
            Plugin.L.LogInfo($"VisitAPI: video {m.Video}: not on this disk, downloading {url} (its poster shows meanwhile).");
        }
        StopVideo();
        if (m.Image != null) ShowImage(m);
        waiting = m;
        return true;
    }

    /// 后台：按网址取视频、存进缓存，回存下的路径（⚠️ GetData 会卡住调用的线程，视频大，所以放后台）
    static string SaveVideo(string url, string path)
    {
        var bytes = RequestHandler.GetData(url);
        if (bytes == null || bytes.Length == 0) throw new InvalidDataException("empty");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// 后台下完的视频：记下文件（失败的记下、报一次、海报照旧）；海报顶着等它的那一条还显示着就开播，否则留给下次
    static void PollDownloads()
    {
        foreach (var url in new List<string>(downloads.Keys))
        {
            var task = downloads[url];
            if (!task.IsCompleted) continue;
            downloads.Remove(url);
            if (task.IsCompletedSuccessfully) videoFiles[url] = task.Result;
            else
            {
                failed.Add(url);
                Plugin.L.LogWarning($"VisitAPI: video {url} could not be downloaded, its poster stays and it won't be retried this session: {task.Exception?.GetBaseException().Message}");
            }
            if (waiting == null || !string.Equals(waiting.VideoUrl, url, StringComparison.OrdinalIgnoreCase)) continue;
            var m = waiting;
            waiting = null;
            if (videoFiles.ContainsKey(url) && root != null && string.Equals(showing, url, StringComparison.OrdinalIgnoreCase)) ShowVideo(m);
        }
    }

    static void StopVideo()
    {
        if (video != null)
        {
            // 还没开播就被换掉了 —— 多半是这一句停留的时间比视频准备的时间短（4K 的要好几秒）
            if (!videoStarted) Plugin.L.LogInfo($"VisitAPI: video replaced before it started (prepare requested: {videoPrepareRequested}).");
            try { video.Stop(); } catch { }
            Object.Destroy(video);
            video = null;
        }
        if (videoTarget != null)
        {
            // 这张图正显示着这个渲染目标：先摘掉再销毁，不然画的是一张已销毁的贴图（白的）
            if (picture != null && picture.texture != null && picture.texture.Pointer == videoTarget.Pointer)
            {
                picture.texture = null;
                picture.enabled = false;
            }
            videoTarget.Release();
            Object.Destroy(videoTarget);
            videoTarget = null;
        }
        videoStarted = false;
        videoPrepareRequested = false;
    }
}
