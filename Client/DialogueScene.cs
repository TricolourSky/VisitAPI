using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using SPTushonka.Common.Http;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using static VisitAPI.Client.Shared;   // Str：读包 JSON；ServerFile / CacheFile：包里的文件、下载存哪

namespace VisitAPI.Client;

/// 作者自制 3D 场景：剧本文件头 `scene 名字`（`auto` = 商人 id），服务端合成 GET /visitapi/scenes = { 商人id: { scene, file, web } }（file 是 SPT_Runtime 下的相对路径，web 是同一文件的网址）。
/// 只在经 VisitLoading 弹了原版载入屏的访问里载（战局里不载；藏身处 / 战局对话点、自动弹照常用 2D 背景），场景显示期间 bg 不显示；载入屏最多等 20 秒，到点照 2D 开。
/// 载法：叠加载场景 → 整体抬高 3000 米、拆掉不该有的 → 锚点 Position_Camera 上一台独立相机画进贴图 → 贴进对话背景层（不换游戏主相机，代价是没有游戏相机的调色后期）。
/// 限制：IL2CPP 跑不了作者自己的脚本，只认 Unity 自带组件；不挂原生 NPCObject / 动画控制器（自定义商人没有原版类型，登记会顶掉原版商人）；声音按 2D 放。
/// ⚠️ 卸的时候又来访问要排队、卸完再载：同名包没卸干净会载不进。
static class DialogueScene
{
    enum Stage { Idle, Downloading, LoadingBundle, LoadingScene, Shown, Unloading }

    /// 整个场景往上抬多少：离主菜单 / 藏身处的东西够远
    static readonly Vector3 Lift = new(0f, 3000f, 0f);
    /// 相机锚点的名字：名字以它开头的物体
    const string Anchor = "Position_Camera";
    const float ScreenGrace = 1f;

    static readonly ServerTable<Dictionary<string, (string Scene, string File, string Web)>> scenes = new("/visitapi/scenes", "no 3D scenes", Parse,
        () => new Dictionary<string, (string Scene, string File, string Web)>(StringComparer.OrdinalIgnoreCase));
    /// 这次开游戏已经按网址取过的（网址 → 存下的文件）：再访问不再取；下次开游戏重取，作者换了包不会还用旧的
    static readonly Dictionary<string, string> downloaded = new(StringComparer.OrdinalIgnoreCase);
    static Task<byte[]> download;
    static string downloadWeb;

    static Stage stage;
    static string sceneName, bundlePath, loadingName, queued;
    static bool cancelled;
    static float startedAt, screenGoneAt = -1f;
    static AssetBundleCreateRequest bundleRequest;
    static AssetBundle bundle;
    static AsyncOperation sceneOp, unloadOp;
    static Scene scene, previousActive;
    static Camera cam;
    static RenderTexture texture;
    static Dictionary<string, Shader> gameShaders;
    static int shadersSwapped;

