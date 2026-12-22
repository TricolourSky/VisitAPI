using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;

namespace VisitAPI.Client;

/// 一个起了名字的姿势（内容包 `poses\*.json` 的一条）：`id`、`base`（人体模特动作控制器的状态名，底姿势）、`bodyYaw` / `headRest`（身体的正前比模型的「前」偏多少度、头转回多少度）；
/// 手臂：手腕 `wh`（右手，记在头上、脸的坐标）或 `wr` / `wl`（记在胸上）+ 手肘往哪弯 `hr` `hl` + 手指指哪 `fr` `fl` + 掌心朝哪 `nr` `nl`；手指 `cr` `cl`（四指三节各弯多少度）`gr` `gl`（每往小指一根多弯多少）`tr` `tl`（拇指）；头 `hd`；
/// 重心 `wt`（胯往右挪多少米、下沉多少米、右边抬高多少度）`sr` `sl`（两只脚挪多少）`kr` `kl`（膝盖往哪弯）；`breath` `sway`（呼吸 / 慢晃的幅度倍数）`period`（一口气几秒）；
/// 当聊天姿势用时还读 `blend`（换过来几秒）`hold`（聊完停几秒再换回去）`arc`（中途右手腕往前多绕多少米）和时间线 `tlh` `tlt` `tlr` `tll`（头 / 上身和脚 / 右臂 / 左臂：从哪开始、走多长）。
/// 位置 / 方向都按「画出来的身体」给：x 身体的右、y 上、z 身体的正前，原点在脚下（米）；脸的坐标是脸朝的方向当 z。
/// ⚠️ Read 跑在后台线程（开游戏预取），所以数存成 float，到主线程用的时候才造 Vector3。
sealed class PoseDef
{
    public string Id, Base = "standing";
    readonly Dictionary<string, float> nums = new(StringComparer.Ordinal);
    readonly Dictionary<string, float[]> vecs = new(StringComparer.Ordinal);

    /// 什么都不摆的姿势（只有聊天姿势、没写平时姿势时垫着）
    internal static readonly PoseDef Plain = new() { Id = "" };

    internal bool Has(string key) => vecs.ContainsKey(key);

    internal float N(string key, float fallback) => nums.TryGetValue(key, out var v) ? v : fallback;

    /// 一组数当向量（没写 = 全 0）。⚠️ 只在主线程调
    internal Vector3 V(string key) => vecs.TryGetValue(key, out var a) ? new Vector3(a[0], a[1], a[2]) : Vector3.zero;

    /// 两个数一组的（时间线的一段：从哪开始、走多长）；没写用给的
    internal (float, float) Pair(string key, float start, float span) => vecs.TryGetValue(key, out var a) ? (a[0], Math.Max(0.01f, a[1])) : (start, span);

    /// 这条手臂写全了没有（手腕 + 手肘往哪弯 + 手指指哪 + 掌心朝哪）；右手腕记在头上写 `wh`、记在胸上写 `wr`，左手腕 `wl`
    internal bool HasArm(string s) => (s == "r" ? Has("wh") || Has("wr") : Has("wl")) && Has("h" + s) && Has("f" + s) && Has("n" + s);

    /// 读一条姿势；没有 id 回 null。数字进 nums，2～3 个数字的数组进 vecs，别的不认
    internal static PoseDef Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var p = new PoseDef { Id = Shared.Str(e, "id") };
        if (string.IsNullOrWhiteSpace(p.Id)) return null;
        p.Base = Shared.Str(e, "base") ?? "standing";
        foreach (var f in e.EnumerateObject())
        {
            if (f.Value.ValueKind == JsonValueKind.Number) p.nums[f.Name] = (float)f.Value.GetDouble();
            else if (f.Value.ValueKind == JsonValueKind.Array && Triple(f.Value) is { } t) p.vecs[f.Name] = t;
        }
        return p;
    }

    /// 2～3 个数字的数组 → 三个数（第三个没写算 0）；不是就回 null
    static float[] Triple(JsonElement a)
    {
        var n = a.GetArrayLength();
        if (n < 2 || n > 3) return null;
        var t = new float[3];
        var i = 0;
        foreach (var x in a.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Number) return null;
            t[i++] = (float)x.GetDouble();
        }
        return t;
    }
}

