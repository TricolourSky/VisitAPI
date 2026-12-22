using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using EFT.UI;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
using static VisitAPI.Client.Shared;   // Str：读包 JSON；WarnOnce

namespace VisitAPI.Client;

/// 藏身处角色（RaidWatcher 推）：包里 `hideout\*.json` 的每一条 = 一个站在藏身处里的人。任务门开着就用原生 PlayerModelLoader（角色界面 / 人体模特同一条路）按四样外观造出来、
/// 换上人体模特的动作控制器摆底姿势，写了姿势的再交给 PoseRig 每帧摆，写了 motion 的会自己走动、坐下（HideoutLife）；身上挂一个原生 RaidDialogEntryPoint，准星对着出「按 F」，
/// 按下去由 TriggerQuest 的 PressPatch 截住交到这里：从剧本的那个节点开商人的对话屏（和藏身处对话点同一条路），对话屏开着时她算「在聊天」。
/// ⚠️ 原生会把模型挂到我们给的父物体下面；父物体放进藏身处的场景，藏身处卸掉时跟着没，离开藏身处时这里也自己收（Clear）。
static class HideoutCast
{
    internal sealed class Def
    {
        public string Id, Trader, Node, Point, Label, Source, Head, Body, Feet, Hands;
        /// 站哪（脚底）、脸朝哪边（度，0 = 北 / +z，顺时针）、离多远能按 F
        public float X, Y, Z, Facing, Reach = 2f;
        /// 只用它的任务门（`requiresQuest`，和对话点同一套判断 RaidTriggers.GatesOpen）
        public Zone Gate;
        public PoseDef Pose, TalkPose;
        /// 会走动的：动作、路线、站点（没写 motion = null，一直站在 at）；站点用得到的站姿
        public StrollDef Stroll;
        public Dictionary<string, PoseDef> Poses;
    }

    sealed class Actor
    {
        public Def Def;
        public GameObject Anchor;
        public PlayerModelLoader Loader;
        public Il2CppSystem.Threading.Tasks.Task Task;
        public Il2CppSystem.Threading.CancellationTokenSource Cts;
        public RaidDialogEntryPoint Ep;
        public Animator Animator;
        /// 摆姿势的：站着不动的用 Rig，会走动的用 Life（二选一）
        public PoseRig Rig;
        public HideoutLife Life;
        public bool Ready, Failed;
        /// 到这一帧给她装姿势（-1 = 不装 / 装过了）：换上动作控制器后先让它自己跑两帧
        public int RigAt = -1;
    }

    const string DefaultTalkKey = "visitapi/dialog/talk";
    /// 原生人体模特的动作控制器（Resources 里的路径）和空装备栏的模板
    const string MannequinController = "Hideout/EquipmentPresetsStand/Mannequin_animator_controller";
    const string EmptyEquipment = "55d7217a4bdc2d86028b456d";
    /// 人体模特所在的层（Default）
    const int Layer = 0;
    /// 会走动的先放在地板底下这么深（米）准备好再出来：量骨架要摆几帧 T 字姿势
    const float Backstage = 50f;
    const float ScanEvery = 0.5f;
    /// 按了 F 以后等对话屏多久（秒），等不到就当没开成
    const float OpenWait = 3f;