    /// 这次访问要的场景还在路上（载入屏要等它）：排着队（上一场还在卸），或者正在载、没被作废
    internal static bool Busy => queued != null || (!cancelled && stage is Stage.Downloading or Stage.LoadingBundle or Stage.LoadingScene);
    /// 场景画面（显示着才有）。DialogueBackdrop 贴它
    internal static Texture Texture => stage == Stage.Shown ? texture : null;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(ClosePatch)); }
        catch (Exception e) { Plugin.L.LogError("VisitAPI: patch DialogueScene.ClosePatch failed, a 3D scene is unloaded only when the dialogue screen is gone: " + e.GetBaseException().Message); }
    }

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = Table().Count; if (n > 0) Plugin.L.LogInfo($"VisitAPI: {n} trader 3D scene(s) known."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: scene table prefetch failed: " + e.GetBaseException().Message); }
    });

    // ───────────────────────── 开始 ─────────────────────────

    /// 点了「访问」、载入屏已经弹了：这家商人配了场景就开始载。开始了 / 排上队了回 true（载入屏要等）
    internal static bool Prepare(string traderId)
    {
        try
        {
            if (!Plugin.Scenes.Value || string.IsNullOrEmpty(traderId) || InRaid()) return false;
            if (!Table().TryGetValue(traderId, out var entry)) return false;
            if (stage != Stage.Idle) { Close("a new visit started"); queued = traderId; return true; }
            return Load(traderId, entry);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: scene for {traderId} could not start loading, using 2D backgrounds: {e.GetBaseException().Message}");
            Reset();
            return false;
        }
    }

    /// 场景包：先直接读服务端那份（file）→ 这次开游戏下过的 → 都没有就按网址取（web，取完在 Tick 里接着载）
    static bool Load(string traderId, (string Scene, string File, string Web) entry)
    {
        sceneName = entry.Scene;
        cancelled = false;
        startedAt = Time.unscaledTime;
        var path = ServerFile(entry.File) ?? (entry.Web != null && downloaded.TryGetValue(entry.Web, out var got) && File.Exists(got) ? got : null);
        if (path != null) return Open(path);
        if (!string.IsNullOrEmpty(entry.Web))
        {
            downloadWeb = entry.Web;
            download = Task.Run(() => RequestHandler.GetData(entry.Web));
            stage = Stage.Downloading;
            Plugin.L.LogInfo($"VisitAPI: scene {sceneName} for {traderId}: not on this disk, downloading {entry.Web}.");
            return true;
        }
        Plugin.L.LogWarning($"VisitAPI: scene {sceneName} for {traderId}: bundle not found (no file in the content pack scenes\\ and no server address); using 2D backgrounds.");
        Reset();
        return false;
    }

    /// 开始载这个包
    static bool Open(string path)
    {
        SnapshotShaders();
        bundlePath = path;
        bundleRequest = AssetBundle.LoadFromFileAsync(path);
        stage = Stage.LoadingBundle;
        Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: loading {path}.");
        return true;
    }

    /// 网址取完了：是场景包（UnityFS 文件头）就存进缓存（按包分开）再载；取不到就照 2D 背景
    static void Downloaded()
    {
        var bytes = download?.IsCompletedSuccessfully == true ? download.Result : null;
        var why = download?.Exception?.GetBaseException().Message ?? "not a Unity bundle";
        download = null;
        if (bytes == null || bytes.Length <= 7 || System.Text.Encoding.ASCII.GetString(bytes, 0, 7) != "UnityFS")
        {
            Fail($"could not download {downloadWeb} ({why})");
            return;
        }
        var path = CacheFile("scenes", downloadWeb, ".bundle");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
        downloaded[downloadWeb] = path;
        Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: downloaded {bytes.Length / 1048576f:0.0} MB in {Time.unscaledTime - startedAt:0.0} s.");
        if (cancelled) { Unloaded(); return; }
        Open(path);
    }

    /// 对话结束 / 载入屏不等了：还在载的记「作废」（载完立刻卸）；已经显示的摘掉、卸掉
    internal static void Close(string why)
    {
        queued = null;   // 排着队的那次访问也不等了
        if (stage is Stage.Downloading or Stage.LoadingBundle or Stage.LoadingScene)
        {
            if (!cancelled) Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: abandoned while loading ({why}).");
            cancelled = true;
        }
        else if (stage == Stage.Shown) Unload(why);
    }

    // ───────────────────────── 每帧 ─────────────────────────

    /// 每帧（RaidWatcher，菜单里也跑；排在 DialogueBackdrop.Tick 前面）
    internal static void Tick()
    {
        try
        {
            switch (stage)
            {
                case Stage.Downloading: if (download == null || download.IsCompleted) Downloaded(); break;
                case Stage.LoadingBundle: if (bundleRequest == null || bundleRequest.isDone) BundleLoaded(); break;
                case Stage.LoadingScene: if (sceneOp == null || sceneOp.isDone) SceneLoaded(); break;
                case Stage.Shown: WatchScreen(); break;
                case Stage.Unloading: if (unloadOp == null || unloadOp.isDone) Unloaded(); break;
            }
        }
        catch (Exception e) { Abort(e); }
    }

    static void BundleLoaded()
    {
        bundle = bundleRequest?.assetBundle;
        bundleRequest = null;
        if (bundle == null) { Fail("the bundle could not be read (built with another Unity version / for another platform, or already loaded?)"); return; }
        if (cancelled) { Unloaded(); return; }
        // ⚠️ AssetBundle.GetAllScenePaths 是 interop 补出来的、一调就抛，列不出包里有哪些场景：包里的场景必须和剧本里写的场景名同名（见 tools\SceneBundle\用法.md）
        loadingName = sceneName;
        sceneOp = SceneManager.LoadSceneAsync(loadingName, LoadSceneMode.Additive);
        if (sceneOp == null) { Fail($"scene '{loadingName}' is not in the bundle"); return; }
        stage = Stage.LoadingScene;
        Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: bundle loaded in {Time.unscaledTime - startedAt:0.0} s, loading '{loadingName}'.");
    }

    static void SceneLoaded()
    {
        sceneOp = null;
        scene = FindScene(loadingName);
        if (!scene.IsValid() || !scene.isLoaded) { Fail($"scene '{loadingName}' did not come up"); return; }
        if (cancelled) { Unload("the visit stopped waiting for it"); return; }
        if (!Arrange()) { Unload("it could not be arranged"); return; }
        stage = Stage.Shown;
        screenGoneAt = -1f;
        Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: shown {Time.unscaledTime - startedAt:0.0} s after the visit ({texture.width}x{texture.height}, {shadersSwapped} shader(s) swapped for the game's).");
    }

    /// 兜底：对话屏没了（没走 Close 的路）超过 1 秒、载入屏也不在等它 → 卸
    static void WatchScreen()
    {
        if (VisitLoading.Busy || DialogEndFallback.ScreenOpen) { screenGoneAt = -1f; return; }
        if (screenGoneAt < 0f) { screenGoneAt = Time.unscaledTime; return; }
        if (Time.unscaledTime - screenGoneAt >= ScreenGrace) Unload("the dialogue screen is gone");
    }

    // ───────────────────────── 摆 ─────────────────────────

    /// 场景到了：整体抬高、拆掉不该有的、声音接进游戏的组、shader 换成游戏的、相机画进贴图、设成活动场景。
    /// ⚠️ 必须设成活动场景：天空盒 / 环境光 / 雾跟着活动场景走，不设的话 EFT 的 shader 缺全局参数会全黑。
    static bool Arrange()
    {
        var roots = scene.GetRootGameObjects();
        Transform anchor = null;
        foreach (var go in roots)
        {
            go.transform.position += Lift;
            anchor ??= FindAnchor(go.transform);
        }
        if (anchor == null)
        {
            Plugin.L.LogWarning($"VisitAPI: scene {sceneName}: no object named '{Anchor}…', cannot place the camera.");
            return false;
        }
        shadersSwapped = 0;
        foreach (var go in roots) Tidy(go, anchor);
        gameShaders = null;
        MakeCamera(anchor);
        previousActive = SceneManager.GetActiveScene();
        SceneManager.SetActiveScene(scene);
        return true;
    }

    static Transform FindAnchor(Transform t)
    {
        if (t.name.StartsWith(Anchor, StringComparison.OrdinalIgnoreCase)) return t;
        for (var i = 0; i < t.childCount; i++)
        {
            var hit = FindAnchor(t.GetChild(i));
            if (hit != null) return hit;
        }
        return null;
    }

    /// 拆掉不该有的：碰撞（别把藏身处里站着的玩家顶起来）、刚体（碰撞关了会一直往下掉）、听者（两个听者 Unity 报错）、
    /// 事件系统（两个会抢走游戏界面的点击）、锚点以外的相机（会直接画到屏幕上）；声音接进游戏的组；shader 换成游戏的
    static void Tidy(GameObject root, Transform anchor)
    {
        foreach (var c in root.GetComponentsInChildren<Collider>(true)) c.enabled = false;
        foreach (var r in root.GetComponentsInChildren<Rigidbody>(true)) r.isKinematic = true;
        foreach (var l in root.GetComponentsInChildren<AudioListener>(true)) Object.Destroy(l);
        foreach (var e in root.GetComponentsInChildren<EventSystem>(true)) e.enabled = false;
        foreach (var c in root.GetComponentsInChildren<Camera>(true)) if (c.transform.Pointer != anchor.Pointer) c.enabled = false;
        foreach (var s in root.GetComponentsInChildren<AudioSource>(true))
        {
            // 「菜单环境音」组（跟设置滑条）；⚠️ 按 2D 放：游戏的听者在 3000 米外，3D 音会听不见
            s.outputAudioMixerGroup = PackAudio.Group("ambient");
            s.spatialBlend = 0f;
        }
        foreach (var r in root.GetComponentsInChildren<Renderer>(true)) FixShaders(r);
    }

    /// 游戏里有同名 shader 就一律换成游戏的（SDK 导出的材质引用的是 EFT 自己的 shader，包里那份只是占位）；
    /// 游戏里没有、显卡又跑不了的就关掉这个 renderer，免得一片粉色。
    static void FixShaders(Renderer r)
    {
        var mats = r.sharedMaterials;
        if (mats == null || gameShaders == null) return;
        foreach (var m in mats)
        {
            var sh = m != null ? m.shader : null;
            if (sh == null) continue;
            if (gameShaders.TryGetValue(sh.name, out var game) && game != null && game.Pointer != sh.Pointer)
            {
                m.shader = game;
                shadersSwapped++;
                continue;
            }
            if (sh.isSupported) continue;
            r.enabled = false;
            Plugin.L.LogWarning($"VisitAPI: scene {sceneName}: shader '{sh.name}' on '{r.name}' is not supported and the game has none by that name, hidden.");
            return;
        }
    }

    /// ⚠️ 载包之前记下游戏自己的 shader（载包之后同名的有两份，分不清哪份是游戏的）
    static void SnapshotShaders()
    {
        gameShaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
        try
        {
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<Shader>()))
            {
                var s = o.TryCast<Shader>();
                if (s != null && !string.IsNullOrEmpty(s.name)) gameShaders.TryAdd(s.name, s);
            }
        }
        catch (Exception e) { Shared.WarnOnce("scene-shaders", "could not list the game's shaders, scene shaders are kept as built: " + e.GetBaseException().Message); }
    }

    /// 独立相机画进一张屏幕大小的贴图（不碰游戏相机，关的时候不用恢复）。
    /// 锚点上有 Camera 就用它的视野 / 远近 / 背景色，没有就新建一台（视野 55、近 0.05、远 1000、纯黑底）。
    static void MakeCamera(Transform anchor)
    {
        cam = anchor.GetComponent<Camera>();
        if (cam == null)
        {
            cam = anchor.gameObject.AddComponent<Camera>();
            cam.fieldOfView = 55f;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 1000f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
        }
        // ⚠️ 必须摘掉 MainCamera 标签：不摘的话场景显示期间 Camera.main 会拿到它（游戏和我们自己都用 Camera.main）
        if (cam.CompareTag("MainCamera")) cam.gameObject.tag = "Untagged";
        texture = new RenderTexture(Math.Max(Screen.width, 640), Math.Max(Screen.height, 360), 24);
        texture.name = "VisitAPI.SceneView";
        texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
        texture.Create();
        cam.targetTexture = texture;
        cam.enabled = true;
    }

    // ───────────────────────── 卸 ─────────────────────────

    /// 摘相机和贴图、活动场景还是它就切回原来的、开始卸场景；包等场景卸完再卸（Unloaded）
    static void Unload(string why)
    {
        DropCamera();
        if (previousActive.IsValid() && previousActive.isLoaded && SceneManager.GetActiveScene().handle == scene.handle)
            SceneManager.SetActiveScene(previousActive);
        unloadOp = scene.IsValid() && scene.isLoaded ? SceneManager.UnloadSceneAsync(scene) : null;
        stage = Stage.Unloading;
        Plugin.L.LogInfo($"VisitAPI: scene {sceneName}: unloading ({why}).");
    }

    static void DropCamera()
    {
        try { if (cam != null) { cam.targetTexture = null; cam.enabled = false; } }
        catch { }
        cam = null;
        if (texture != null) { texture.Release(); Object.Destroy(texture); }
        texture = null;
    }

    /// 场景卸完了（或者根本没载起来）：卸包、清状态；卸的时候又来了访问就接着载
    static void Unloaded()
    {
        try { if (bundle != null) bundle.Unload(true); }
        catch (Exception e) { Shared.WarnOnce("scene-bundle-unload", "unloading a scene bundle failed: " + e.GetBaseException().Message); }
        var next = queued;
        var name = sceneName;
        Reset();
        if (name != null) Plugin.L.LogInfo($"VisitAPI: scene {name}: unloaded.");
        if (next != null) Prepare(next);
    }

    static void Fail(string why)
    {
        Plugin.L.LogWarning($"VisitAPI: scene {sceneName}: {why}; using 2D backgrounds.");
        Unloaded();
    }

    /// 出了意外：能卸的卸掉（场景走正常的卸，包等场景卸完再卸）
    static void Abort(Exception e)
    {
        Plugin.L.LogWarning($"VisitAPI: scene {sceneName} failed ({stage}), using 2D backgrounds: {e.GetBaseException().Message}");
        try
        {
            if (scene.IsValid() && scene.isLoaded && stage != Stage.Unloading) { Unload("an error"); return; }
        }
        catch { }
        Unloaded();
    }

    static void Reset()
    {
        stage = Stage.Idle;
        sceneName = bundlePath = loadingName = queued = null;
        cancelled = false;
        screenGoneAt = -1f;
        download = null;
        downloadWeb = null;
        bundleRequest = null;
        bundle = null;
        sceneOp = unloadOp = null;
        scene = default;
        previousActive = default;
        gameShaders = null;
    }

    // ───────────────────────── 查找 ─────────────────────────

    static Scene FindScene(string name)
    {
        var shortName = Path.GetFileNameWithoutExtension(name);
        var s = SceneManager.GetSceneByName(shortName);
        if (s.IsValid()) return s;
        for (var i = SceneManager.sceneCount - 1; i >= 0; i--)
        {
            s = SceneManager.GetSceneAt(i);
            if (s.path == name || s.name == shortName) return s;
        }
        return default;
    }

    static bool InRaid()
    {
        try
        {
            var w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            return w != null && !string.IsNullOrEmpty(w.LocationId) && !string.Equals(w.LocationId, "hideout", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ───────────────────────── 数据 ─────────────────────────

    /// 场景表；还没取到时是空的（取法见 ServerTable）
    static Dictionary<string, (string Scene, string File, string Web)> Table() => scenes.Get();

    /// 读 GET /visitapi/scenes 的回包（SPT 标准回包 {err, errmsg, data}）→
    /// { "商人id": { "scene": "名字", "file": "user/mods/…/scenes/名字.bundle", "web": "/files/visitapi/scenes/包/名字" } }，file / web 可能没有（web 原样用）
    static Dictionary<string, (string Scene, string File, string Web)> Parse(string json)
    {
        var map = new Dictionary<string, (string Scene, string File, string Web)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in root.EnumerateObject())
            {
                var name = p.Value.ValueKind == JsonValueKind.Object ? Str(p.Value, "scene") : null;
                if (!string.IsNullOrEmpty(name)) map[p.Name] = (name, Str(p.Value, "file"), Str(p.Value, "web"));
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/scenes, no 3D scenes this session: " + e.GetBaseException().Message); }
        return map;
    }

    /// 对话屏关掉（含切去商店 / 任务页那条路）
    [HarmonyPatch(typeof(TraderDialogScreen), nameof(TraderDialogScreen.Close))]
    static class ClosePatch
    {
        static void Postfix()
        {
            try { Close("dialogue closed"); }
            catch (Exception e) { Shared.WarnOnce("scene-close", "closing a 3D scene failed: " + e.GetBaseException().Message); }
        }
    }
}