/// 摆姿势的引擎，一个角色一个（HideoutCast 每帧调 Frame）：底姿势摆一次就停掉动作控制器，之后每帧把骨摆回底姿势再叠 重心（挪胯、两脚钉住重解腿）、
/// 呼吸和慢晃、两条手臂（两段 IK，手腕记在头 / 胸骨上跟着呼吸走）、手指；聊天时沿一条时间线从平时的姿势换到聊天的姿势，头 / 上身 / 脚三份看向玩家。
/// 位置读「画出来的那副骨架」：身体网格实际蒙在哪副骨上就读哪副（保比例的衣服带自己的骨架、照游戏骨架重摆，慢一帧；原版衣服两副是同一副），朝向写到动作控制器那副（Root_Joint）上。
/// ⚠️ 要在所有动画之后、衣服自己重摆骨架（Application.onBeforeRender）之前调，所以挂在 LateUpdate。
sealed class PoseRig
{
    /// 一口气里吸气占多少；吸到顶时腰 / 胸后仰、锁骨上抬、脖子和头往回点多少度
    const float Inhale = 0.42f, Lean2 = 0.5f, Lean3 = 1f, Shrug = 2f, Level = 0.75f;
    /// 看向玩家：头 / 上身各分多少、最多转多少度（剩下的转脚），头最多抬 / 低多少度，眼睛在头骨上面多少米
    const float HeadShare = 0.6f, HeadMax = 40f, ChestShare = 0.3f, ChestMax = 20f, PitchMax = 15f, EyeUp = 0.07f;
    /// 平时玩家走近了转头看一眼：最多转多少度（手跟着头走，不能多）；玩家在多偏的地方开始看 / 不看（度），走远多少米才不看
    const float GlanceMax = 25f, SeeFrom = 105f, SeeUntil = 125f, GlanceLeave = 0.5f;
    /// 重心：胯歪了以后腰 / 胸各反着找回几成，换姿势中途多沉多少米，站着时胯左右慢晃多少米
    const float RollBack2 = 0.4f, RollBack3 = 0.6f, Dip = 0.008f, ShiftSway = 0.004f;
    const float Tau = 6.2831853f, Deg = 57.29578f;
    /// 刚装上先让画出来的骨架在底姿势下过这么多帧，再算胸骨上的手腕目标（它比游戏骨架慢一帧）
    const int SettleFrames = 2;

    /// 每帧先摆回底姿势再动的骨（父在前、子在后）
    static readonly string[] Names =
    {
        "Base HumanSpine2", "Base HumanSpine3", "Base HumanRCollarbone", "Base HumanLCollarbone", "Base HumanNeck", "Base HumanHead",
        "Base HumanRUpperarm", "Base HumanRForearm1", "Base HumanRPalm", "Base HumanLUpperarm", "Base HumanLForearm1", "Base HumanLPalm"
    };
    static readonly string[] LegNames = { "Base HumanRThigh1", "Base HumanRCalf", "Base HumanRFoot", "Base HumanLThigh1", "Base HumanLCalf", "Base HumanLFoot" };

    /// 一条手臂在一个姿势里的样子：手腕记在头上还是胸上、记下的位置（骨自己的坐标）、手肘往哪弯、手指指哪、掌心朝哪（模型坐标）
    struct Half
    {
        public bool OnHead;
        public Vector3 Raw, Wrist, Hint, Fwd, Normal;
    }

    sealed class Arm
    {
        public Transform Upper, Fore, Palm, Drawn;
        /// 手掌骨的朝向和「手指方向 / 掌心方向」之间的固定关系
        public Quaternion PalmC, LastRot;
        public Half A, B;
        /// 画出来的手腕比游戏手腕偏多少（游戏手掌自己的坐标里，每帧拿上一帧的结果现量）
        public Vector3 Fit, LastPos;
        public bool HaveLast;
        /// 换姿势中途手腕往身体正前多绕多少米；在时间线上从哪开始、走多长；手指上次摆的混合量
        public float Arc, Start, Span, Bent = -1f;
        public readonly List<Transform> Fingers = new();
        public readonly List<Quaternion> FingerBase = new();
        public readonly List<Vector3> FingerA = new(), FingerB = new();
    }