    static readonly ServerTable<List<Def>> table = new("/visitapi/hideout", "no hideout characters", Parse, () => new List<Def>());
    static readonly List<Actor> actors = new();
    static RuntimeAnimatorController controller;
    static Scene home;
    static bool inHideout, haveHome, talking;
    static float nextScan, pressedAt = -10f;
    /// 玩家刚对着谁按了 F（对话屏关掉就清）
    static Actor pressed;

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} hideout character(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: hideout character prefetch failed: " + e.GetBaseException().Message); }
    });

    // ───────────────────────── 进出藏身处 ─────────────────────────

    /// 进战局 / 进藏身处（RaidWatcher.EnterRaid）：只在藏身处干活
    public static void Begin(GameWorld world)
    {
        Clear();
        inHideout = (world?.LocationId ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// 出藏身处（RaidWatcher.LeaveRaid）：人全收掉
    public static void Clear()
    {
        foreach (var a in actors) Dispose(a);
        actors.Clear();
        pressed = null;
        talking = inHideout = haveHome = false;
        nextScan = 0f;
    }

    /// RaidWatcher.TickRaid 每 0.25 秒调：加载好的收尾；每 0.5 秒看一次门，开了当场出现、关了当场收掉
    public static void Tick(GameWorld world)
    {
        if (!inHideout || All().Count == 0) return;
        foreach (var a in actors)
            if (!a.Ready && !a.Failed && a.Task != null && a.Task.IsCompleted) Finish(a);
        if (Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + ScanEvery;
        foreach (var d in All())
        {
            var open = RaidTriggers.GatesOpen(d.Gate, world);
            var a = actors.Find(x => x.Def == d);
            if (open && a == null) Spawn(d);
            else if (!open && a != null) Leave(a);
        }
    }

    /// RaidWatcher.LateUpdate 每帧调（所有动画之后、衣服重摆骨架之前）：看对话屏开没开、给每个人摆这一帧的姿势
    public static void LateTick()
    {
        if (actors.Count == 0) return;
        TrackTalk();
        foreach (var a in actors)
        {
            if (!a.Ready || a.Anchor == null) continue;
            if (a.RigAt >= 0 && Time.frameCount >= a.RigAt) MakeRig(a);
            if (a.Life != null) Live(a);
            else a.Rig?.Frame(Time.time, Time.deltaTime, talking && pressed == a);
        }
    }

    /// 会走动的那种过一帧；出了错就记一条、改成老办法站在 at
    static void Live(Actor a)
    {
        var ready = a.Life.Ready;
        try { a.Life.Frame(Time.time, Time.deltaTime, pressed == a, talking && pressed == a); }
        catch (Exception e) { StandStill(a, e.GetBaseException().Message); return; }
        if (!ready && a.Life.Ready) Plugin.L.LogInfo($"VisitAPI: hideout character {a.Def.Id} walks around ({a.Def.Stroll.Spots.Count} place(s), {a.Def.Stroll.Lines?.Lines ?? 0} path line(s)); now {a.Life.Where}.");
    }

    /// 「在聊天」：按了 F、对话屏开了算开始，对话屏没了算结束；按了 OpenWait 秒屏还没开就作废。聊着的时候画面不压暗
    static void TrackTalk()
    {
        if (pressed == null) return;
        var open = DialogEndFallback.ScreenOpen;
        if (talking && !open) { talking = false; pressed = null; }
        else if (!talking && open) talking = true;
        else if (!talking && Time.unscaledTime - pressedAt > OpenWait) pressed = null;
        if (talking) KeepBright();
    }

    /// 对话屏一开，原版就把菜单背景那套（EnvironmentUI）里叫 Hideout 的全屏压暗层淡入，藏身处的画面整个暗一半；和藏身处角色聊天时把它收掉（对话关了原版自己管）。
    /// 每帧只看一眼它开没开，开了才收：原版是在开对话屏的前还是后淡入的不用管
    static void KeepBright()
    {
        try
        {
            var shade = MonoBehaviourSingleton<EnvironmentUI>.Instance?._environmentShading;
            if (shade != null && shade._currentVisibility) shade.SetShadingVisibility(false, 0f);
        }
        catch (Exception e) { WarnOnce("HideoutCast.shade", "could not take the native dimming layer off during a hideout character dialogue: " + e.GetBaseException().Message); }
    }

    // ───────────────────────── 造人 ─────────────────────────

    /// 门开了：建父物体（位置 / 朝向靠它）、让原生异步加载模型。出错的记下不再试（门关了 / 重进藏身处才重来）
    static void Spawn(Def d)
    {
        var a = new Actor { Def = d };
        actors.Add(a);
        try
        {
            var missing = MissingLook(d);
            if (missing != null) { Fail(a, $"the game has no clothing / head with id {missing}"); return; }
            a.Anchor = new GameObject();
            a.Anchor.name = "VisitAPI hideout character " + d.Id;
            a.Anchor.transform.position = new Vector3(d.X, d.Y - (d.Stroll != null ? Backstage : 0f), d.Z);
            a.Anchor.transform.rotation = Quaternion.Euler(0f, AnchorYaw(d), 0f);
            IntoHideoutScene(a.Anchor);
            a.Loader = new PlayerModelLoader();
            a.Cts = new Il2CppSystem.Threading.CancellationTokenSource();
            var filter = ThirdPersonCustomizationFilter.Default ?? new ThirdPersonCustomizationFilter();
            a.Task = a.Loader.Load(Visual(d), null, 0f, filter, null, a.Cts.Token, Vector3.zero, a.Anchor.transform, Layer, false, null, false, true);
            Plugin.L.LogInfo($"VisitAPI: hideout character {d.Id}: condition met, loading her model at ({d.X:0.##}, {d.Y:0.##}, {d.Z:0.##}).");
        }
        catch (Exception e) { Fail(a, "loading her model failed: " + e.GetBaseException().Message); }
    }

    /// 四样外观里游戏不认的那个 id；都认回 null
    static string MissingLook(Def d)
    {
        var solver = Singleton<CustomizationSolver>.Instance;
        foreach (var id in new[] { d.Head, d.Body, d.Feet, d.Hands })
        {
            MongoID part = id;   // ⚠️ MongoID 要用字符串隐式转换
            if (solver.GetBundle(part) is null) return id;
        }
        return null;
    }

    /// 原生造人要的三样：阵营、四样外观、一个空的装备栏（⚠️ 装备不能给 null，原生要给每个格子建显示）
    static PlayerVisualRepresentation Visual(Def d)
    {
        var info = new JsonType.PlayerInfo();
        info.Side = EPlayerSide.Usec;
        MongoID head = d.Head, body = d.Body, feet = d.Feet, hands = d.Hands;
        var look = new BodyCustomization();
        look.Add(EBodyModelPart.Head, head);
        look.Add(EBodyModelPart.Body, body);
        look.Add(EBodyModelPart.Feet, feet);
        look.Add(EBodyModelPart.Hands, hands);
        var item = Singleton<ItemFactory>.Instance.CreateItem("6a7" + Guid.NewGuid().ToString("N").Substring(0, 21), EmptyEquipment, null);
        var gear = item?.TryCast<InventoryEquipment>();
        if (gear == null) throw new InvalidOperationException("could not make an empty equipment");
        return new PlayerVisualRepresentation(info, look, gear);
    }

    /// 父物体平时的朝向：原生把模型在父物体里转了 180°，写了姿势的头还要从模型的「前」转回 headRest 度
    static float AnchorYaw(Def d) => d.Facing - 180f - (d.Pose?.N("headRest", 0f) ?? 0f);

    /// 父物体放进藏身处的场景（= 随便一个原生藏身处区域所在的场景）；放不进就留在原处，离开藏身处时 Clear 照样收
    static void IntoHideoutScene(GameObject anchor)
    {
        try
        {
            if (!haveHome)
                foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<EFT.Hideout.HideoutArea>()))
                {
                    var area = o.TryCast<EFT.Hideout.HideoutArea>();
                    if (area == null || !area.gameObject.scene.IsValid() || !area.gameObject.scene.isLoaded) continue;
                    home = area.gameObject.scene;
                    haveHome = true;
                    break;
                }
            if (haveHome) SceneManager.MoveGameObjectToScene(anchor, home);
        }
        catch (Exception e) { WarnOnce("HideoutCast.scene", "hideout characters could not be moved into the hideout scene, they are removed when the hideout is left instead: " + e.GetBaseException().Message); }
    }

    /// 模型加载完：换上人体模特的动作控制器摆底姿势、挂按 F 的点；写了姿势的过两帧装 PoseRig
    static void Finish(Actor a)
    {
        try
        {
            if (a.Task.IsFaulted || a.Task.IsCanceled) { Fail(a, "the game could not load her model (" + a.Task.Status + ")"); return; }
            var model = a.Loader.ModelPlayerPoser;
            if (model == null || a.Anchor == null) { Fail(a, "the model was gone right after loading"); return; }
            a.Animator = model.PlayerAnimatorController ?? model.GetComponent<Animator>();
            if (Stand(a)) a.RigAt = a.Def.Pose != null || a.Def.TalkPose != null || a.Def.Stroll != null ? Time.frameCount + 2 : -1;
            else if (a.Def.Stroll != null) StandStill(a, "her model has no usable animator");
            AddTalkPoint(a);
            a.Ready = true;
            Plugin.L.LogInfo($"VisitAPI: hideout character {a.Def.Id} is in the hideout (pose {a.Def.Pose?.Id ?? "none"}, talk pose {a.Def.TalkPose?.Id ?? "none"}, "
                + (a.Ep != null ? $"F opens {a.Def.Trader} <{a.Def.Node ?? "entry"}>)." : "no F point)."));
        }
        catch (Exception e) { Fail(a, "finishing her model failed: " + e.GetBaseException().Message); }
    }

    /// 换上人体模特的动作控制器、放底姿势（没写姿势 = standing）。换不上回 false（她留在原生的展示姿势）
    static bool Stand(Actor a)
    {
        if (a.Animator == null) { WarnOnce("HideoutCast.animator." + a.Def.Id, $"hideout character {a.Def.Id}: the model has no animator, she keeps the menu pose."); return false; }
        if (controller == null)
            controller = Resources.Load(MannequinController, Il2CppType.Of<RuntimeAnimatorController>())?.TryCast<RuntimeAnimatorController>();
        if (controller == null) { WarnOnce("HideoutCast.controller", "the mannequin animator controller was not found, hideout characters keep the menu pose."); return false; }
        a.Animator.runtimeAnimatorController = controller;
        a.Animator.enabled = true;
        var state = BaseOf(a.Def);
        var known = true;
        try { known = a.Animator.HasState(0, Animator.StringToHash(state)); } catch { }
        if (!known) Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id}: the mannequin controller has no pose '{state}' (the pose's 'base'), she stands in its default pose.");
        a.Animator.Play(state);
        return true;
    }

    /// 底姿势 = 平时姿势的 `base`（聊天姿势换过来时用同一个底）
    static string BaseOf(Def d) => d.Pose?.Base ?? "standing";

    /// 装姿势；装不上就让动作控制器接着放底姿势
    static void MakeRig(Actor a)
    {
        a.RigAt = -1;
        var model = a.Loader?.ModelPlayerPoser;
        if (model == null) return;
        if (a.Def.Stroll != null)
        {
            a.Life = new HideoutLife(a.Def.Stroll, a.Def.Poses, a.Def.TalkPose, a.Anchor.transform, model.transform, a.Animator, Skin(a.Loader, EBodyModelPart.Body), Skin(a.Loader, EBodyModelPart.Feet))
                { TalkPoint = a.Ep != null ? a.Ep.transform : null };
            return;
        }
        a.Rig = PoseRig.Build(model.transform, a.Anchor.transform, a.Animator, Skin(a.Loader, EBodyModelPart.Body), a.Def.Pose, a.Def.TalkPose, AnchorYaw(a.Def), out var why);
        if (a.Rig != null) return;
        Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id}: her pose could not be set up ({why}), she stands in the plain '{BaseOf(a.Def)}' pose.");
        a.Animator.enabled = true;
        a.Animator.Play(BaseOf(a.Def));
    }

    /// 走动出了错：改成不会走动的那种，回到 at 站着
    static void StandStill(Actor a, string why)
    {
        Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id} cannot walk around ({why}), she stands at her place instead.");
        a.Life = null;
        a.Def.Stroll = null;
        a.Anchor.transform.position = new Vector3(a.Def.X, a.Def.Y, a.Def.Z);
        a.Anchor.transform.rotation = Quaternion.Euler(0f, AnchorYaw(a.Def), 0f);
        if (a.Ep != null) a.Ep.transform.localPosition = Vector3.zero;
        if (Stand(a)) a.RigAt = Time.frameCount + 2;
    }

    /// 这个部位那件衣服的物体（从它的蒙皮网格认「画出来的骨架」）；拿不到回 null
    static Transform Skin(PlayerModelLoader loader, EBodyModelPart part)
    {
        try
        {
            var body = loader.PlayerBody;
            return body != null && body.BodySkins.TryGetValue(part, out var skin) && skin != null ? skin.transform : null;
        }
        catch { return null; }
    }

    /// 按 F 的点，照 RaidTriggers.AddEntryPoint：先关着挂组件、层 Interactive、不是触发器的小盒子（罩住胸口到头）、填字段、再打开；挂在父物体下面跟着她。
    /// ⚠️ 截 F 的补丁没挂上就不放：原生那条「战局里开对话」的路在藏身处没走过
    static void AddTalkPoint(Actor a)
    {
        if (!TriggerQuest.PressPatched) { WarnOnce("HideoutCast.press", "the F-press patch is not in place, hideout characters cannot be talked to."); return; }
        var go = new GameObject();
        go.name = "TalkPoint";
        go.SetActive(false);
        go.transform.SetParent(a.Anchor.transform, false);
        go.layer = LayerMask.NameToLayer("Interactive");
        var box = go.AddComponent<BoxCollider>();
        box.isTrigger = false;
        box.size = new Vector3(0.45f, 0.8f, 0.35f);
        box.center = new Vector3(0f, 1.35f, 0f);
        var ep = go.AddComponent(Il2CppType.Of<RaidDialogEntryPoint>())?.TryCast<RaidDialogEntryPoint>();
        if (ep == null) { UnityEngine.Object.Destroy(go); Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id}: could not add RaidDialogEntryPoint, she cannot be talked to."); return; }
        ep._traderId = a.Def.Trader;
        ep._pointId = a.Def.Point ?? a.Def.Id;
        ep._entryPoint = EFT.Dialogs.EDialogEntryPoint.InRaid;
        ep._isEnabled = true;
        ep._alwaysAvailable = true;
        ep._actionNameLocaleKey = string.IsNullOrEmpty(a.Def.Label) ? DefaultTalkKey : a.Def.Label;
        ep._interactionDistance = a.Def.Reach;
        ep._interactionDistanceSqr = a.Def.Reach * a.Def.Reach;
        go.SetActive(true);
        a.Ep = ep;
    }

    // ───────────────────────── 收 ─────────────────────────

    /// 门关了：收掉这个人
    static void Leave(Actor a)
    {
        Dispose(a);
        actors.Remove(a);
        if (pressed == a) { pressed = null; talking = false; }
        Plugin.L.LogInfo($"VisitAPI: hideout character {a.Def.Id}: condition no longer met, removed.");
    }

    /// 这个人出了错：记一条警告、东西收掉，留在名单里不再试
    static void Fail(Actor a, string why)
    {
        a.Failed = true;
        Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id}: {why}; she is not shown this time.");
        Dispose(a);
    }

    /// 还在加载就取消（原生自己收），加载完的用原生 Clear 放掉资源包、销毁模型；再销毁父物体
    static void Dispose(Actor a)
    {
        try
        {
            if (a.Task != null && !a.Task.IsCompleted) a.Cts?.Cancel();
            else a.Loader?.Clear();
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: hideout character {a.Def.Id}: releasing her model failed: {e.GetBaseException().Message}"); }
        try { if (a.Anchor != null) UnityEngine.Object.Destroy(a.Anchor); }
        catch { }
        a.Anchor = null;
        a.Loader = null;
        a.Rig = null;
        a.Life = null;
        a.Ep = null;
        a.Ready = false;
    }

    // ───────────────────────── 按 F ─────────────────────────

    /// 玩家按了 F 的这个原生入口是不是哪个藏身处角色的（按指针认，TriggerQuest.PressPatch 问）；是就开她的对话、回 true（原生那一下不跑）
    internal static bool Press(RaidDialogEntryPoint ep)
    {
        Actor who = null;
        if (ep != null)
            foreach (var a in actors)
                if (a.Ep != null && a.Ep.Pointer == ep.Pointer) { who = a; break; }
        if (who == null) return false;
        try { Talk(who); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: hideout character {who.Def.Id}: opening her dialogue failed: {e.GetBaseException().Message}"); }
        return true;
    }

    /// 开她的对话屏：写了节点的第一屏从那个节点开始（DialogStartPatches.Expect），没写从对话的入口开始。对话已经开着 / 一秒内连按的吞掉
    static void Talk(Actor a)
    {
        if (DialogEndFallback.ScreenOpen || VisitLoading.Busy || Time.unscaledTime - pressedAt < 1f) return;
        pressedAt = Time.unscaledTime;
        if (a.Def.Point != null) DialogStartPatches.Expect(a.Def.Point);
        else DialogStartPatches.Clear();
        if (!VisitPatches.OpenDialogue(a.Def.Trader)) return;
        pressed = a;
        talking = false;
        Plugin.L.LogInfo($"VisitAPI: hideout character {a.Def.Id}: F pressed, dialogue opens at {a.Def.Trader} <{a.Def.Node ?? "entry"}>.");
    }

    // ───────────────────────── 取数据 ─────────────────────────

    /// 全部藏身处角色；还没取到时是空的（取法见 ServerTable）
    static List<Def> All() => table.Get();

    /// 读服务端回的 `{ cast: [...], poses: { 名字: {...} }, motions: { 名字: {...} } }`：一条坏了只跳过这一条
    static List<Def> Parse(string json)
    {
        var list = new List<Def>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cast", out var cast) || cast.ValueKind != JsonValueKind.Array) return list;
            var poses = Poses(root);
            var motions = Motions(root);
            foreach (var e in cast.EnumerateArray())
            {
                try { var d = Read(e, poses, motions); if (d != null) list.Add(d); }
                catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: hideout character {ZoneSource.IdOf(e)} could not be read, skipped: {ex.GetBaseException().Message}"); }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read /visitapi/hideout, no hideout characters this session: " + e.GetBaseException().Message); }
        return list;
    }

    /// 回包里的姿势表（名字不分大小写）
    static Dictionary<string, PoseDef> Poses(JsonElement root)
    {
        var poses = new Dictionary<string, PoseDef>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("poses", out var all) || all.ValueKind != JsonValueKind.Object) return poses;
        foreach (var p in all.EnumerateObject())
        {
            try { var pose = PoseDef.Read(p.Value); if (pose != null) poses[pose.Id] = pose; }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: pose {p.Name} could not be read, skipped: {e.GetBaseException().Message}"); }
        }
        return poses;
    }

    /// 回包里的动作表（名字不分大小写）
    static Dictionary<string, MotionClip> Motions(JsonElement root)
    {
        var motions = new Dictionary<string, MotionClip>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("motions", out var all) || all.ValueKind != JsonValueKind.Object) return motions;
        foreach (var m in all.EnumerateObject())
        {
            try { motions[m.Name] = MotionClip.Read(m.Value); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: motion {m.Name} could not be read, skipped: {e.GetBaseException().Message}"); }
        }
        return motions;
    }

    /// 读一条：id、trader、node / point（服务端按节点算好的起点 id）、label、look（head / body / feet / hands）、at（x / y / z / facing）、reach（0.5～10 米）、
    /// pose / talkPose（姿势名）、会走动的那几样（StrollDef）、任务门（ZoneSource）。缺商人 / 外观 / 位置的不要。⚠️ 跑在后台线程：用托管的 Math，别碰 Unity 的类型
    static Def Read(JsonElement e, Dictionary<string, PoseDef> poses, Dictionary<string, MotionClip> motions)
    {
        var gate = ZoneSource.Read(e);
        if (gate == null) return null;
        var d = new Def
        {
            Id = gate.Id, Trader = Str(e, "trader"), Node = Str(e, "node"), Point = Str(e, "point"), Label = Str(e, "label"), Source = Str(e, "source"), Gate = gate
        };
        if (e.TryGetProperty("look", out var look) && look.ValueKind == JsonValueKind.Object)
        {
            d.Head = Str(look, "head");
            d.Body = Str(look, "body");
            d.Feet = Str(look, "feet");
            d.Hands = Str(look, "hands");
        }
        var placed = e.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Object;
        if (placed) (d.X, d.Y, d.Z, d.Facing) = (Num(at, "x") ?? 0f, Num(at, "y") ?? 0f, Num(at, "z") ?? 0f, Num(at, "facing") ?? 0f);
        if (Num(e, "reach") is { } reach) d.Reach = Math.Clamp(reach, 0.5f, 10f);
        if (Str(e, "pose") is { } pose) poses.TryGetValue(pose, out d.Pose);
        if (Str(e, "talkPose") is { } talk) poses.TryGetValue(talk, out d.TalkPose);
        (d.Poses, d.Stroll) = (poses, StrollDef.Read(e, motions, Str(e, "pose"), out var why));
        if (why != null) Plugin.L.LogWarning($"VisitAPI: hideout character {d.Id} cannot walk around ({why}), she stands at her place.");
        if (placed && !string.IsNullOrEmpty(d.Trader) && d.Head != null && d.Body != null && d.Feet != null && d.Hands != null) return d;
        Plugin.L.LogWarning($"VisitAPI: hideout character {d.Id} is incomplete (it needs trader, look.head / body / feet / hands and at) and was skipped.");
        return null;
    }
}