    readonly PoseDef a, b;
    readonly Transform root, anchor;
    readonly float headRest, breath, sway, period, blend, hold;
    readonly (float Start, float Span) tlHead, tlBody;
    readonly Transform[] tb = new Transform[Names.Length], legs = new Transform[LegNames.Length];
    readonly Quaternion[] baseRot = new Quaternion[Names.Length], legRot = new Quaternion[LegNames.Length];
    readonly Vector3[] footPos = new Vector3[2];
    readonly Quaternion[] footRot = new Quaternion[2];
    Transform pelvis, vHead, vSp3;
    Vector3 pelvisPos, wtA, wtB, stepR, stepL, kneeR, kneeL;
    Quaternion pelvisRot, headA, headB, bodyQ, faceQ;
    Arm right, left;
    bool hasWeight, wasTalking, glancing;
    int settle = SettleFrames;
    float baseYaw, w, holdUntil, yawAt, headYaw, chestYaw, headPitch, feetYaw, glanceYaw, glancePitch, vGlanceYaw, vGlancePitch;
    /// 聊天时头、上身、脚该转多少度，头该抬多少度（上面那四个慢慢追过来）
    float toHead, toChest, toFeet, toPitch;

    /// 装好、站稳了（手腕目标也算好了）
    internal bool Settled => settle <= 0;

    Transform Sp2 => tb[0];
    Transform Sp3 => tb[1];
    Transform Neck => tb[4];
    Transform Head => tb[5];

    PoseRig(Transform model, Transform anchor, PoseDef idle, PoseDef talk, float yaw)
    {
        root = model;
        this.anchor = anchor;
        a = idle;
        b = talk;
        baseYaw = yaw;
        headRest = a.N("headRest", 0f);
        breath = a.N("breath", 1f);
        sway = a.N("sway", 1f);
        period = Math.Max(1.5f, a.N("period", 4.2f));
        blend = Math.Max(0.1f, b.N("blend", 1.25f));
        hold = Math.Max(0f, b.N("hold", 0.8f));
        tlHead = b.Pair("tlh", 0f, 0.45f);
        tlBody = b.Pair("tlt", 0.10f, 0.70f);
    }

    /// 给造好的模型装上姿势（idle 平时、talk 聊天，可以只给一个）；skin = 身体那件衣服的物体，yaw = 父物体平时的朝向。装不上回 null、why 写原因
    internal static PoseRig Build(Transform model, Transform anchor, Animator an, Transform skin, PoseDef idle, PoseDef talk, float yaw, out string why)
    {
        var rig = new PoseRig(model, anchor, idle ?? PoseDef.Plain, talk ?? idle ?? PoseDef.Plain, yaw);
        try { why = rig.Setup(an, skin); }
        catch (Exception e) { why = e.GetBaseException().Message; }
        return why == null ? rig : null;
    }

    // ───────────────────────── 装 ─────────────────────────

    /// 摆一次底姿势、停掉动作控制器，认骨、量静止数据。缺东西回原因
    string Setup(Animator an, Transform skin)
    {
        an.enabled = true;
        an.Play(a.Base);
        an.Update(0f);
        an.enabled = false;
        var joint = root.Find("Root_Joint");
        if (joint == null) return "the model has no Root_Joint";
        var game = Index(joint);
        for (var i = 0; i < Names.Length; i++)
        {
            if (!game.TryGetValue(Names[i], out tb[i])) return "bone missing: " + Names[i];
            baseRot[i] = tb[i].localRotation;
        }
        bodyQ = Quaternion.Euler(0f, a.N("bodyYaw", 0f), 0f);
        faceQ = Quaternion.Euler(0f, headRest, 0f);
        var why = SetupLegs(game);
        if (why != null) return why;
        var drawn = Drawn(skin, pelvis);
        if (!drawn.TryGetValue(Names[5], out vHead) || !drawn.TryGetValue(Names[1], out vSp3)) return "the drawn skeleton has no head / chest bone";
        headA = baseRot[5] * Quaternion.Euler(a.V("hd"));
        headB = baseRot[5] * Quaternion.Euler(b.V("hd"));
        right = MakeArm(game, drawn, "R", 6, b.N("arc", 0.05f), b.Pair("tlr", 0.08f, 0.80f));
        left = MakeArm(game, drawn, "L", 9, 0f, b.Pair("tll", 0.25f, 0.75f));
        return null;
    }

    /// 胯、两条腿（大腿根 → 小腿 → 脚）和重心的数；脚的落点 / 朝向记成模型坐标，每帧把脚钉回去
    string SetupLegs(Dictionary<string, Transform> game)
    {
        if (!game.TryGetValue("Base HumanPelvis", out pelvis)) return "bone missing: Base HumanPelvis";
        for (var i = 0; i < LegNames.Length; i++)
        {
            if (!game.TryGetValue(LegNames[i], out legs[i])) return "bone missing: " + LegNames[i];
            legRot[i] = legs[i].localRotation;
        }
        pelvisPos = pelvis.localPosition;
        pelvisRot = pelvis.localRotation;
        var inv = Quaternion.Inverse(root.rotation);
        for (var s = 0; s < 2; s++)
        {
            footPos[s] = root.InverseTransformPoint(legs[s * 3 + 2].position);
            footRot[s] = inv * legs[s * 3 + 2].rotation;
        }
        hasWeight = a.Has("wt") || b.Has("wt") || a.Has("sr") || a.Has("sl");
        wtA = a.V("wt");
        wtB = b.Has("wt") ? b.V("wt") : wtA;
        stepR = bodyQ * a.V("sr");
        stepL = bodyQ * a.V("sl");
        kneeR = a.Has("kr") ? a.V("kr") : Vector3.forward;
        kneeL = a.Has("kl") ? a.V("kl") : Vector3.forward;
        return null;
    }

    /// 画出来的那副骨架（骨名 → 骨）：身体那件衣服的蒙皮网格蒙着的胸骨，往上爬到它那副骨架的胯；找不到 / 原版衣服 = 游戏骨架自己
    internal static Dictionary<string, Transform> Drawn(Transform skin, Transform gamePelvis)
    {
        if (skin != null)
            foreach (var smr in skin.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var bones = smr.bones;
                for (var i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null || bones[i].name != Names[1]) continue;
                    for (var p = bones[i]; p != null; p = p.parent)
                        if (p.name == "Base HumanPelvis") return Index(p);
                }
            }
        return Index(gamePelvis);
    }

    /// top 和它底下所有节点按名字索引（同名取先遇到的）
    static Dictionary<string, Transform> Index(Transform top)
    {
        var map = new Dictionary<string, Transform>(StringComparer.Ordinal);
        foreach (var t in top.GetComponentsInChildren<Transform>(true)) map.TryAdd(t.name, t);
        return map;
    }

    /// 一条手臂（side = "R" / "L"，at = 大臂在 Names 里的下标）：两个姿势都没写这条手臂回 null（照底姿势垂着），只有一个写了就两个都用它
    Arm MakeArm(Dictionary<string, Transform> game, Dictionary<string, Transform> drawn, string side, int at, float arc, (float, float) span)
    {
        var s = side.ToLowerInvariant();
        var first = a.HasArm(s) ? a : b.HasArm(s) ? b : null;
        if (first == null || !drawn.TryGetValue(Names[at + 2], out var seen)) return null;
        var m = new Arm { Upper = tb[at], Fore = tb[at + 1], Palm = tb[at + 2], Drawn = seen, Arc = arc, Start = span.Item1, Span = span.Item2 };
        if (!game.TryGetValue("Base Human" + side + "Digit21", out var k2) || !game.TryGetValue("Base Human" + side + "Digit31", out var k3)
            || !game.TryGetValue("Base Human" + side + "Digit51", out var k5)) return null;
        // 掌心那一面 = 手指方向 × （食指根 − 小指根），左手反号
        var f = (k3.position - m.Palm.position).normalized;
        var n = Vector3.Cross(f, (k2.position - k5.position).normalized);
        m.PalmC = Quaternion.Inverse(Quaternion.LookRotation(f, (side == "R" ? n : -n).normalized)) * m.Palm.rotation;
        m.A = MakeHalf(first, s, first == a ? headA : headB);
        m.B = b.HasArm(s) ? MakeHalf(b, s, headB) : m.A;
        AddFingers(m, game, side, s);
        return m;
    }

    /// 一个姿势里这条手臂的数换成模型坐标；手腕记在头上的当场换成头骨自己的坐标，记在胸上的留到 Calibrate
    Half MakeHalf(PoseDef p, string s, Quaternion headLocal)
    {
        var h = new Half { OnHead = s == "r" && p.Has("wh") };
        var q = h.OnHead ? faceQ : bodyQ;
        h.Raw = p.V(h.OnHead ? "wh" : "w" + s);
        h.Hint = bodyQ * p.V("h" + s);
        h.Fwd = q * p.V("f" + s).normalized;
        h.Normal = q * p.V("n" + s).normalized;
        if (!h.OnHead) return h;
        // 头先摆到这个姿势「转回去」以后的样子再记，记完摆回底姿势
        var up = root.rotation * Vector3.up;
        Neck.rotation = Quaternion.AngleAxis(headRest * 0.4f, up) * Neck.rotation;
        Head.localRotation = headLocal;
        Head.rotation = Quaternion.AngleAxis(headRest * 0.6f, up) * Head.rotation;
        h.Wrist = Quaternion.Inverse(Head.rotation) * (root.rotation * (faceQ * h.Raw));
        Neck.localRotation = baseRot[4];
        Head.localRotation = baseRot[5];
        return h;
    }

    /// 这只手的 15 节手指：记原样、两个姿势各弯多少（`c` 四指三节各弯多少度、`g` 每往小指一根多弯多少、`t` 拇指）
    void AddFingers(Arm m, Dictionary<string, Transform> game, string side, string s)
    {
        for (var digit = 1; digit <= 5; digit++)
            for (var joint = 1; joint <= 3; joint++)
            {
                if (!game.TryGetValue("Base Human" + side + "Digit" + digit + joint, out var bone)) continue;
                m.Fingers.Add(bone);
                m.FingerBase.Add(bone.localRotation);
                m.FingerA.Add(Curl(a, s, digit, joint));
                m.FingerB.Add(Curl(b, s, digit, joint));
            }
    }

    /// 一节手指在一个姿势里弯多少（骨自己的轴，度）
    static Vector3 Curl(PoseDef p, string s, int digit, int joint)
    {
        if (digit == 1) return p.V("t" + s);
        Vector3 c = p.V("c" + s), g = p.V("g" + s);
        return new Vector3(0f, 0f, (joint == 1 ? c.x : joint == 2 ? c.y : c.z) + (digit - 2) * (joint == 1 ? g.x : g.y));
    }

    /// 记在胸上的手腕目标：画出来的胸骨位置 + 游戏胸骨的朝向。⚠️ 要等画出来的骨架在底姿势下站稳了再算（见 SettleFrames）
    void Calibrate()
    {
        var inv = Quaternion.Inverse(Sp3.rotation);
        var rr = root.rotation;
        Vector3 rp = root.position, cp = vSp3.position;
        foreach (var m in new[] { right, left })
        {
            if (m == null) continue;
            if (!m.A.OnHead) m.A.Wrist = inv * (rp + rr * (bodyQ * m.A.Raw) - cp);
            if (!m.B.OnHead) m.B.Wrist = inv * (rp + rr * (bodyQ * m.B.Raw) - cp);
        }
    }

    // ───────────────────────── 每帧 ─────────────────────────

    /// 从走动换过来接手（骨头已经摆回底姿势）：脸平时朝 facing 度；talking = 直接从聊天的样子开始（走到半路被叫住）
    internal void Enter(float facing, bool talking)
    {
        Face(facing);
        (w, wasTalking, holdUntil, yawAt) = (talking ? 1f : 0f, talking, 0f, float.NaN);
        headYaw = chestYaw = headPitch = feetYaw = toHead = toChest = toPitch = toFeet = glanceYaw = glancePitch = vGlanceYaw = vGlancePitch = 0f;
        glancing = false;
        if (talking) LookAt();
        Follow(9f);
        foreach (var m in new[] { right, left })
            if (m != null) (m.Bent, m.HaveLast) = (-1f, false);
    }

    /// 脸平时朝 facing 度（边转身边摆的时候每帧改）
    internal void Face(float facing)
    {
        if (baseYaw != facing - 180f - headRest) (baseYaw, yawAt) = (facing - 180f - headRest, float.NaN);
    }

    /// 每帧一次：推时间线（聊天 0 → 1，聊完停 hold 秒再回去）、转脚、摆姿势。开聊那一刻算好要看向哪；平时玩家走到 lookAt 米以内就看他一眼（0 = 不看）
    internal void Frame(float now, float dt, bool talking, float lookAt = 0f)
    {
        if (settle > 0)
        {
            if (--settle == 0) Calibrate();
            return;
        }
        if (talking && !wasTalking)
        {
            LookAt();
            if (w <= 0f) Follow(9f);
        }
        if (!talking && wasTalking) holdUntil = now + hold;
        wasTalking = talking;
        if (talking) w = Math.Min(1f, w + dt / blend);
        else if (now >= holdUntil) w = Math.Max(0f, w - dt / blend);
        Follow(dt);
        var turn = feetYaw * Seg(w, tlBody.Start, tlBody.Span);
        if (turn != yawAt)
        {
            yawAt = turn;
            anchor.rotation = Quaternion.Euler(0f, baseYaw + turn, 0f);
        }
        Glance(dt, lookAt);
        Pose(now, w);
    }

    /// 玩家镜头在她脸原来朝的方向的哪一边、差多少度（只看水平）、比她的眼睛高多少度、多远；没有镜头 / 就在她身上回 false
    bool Sight(out float side, out float up, out float far)
    {
        side = up = far = 0f;
        var cam = Camera.main;
        if (cam == null) return false;
        var eye = cam.transform.position;
        var to = eye - anchor.position;
        far = MathF.Sqrt(to.x * to.x + to.z * to.z);
        if (far <= 0.1f) return false;
        side = ((MathF.Atan2(to.x, to.z) * Deg - (baseYaw + 180f + headRest)) % 360f + 540f) % 360f - 180f;
        up = MathF.Atan2(eye.y - (vHead.position.y + EyeUp), far) * Deg;
        return true;
    }

    /// 开聊：看向玩家，拆给头 / 上身 / 脚；头再按镜头高低抬 / 低
    void LookAt()
    {
        if (!Sight(out var look, out var up, out _)) return;
        toHead = Math.Clamp(look * HeadShare, -HeadMax, HeadMax);
        toChest = Math.Clamp(look * ChestShare, -ChestMax, ChestMax);
        toFeet = look - toHead - toChest;
        toPitch = Math.Clamp(up, -PitchMax, PitchMax);
    }

    /// 转向玩家的那几份追上该转的（每秒最多 120 度）：刚聊完还没换回去又开聊、玩家换了地方时不会猛地一扭
    void Follow(float dt)
    {
        (headYaw, chestYaw) = (Calc.Toward(headYaw, toHead, 120f * dt), Calc.Toward(chestYaw, toChest, 120f * dt));
        (feetYaw, headPitch) = (Calc.Toward(feetYaw, toFeet, 120f * dt), Calc.Toward(headPitch, toPitch, 120f * dt));
    }

    /// 平时（没在聊天）玩家走到 within 米以内就转头看他：只转头和脖子；走远了 / 绕到背后 / 在俯视就慢慢转回来
    void Glance(float dt, float within)
    {
        float side = 0f, up = 0f, far = 0f;
        var near = within > 0f && w <= 0f && Sight(out side, out up, out far) && far < within + (glancing ? GlanceLeave : 0f)
            && Math.Abs(side) < (glancing ? SeeUntil : SeeFrom) && Math.Abs(up) < 60f;
        glancing = near;
        glanceYaw = Calc.Damp(glanceYaw, near ? Math.Clamp(side, -GlanceMax, GlanceMax) : 0f, ref vGlanceYaw, near ? 0.25f : 0.4f, 200f, dt);
        glancePitch = Calc.Damp(glancePitch, near ? Math.Clamp(up, -PitchMax, PitchMax) : 0f, ref vGlancePitch, near ? 0.25f : 0.4f, 120f, dt);
    }

    /// 摆一帧：t 秒，w 时间线 0 平时 … 1 聊天
    void Pose(float t, float w)
    {
        Measure(right);
        Measure(left);
        float eHd = Seg(w, tlHead.Start, tlHead.Span), eTw = Seg(w, tlBody.Start, tlBody.Span);
        Reset(eHd);
        var rr = root.rotation;
        var up = rr * Vector3.up;
        var sway1 = MathF.Sin(t * Tau / 11.3f);
        if (hasWeight) Shift(rr, up, eTw, sway1);
        var twist = Breathe(t, up, eHd, eTw, sway1);
        // 上身扭过以后的朝向：聊天姿势的方向照它给
        var rc = twist != 0f ? Quaternion.AngleAxis(twist, up) * rr : rr;
        if (right != null) Reach(right, rr, rc, Seg(w, right.Start, right.Span));
        if (left != null) Reach(left, rr, rc, Seg(w, left.Start, left.Span));
    }

    /// 画出来的手腕（衣服上一帧照我们上一帧摆的游戏手解出来的）比游戏手腕偏了多少
    static void Measure(Arm m)
    {
        // 衣服的手掌照抄游戏手掌的朝向；对不上 = 上一帧画的不是这里摆的样子（正从走动换过来），不量
        if (m == null || !m.HaveLast || Math.Abs(Quaternion.Dot(m.Drawn.rotation, m.LastRot)) < 0.99999f) return;
        var off = Quaternion.Inverse(m.LastRot) * (m.Drawn.position - m.LastPos);
        if (off.sqrMagnitude < 0.01f) m.Fit = Vector3.Lerp(m.Fit, off, 0.5f);
    }

    /// 要动的骨都摆回底姿势；头换成这一刻的姿势
    void Reset(float eHd)
    {
        if (hasWeight)
        {
            pelvis.localPosition = pelvisPos;
            pelvis.localRotation = pelvisRot;
            for (var i = 0; i < legs.Length; i++) legs[i].localRotation = legRot[i];
        }
        for (var i = 0; i < tb.Length; i++) tb[i].localRotation = baseRot[i];
        Head.localRotation = eHd <= 0f ? headA : eHd >= 1f ? headB : Quaternion.Slerp(headA, headB, eHd);
    }

    /// 重心：胯挪到支撑腿那边、往下沉一点、歪一点，腰 / 胸反着找回来（肩膀基本水平）；两只脚钉在落点上重新解腿
    void Shift(Quaternion rr, Vector3 up, float eTw, float sway1)
    {
        var rb = rr * bodyQ;
        var wt = eTw <= 0f ? wtA : eTw >= 1f ? wtB : Vector3.Lerp(wtA, wtB, eTw);
        var dip = eTw > 0f && eTw < 1f ? Dip * MathF.Sin(MathF.PI * eTw) : 0f;
        pelvis.position = pelvis.position + rb * Vector3.right * (wt.x + ShiftSway * sway1 * sway) - up * (wt.y + dip);
        var fwd = rb * Vector3.forward;
        Turn(pelvis, fwd, wt.z);
        Turn(Sp2, fwd, -wt.z * RollBack2);
        Turn(Sp3, fwd, -wt.z * RollBack3);
        var rp = root.position;
        Solve(legs[0], legs[1], legs[2], rp + rr * (footPos[0] + stepR), rb * kneeR);
        legs[2].rotation = rr * footRot[0];
        Solve(legs[3], legs[4], legs[5], rp + rr * (footPos[1] + stepL), rb * kneeL);
        legs[5].rotation = rr * footRot[1];
    }

    /// 呼吸（吸快呼慢，围着调好的姿势上下摆）+ 很慢的晃动（周期互不成倍数）+ 看向玩家的那几份转动。回上身这一刻扭了多少度
    float Breathe(float t, Vector3 up, float eHd, float eTw, float sway1)
    {
        // 上身自己的左右 = 两个肩关节的连线（底姿势的身子可能是拧着的）
        var side = tb[6].position - tb[9].position;
        side = (side - up * Vector3.Dot(side, up)).normalized;
        var fwd = Vector3.Cross(side, up);
        var ph = t / period % 1f;
        var air = ph < Inhale ? Smooth(ph / Inhale) : 1f - Smooth((ph - Inhale) / (1f - Inhale));
        var bb = (air * 2f - 1f) * breath;
        float s2 = Wave(t, 17.9f, 1.3f), s3 = Wave(t, 7.7f, 0.4f), s4 = Wave(t, 13.1f, 2.1f), s5 = Wave(t, 19.3f, 0.9f);
        // 聊天时头少晃（看着玩家）
        float hs = sway * (1f - 0.6f * eHd), twist = chestYaw * eTw;
        Turn(Sp2, side, -Lean2 * bb);
        Turn(Sp2, fwd, 0.35f * sway1 * sway);
        if (twist != 0f) Turn(Sp2, up, 0.4f * twist);
        Turn(Sp3, side, -Lean3 * bb);
        Turn(Sp3, up, 0.6f * s2 * sway + 0.6f * twist);
        Turn(tb[2], fwd, Shrug * bb);
        Turn(tb[3], fwd, -Shrug * bb);
        Turn(Neck, side, Level * bb);
        Turn(Neck, up, headRest * 0.4f + glanceYaw * 0.35f);
        Turn(Head, side, Level * bb + 0.8f * s3 * hs - headPitch * eHd - glancePitch);
        Turn(Head, up, headRest * 0.6f + 1.5f * s4 * hs + headYaw * eHd + glanceYaw * 0.65f);
        Turn(Head, fwd, 0.6f * s5 * hs);
        return twist;
    }

    /// 一条手臂：先定手掌最后朝哪 → 画出来的手腕目标 → 扣掉衣服带来的偏移得到游戏手腕目标 → 解 → 手指
    void Reach(Arm m, Quaternion rr, Quaternion rc, float e)
    {
        Vector3 fwd = rr * m.A.Fwd, normal = rr * m.A.Normal, hint = rr * m.A.Hint;
        var target = Target(m.A);
        if (e > 0f)
        {
            fwd = Vector3.Slerp(fwd, rc * m.B.Fwd, e);
            normal = Vector3.Slerp(normal, rc * m.B.Normal, e);
            hint = Vector3.Lerp(hint, rc * m.B.Hint, e);
            target = Vector3.Lerp(target, Target(m.B), e);
            if (e < 1f && m.Arc != 0f) target += rc * (bodyQ * Vector3.forward) * (m.Arc * MathF.Sin(MathF.PI * e));
        }
        var palm = PalmRot(fwd, normal, m.PalmC);
        Solve(m.Upper, m.Fore, m.Palm, target - palm * m.Fit, hint);
        m.Palm.rotation = palm;
        m.LastPos = m.Palm.position;
        m.LastRot = palm;
        m.HaveLast = true;
        if (e == m.Bent) return;
        // 手指只在混合量变了的时候重摆
        m.Bent = e;
        for (var i = 0; i < m.Fingers.Count; i++)
            m.Fingers[i].localRotation = m.FingerBase[i] * Quaternion.Euler(Vector3.Lerp(m.FingerA[i], m.FingerB[i], e));
    }

    /// 这个姿势的手腕这一刻该在哪（世界坐标）：记在头上的跟着头，记在胸上的跟着画出来的胸骨
    Vector3 Target(Half h) => h.OnHead ? vHead.position + Head.rotation * h.Wrist : vSp3.position + Sp3.rotation * h.Wrist;

    // ───────────────────────── 工具 ─────────────────────────

    /// 手掌朝向：手指指 fwd、掌心朝 palmDir（掌心方向先去掉和手指同向的那一份）
    static Quaternion PalmRot(Vector3 fwd, Vector3 palmDir, Quaternion c)
    {
        var n = palmDir - fwd * Vector3.Dot(palmDir, fwd);
        if (n.sqrMagnitude < 1e-6f) n = Vector3.up - fwd * Vector3.Dot(Vector3.up, fwd);
        return Quaternion.LookRotation(fwd, n.normalized) * c;
    }

    /// 两段骨 IK：把 upper → fore → hand 的末端拉到 target，中间关节朝 hint 那边弯（够不着就差一点伸直）
    internal static void Solve(Transform upper, Transform fore, Transform hand, Vector3 target, Vector3 hint)
    {
        Vector3 s = upper.position, e0 = fore.position;
        float la = (e0 - s).magnitude, lb = (hand.position - e0).magnitude;
        var to = target - s;
        var d = Math.Min(Math.Max(to.magnitude, Math.Abs(la - lb) + 0.005f), la + lb - 0.005f);
        var dir = to.normalized;
        var x = (la * la - lb * lb + d * d) / (2f * d);
        var h = MathF.Sqrt(Math.Max(0f, la * la - x * x));
        var bend = hint - dir * Vector3.Dot(hint, dir);
        bend = bend.sqrMagnitude < 1e-6f ? Vector3.up : bend.normalized;
        upper.rotation = Quaternion.FromToRotation(e0 - s, s + dir * x + bend * h - s) * upper.rotation;
        var e1 = fore.position;
        fore.rotation = Quaternion.FromToRotation(hand.position - e1, s + dir * d - e1) * fore.rotation;
    }

    /// 绕世界里的一根轴转多少度
    static void Turn(Transform t, Vector3 axis, float deg) => t.rotation = Quaternion.AngleAxis(deg, axis) * t.rotation;

    static float Smooth(float x) => x * x * (3f - 2f * x);

    static float Wave(float t, float seconds, float phase) => MathF.Sin(t * Tau / seconds + phase);

    /// 时间线上的一段：w 走到 start 才开始、再走 span 到头；缓入缓出
    static float Seg(float w, float start, float span)
    {
        var x = (w - start) / span;
        if (x <= 0f) return 0f;
        if (x >= 1f) return 1f;
        return x * x * x * (x * (6f * x - 15f) + 10f);
    }
}
