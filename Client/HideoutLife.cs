using System;
using System.Collections.Generic;
using System.Diagnostics;
using Comfort.Common;
using EFT;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using static VisitAPI.Client.Shared;   // WarnOnce
using Num = System.Numerics;

namespace VisitAPI.Client;

/// 会走动的藏身处角色（HideoutCast 每帧调 Frame）：HideoutStroll 决定干什么、BodySolver 算骨头，这里把它们接到游戏上 ——
/// 开头几帧在地板底下量她的两副骨架（摆 T 字姿势）、装好各站点的站姿（PoseRig），然后摆到一个站点；之后每帧：玩家在哪 → 下一步 → 写骨头。
/// 走动和站姿互换时从画着的样子慢慢过渡；动身前探一遍能站的格子；玩家回了主菜单再进来，她换个地方。
/// ⚠️ 要在所有动画之后、衣服自己重摆骨架（Application.onBeforeRender）之前调，所以挂在 LateUpdate
sealed class HideoutLife
{
    /// 人体模特动作控制器里的 T 字姿势（动作数据是对着它换算的）；摆好以后等几帧再量（画出来的骨架比游戏骨架慢一帧）
    const string RestPose = "t_pose";
    const int Wait = 2;
    /// 换姿势多少秒；站着换的时候两只脚各挪一步，抬多高（米）
    const float FadeFor = 0.8f, StepUp = 0.03f;
    /// 探格子：每帧最多几毫秒；一个人多粗多高、相邻两格的地板最多差多少、离地多高开始算挡路（米）；路线和站点外面多探几米
    const double ScanMs = 1.5;
    const float Radius = 0.28f, Tall = 1.7f, StepOver = 0.15f, Lift = 0.3f, ScanMore = 4f;
    /// 玩家在主菜单待了多少秒以上再进藏身处，她换个地方
    const float AwayFor = 10f;

    /// 一个装好的站姿：名字、引擎、它的底姿势（all 每根骨的本地朝向、胯的本地位置）
    sealed class Stance
    {
        public string Name;
        public PoseRig Rig;
        public Quaternion[] Rest;
        public Vector3 Hip;
    }

    readonly StrollDef def;
    readonly HideoutStroll stroll;
    readonly Transform anchor, model, bodySkin, legSkin;
    readonly Animator animator;
    readonly PoseDef talkPose;
    readonly List<PoseDef> toBuild = new();
    readonly List<Stance> stances = new();
    readonly Transform[] bones = new Transform[BodyShape.Bones.Length], ownPalm = new Transform[2];
    /// 换姿势开始时：两只脚在哪、朝哪、膝盖往哪弯
    readonly Vector3[] fromFoot = new Vector3[2], fromKnee = new Vector3[2];
    readonly Quaternion[] fromFootRot = new Quaternion[2];
    readonly Num.Vector3[] footAt = new Num.Vector3[2];
    readonly Num.Quaternion[] footRot = new Num.Quaternion[2];
    Transform[] all;
    /// 整副骨架：换姿势从哪个样子换过来、要换成的样子（混之前的）、模特站着的底
    Quaternion[] from, aim, restStand;
    Stance walking, building, active;
    /// 这次是边转身边换的：脚一直听转身的，不另外挪步
    bool byTurn;
    BodySolver solver;
    Transform ownChest, ownHead;
    Camera cam;
    int stage, wait, hipAt;
    float modelTurn, fadeT = FadeFor, nextLook, seenAt;
    Vector3 fromHip;
    Quaternion fromHipRot;

    WalkMap map;
    readonly Queue<(int X, int Z, float Y)> todo = new();
    readonly HashSet<(int X, int Z)> tried = new();
    readonly Il2CppReferenceArray<Collider> touched = new(16);
    (int X0, int X1, int Z0, int Z1) area;
    int mask;

    /// 按 F 的点（HideoutCast 挂的），每帧跟着她的胸口和头走
    public Transform TalkPoint;
    internal bool Ready => stage > 2;
    internal string Where => $"{stroll.Now} at {stroll.Here?.Id ?? "the way to " + (stroll.Goal?.Id ?? "nowhere")}";

    /// poses = 站点会用到的站姿（名字 → 数据），talk = 聊天的姿势（没有 = null）；bodySkin / legSkin = 上衣 / 裤子那件衣服的物体
    internal HideoutLife(StrollDef def, Dictionary<string, PoseDef> poses, PoseDef talk, Transform anchor, Transform model, Animator animator, Transform bodySkin, Transform legSkin)
    {
        (this.def, this.anchor, this.model, this.animator, this.bodySkin, this.legSkin, talkPose) = (def, anchor, model, animator, bodySkin, legSkin, talk);
        foreach (var s in def.Spots)
            if (s.Acts.Count == 0 && !string.IsNullOrEmpty(s.Pose) && poses.TryGetValue(s.Pose, out var p) && !toBuild.Contains(p)) toBuild.Add(p);
        if (toBuild.Count == 0 && talk != null) toBuild.Add(PoseDef.Plain);
        stroll = new HideoutStroll(def, new System.Random(), talk != null);
    }

    static Num.Vector3 N(Vector3 v) => new(v.x, v.y, v.z);
    static Num.Quaternion N(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 U(Num.Vector3 v) => new(v.X, v.Y, v.Z);
    static Quaternion U(Num.Quaternion q) => new(q.X, q.Y, q.Z, q.W);

    // ───────────────────────── 准备 ─────────────────────────

    /// 开头几帧，一步一步来：T 字姿势 → 量骨架 → 一个个装站姿（各要等它站稳）→ 摆到一个站点。缺东西就抛（HideoutCast 兜住，她照老办法站着）
    void Prepare(float now, float dt)
    {
        if (wait-- > 0) return;
        if (stage == 0)
        {
            Collect();
            restStand = Locals();
            animator.enabled = true;
            animator.Play(RestPose);
            animator.Update(0f);
            animator.enabled = false;
            (stage, wait) = (1, Wait);
        }
        else if (stage == 1)
        {
            solver = new BodySolver(Measure(), def.Idle);
            (stroll.Speed, stroll.Solver) = (solver.Pace(def.Walk), solver);
            Curl();
            def.Round(true);         // 转身动作的镜像先造好，头一次转身不卡
            walking = new Stance { Name = "", Rest = Locals(), Hip = bones[0].localPosition };
            stage = 2;
        }
        else if (!BuildStance(now, dt))
        {
            stage = 3;
            seenAt = now;
            Move();
        }
    }

    /// 游戏骨架里的骨：要摆的 26 根、换底姿势 / 过渡时整副一起动的（名字 Base Human 开头的）
    void Collect()
    {
        var joint = model.Find("Root_Joint");
        if (joint == null) throw new InvalidOperationException("the model has no Root_Joint");
        var list = new List<Transform>();
        foreach (var t in joint.GetComponentsInChildren<Transform>(true))
        {
            if (!t.name.StartsWith("Base Human", StringComparison.Ordinal)) continue;
            list.Add(t);
            var i = Array.IndexOf(BodyShape.Bones, t.name.Substring(10));
            if (i >= 0 && bones[i] == null) bones[i] = t;
            if (i == BodyShape.Pelvis) hipAt = list.Count - 1;
        }
        all = list.ToArray();
        (from, aim) = (new Quaternion[all.Length], new Quaternion[all.Length]);
        for (var i = 0; i < bones.Length; i++)
            if (bones[i] == null) throw new InvalidOperationException("bone missing: Base Human" + BodyShape.Bones[i]);
        modelTurn = anchor.eulerAngles.y - model.eulerAngles.y;
    }

    Quaternion[] Locals() => Array.ConvertAll(all, t => t.localRotation);

    /// 整副骨架摆成 pose（胯在 hip，没写 = 不动）/ 读进 into
    void Put(Quaternion[] pose, Vector3? hip = null)
    {
        for (var i = 0; i < all.Length; i++) all[i].localRotation = pose[i];
        if (hip is { } at) bones[0].localPosition = at;
    }

    void Read(Quaternion[] into) { for (var i = 0; i < all.Length; i++) into[i] = all[i].localRotation; }

    /// 两副骨架现在都摆着 T 字姿势：量成模型坐标。画出来的那副：上身看上衣、腿看裤子；衣服没带自己的骨架 = 游戏骨架
    BodyShape Measure()
    {
        Dictionary<string, Transform> upper = PoseRig.Drawn(bodySkin, bones[0]), lower = PoseRig.Drawn(legSkin, bones[0]);
        var turn = Quaternion.Inverse(model.rotation);
        var s = new BodyShape();
        Num.Vector3 At(Dictionary<string, Transform> own, string name, Num.Vector3 other) => own.TryGetValue(name, out var t) ? N(model.InverseTransformPoint(t.position)) : other;
        for (var i = 0; i < bones.Length; i++)
        {
            s.Pos[i] = N(model.InverseTransformPoint(bones[i].position));
            s.Rot[i] = N(turn * bones[i].rotation);
            s.Own[i] = At(i >= BodyShape.Thigh ? lower : upper, "Base Human" + BodyShape.Bones[i], s.Pos[i]);
        }
        for (var k = 0; k < 2; k++)
        {
            string side = k == 0 ? "L" : "R", hand = "Base Human" + side + "Digit";
            s.Sole[k] = At(lower, "AD_" + side + "Sole", s.Own[BodyShape.Foot + k]);
            s.GameSole[k] = At(lower, "AD_" + side + "SoleRef", s.Own[BodyShape.Foot + k]);
            (s.Index[k], s.Middle[k], s.Pinky[k]) = (At(upper, hand + "21", default), At(upper, hand + "31", default), At(upper, hand + "51", default));
            if (!upper.TryGetValue("Base Human" + side + "Palm", out ownPalm[k])) ownPalm[k] = bones[BodyShape.Palm + k];
        }
        if (!upper.TryGetValue("Base HumanSpine3", out ownChest)) ownChest = bones[BodyShape.Chest];
        if (!upper.TryGetValue("Base HumanHead", out ownHead)) ownHead = bones[BodyShape.Head];
        return s;
    }

    /// 走动时的手：手指放松着弯一点（骨自己的 z 轴 = 往掌心弯）
    void Curl()
    {
        foreach (var t in all)
        {
            var at = t.name.IndexOf("Digit", StringComparison.Ordinal);
            if (at < 0 || t.name.Length != at + 7) continue;
            int digit = t.name[at + 5] - '0', joint = t.name[at + 6] - '0';
            t.localRotation = t.localRotation * Quaternion.Euler(0f, 0f, digit == 1 ? 10f : (joint == 1 ? 16f : joint == 2 ? 24f : 14f) + (digit - 2) * 4f);
        }
    }

    /// 装下一个站姿；都装完了回 false。装不上的那个少了（那些站点她就站着），记一条
    bool BuildStance(float now, float dt)
    {
        if (building != null)
        {
            building.Rig.Frame(now, dt, false);
            if (!building.Rig.Settled) return true;
            MarkFeet(building, now, dt);
            stances.Add(building);
            building = null;
        }
        if (toBuild.Count == 0) return false;
        var pose = toBuild[0];
        toBuild.RemoveAt(0);
        Put(restStand);
        var rig = PoseRig.Build(model, anchor, animator, bodySkin, pose == PoseDef.Plain ? null : pose, talkPose, anchor.eulerAngles.y, out var why);
        if (rig == null) WarnOnce("HideoutLife.pose." + pose.Id, $"hideout pose {pose.Id} could not be set up ({why}), she just stands at the places that use it.");
        else building = new Stance { Name = pose.Id, Rig = rig, Rest = Locals(), Hip = bones[0].localPosition };
        return true;
    }

    /// 量这个站姿里两只脚怎么踩（让它朝 0 度摆一帧）：转身就能直接往里落脚、从里面迈出来。聊天用第一个站姿
    void MarkFeet(Stance s, float now, float dt)
    {
        s.Rig.Enter(0f, false);
        s.Rig.Frame(now, dt, false);
        See();
        stroll.Stands[s.Name] = solver.Stance(N(model.position), 0f, footAt, footRot);
        if (stances.Count == 0) stroll.Stands[""] = stroll.Stands[s.Name];
    }

    /// 摆着站姿时：两只脚和胯在哪告诉 solver，转身就从那儿迈出去
    void See()
    {
        for (var k = 0; k < 2; k++) (footAt[k], footRot[k]) = (N(bones[BodyShape.Foot + k].position), N(bones[BodyShape.Foot + k].rotation));
        solver.See(N((bones[BodyShape.Thigh].position + bones[BodyShape.Thigh + 1].position) * 0.5f), footAt, footRot);
    }

    // ───────────────────────── 每帧 ─────────────────────────

    /// 每帧一次。engaged = 玩家对她按了 F（到对话屏关掉），talking = 对话屏已经开着
    internal void Frame(float now, float dt, bool engaged, bool talking)
    {
        if (!Ready) { Prepare(now, dt); return; }
        if (!Watched(now)) return;
        // 上一帧画出来的手在哪：要在挪父物体之前量
        if (active == walking)
            for (var s = 0; s < 2; s++) solver.Feel(s, N(ownPalm[s].position), N(ownPalm[s].rotation));
        else if (stroll.Pivot == null) See();
        if (stroll.WantMap && stroll.Map == null) Scan();
        var gaze = new Gaze { Within = def.LookAt, Always = engaged };
        var senses = Sense(engaged, ref gaze);
        stroll.Frame(dt, senses);
        if (Wanted() is var want && want != active) Switch(want, true);
        anchor.position = U(stroll.At);
        if (fadeT < FadeFor) Put(aim, active.Hip);
        if (active == walking) Walk(dt, gaze);
        else
        {
            var turning = stroll.Now == HideoutStroll.Doing.Turn;
            if (turning) Overlap(dt, gaze);
            active.Rig.Face(stroll.Yaw);
            active.Rig.Frame(now, dt, stroll.Chatting ? engaged || turning : talking && !turning, def.LookAt);       // 还在转的时候不开聊，转完才知道玩家在哪边
        }
        Blend(dt);
        if (TalkPoint != null) TalkPoint.position = (ownChest.position + ownHead.position) * 0.5f - new Vector3(0f, 1.38f, 0f);       // 盒子的中心在点上方 1.35 米：站着、坐着、躺着都罩住胸口到头
    }

    /// 走动那套摆一帧
    void Walk(float dt, in Gaze gaze)
    {
        anchor.rotation = Quaternion.Euler(0f, stroll.Yaw + modelTurn, 0f);
        solver.Solve(stroll.Body, N(model.position), stroll.Yaw, dt, stroll.Acting, gaze, stroll.Pivot);
        bones[0].SetPositionAndRotation(U(solver.PelvisAt), U(solver.World[0]));
        for (var i = 1; i < bones.Length; i++) bones[i].rotation = U(solver.World[i]);
    }

    /// 边转身边摆站姿：先照转身摆一遍、记成「从」，再把站姿那套摆回来
    void Overlap(float dt, in Gaze gaze)
    {
        var was = anchor.rotation;
        Put(walking.Rest);
        Walk(dt, gaze);
        Remember();
        anchor.rotation = was;
        Put(aim, active.Hip);
    }

    /// 有没有人看着藏身处：回了主菜单，藏身处还挂在后台、只是没有主相机了，那时不摆。待了一会儿再进来，她换了个地方（在藏身处里翻背包、聊天不算离开）
    bool Watched(float now)
    {
        if (now >= nextLook) (nextLook, cam) = (now + 0.25f, Camera.main);
        if (cam == null) return false;
        if (now - seenAt > AwayFor) Move();
        seenAt = now;
        return true;
    }

    /// 摆到随便一个站点，当她早就在那儿了
    void Move()
    {
        stroll.Place();
        (map, fadeT) = (null, FadeFor);
        anchor.position = U(stroll.At);
        Switch(Wanted(), false);
    }

    /// 玩家在哪、眼睛在哪。俯视时玩家停在地底下几百米，当他不在
    Senses Sense(bool engaged, ref Gaze gaze)
    {
        var s = new Senses { Engaged = engaged };
        var me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
        if (me == null) return s;
        var at = me.Position;
        if (Math.Abs(at.y - stroll.At.Y) > 2f) return s;
        (s.HasPlayer, s.Player) = (true, N(at));
        var eye = at + new Vector3(0f, 1.6f, 0f);
        var seen = cam.transform.position;
        (gaze.Has, gaze.Eye) = (true, N((seen - eye).sqrMagnitude < 4f ? seen : eye));
        return s;
    }

    /// 这一刻该谁来摆：在站姿里、转身转到一半要摆站姿了 = 那个站点的（走到半路聊天的用第一个，只要它的聊天姿势），别的 / 没装上 = 走动的那套
    Stance Wanted()
    {
        if (stances.Count == 0 || (stroll.Now != HideoutStroll.Doing.Pose && !stroll.Landing)) return walking;
        return stroll.Chatting ? stances[0] : stances.Find(x => x.Name == (stroll.Here ?? stroll.Goal)?.Pose) ?? walking;
    }

    // ───────────────────────── 换姿势 ─────────────────────────

    /// 换人来摆：先记下画着的样子（fade 才慢慢换过去），骨头摆回新那套的底姿势，再交给它
    void Switch(Stance to, bool fade)
    {
        if (fade)
        {
            Remember();
            fadeT = 0f;
        }
        (active, byTurn) = (to, stroll.Pivot != null);
        Put(to.Rest, to.Hip);
        to.Rest.CopyTo(aim, 0);
        if (to == walking) solver.Reset();
        else to.Rig.Enter(stroll.Pivot?.Yaw ?? stroll.Yaw, stroll.Chatting);
    }

    /// 骨架现在的样子记成「从」
    void Remember()
    {
        Read(from);
        (fromHip, fromHipRot) = (bones[0].position, bones[0].rotation);
        for (var s = 0; s < 2; s++) (fromFoot[s], fromFootRot[s], fromKnee[s]) = LegOf(s);
    }

    /// 这条腿现在：脚在哪、朝哪，膝盖往哪弯
    (Vector3 At, Quaternion Rot, Vector3 Knee) LegOf(int s)
    {
        Vector3 top = bones[BodyShape.Thigh + s].position, end = bones[BodyShape.Foot + s].position;
        return (end, bones[BodyShape.Foot + s].rotation, (bones[BodyShape.Calf + s].position - (top + end) * 0.5f).normalized);
    }

    /// 换到 x 成时第 s 只脚换了几成：站着换 = 两只脚一先一后挪一小步（不在地上滑）；边转身边换 = 脚听转身的，落下以后才归站姿
    float Step(int s, float x)
    {
        if (!byTurn) return Calc.Smooth((x - (s == 0 ? 0.5f : 0.05f)) / 0.45f);
        return Calc.Smooth(active == walking ? x / 0.15f : stroll.Pivot == null ? 1f : (stroll.Pivot.Part - Pivot.Beat[4]) / (1f - Pivot.Beat[4]));
    }

    /// 过渡：整副骨架从记下的样子慢慢变成新摆的（先把新摆的记进 aim，下一帧开头摆回来 —— 手指这些不是每帧都摆的骨才不会停在半路），腿重新解
    void Blend(float dt)
    {
        if (fadeT >= FadeFor) return;
        Read(aim);
        fadeT += dt;
        float x = Math.Min(1f, fadeT / FadeFor), w = Calc.Smooth(x);
        Vector3 hip = bones[0].position;
        Quaternion hipRot = bones[0].rotation;
        var leg = new[] { LegOf(0), LegOf(1) };
        for (var i = 0; i < all.Length; i++)
            if (i != hipAt) all[i].localRotation = Quaternion.Slerp(from[i], aim[i], w);
        bones[0].SetPositionAndRotation(Vector3.Lerp(fromHip, hip, w), Quaternion.Slerp(fromHipRot, hipRot, w));
        for (var s = 0; s < 2; s++)
        {
            var step = Step(s, x);
            var to = Vector3.Lerp(fromFoot[s], leg[s].At, step);
            to.y += Math.Min(StepUp, (leg[s].At - fromFoot[s]).magnitude * 0.3f) * MathF.Sin(MathF.PI * step);
            PoseRig.Solve(bones[BodyShape.Thigh + s], bones[BodyShape.Calf + s], bones[BodyShape.Foot + s], to, Vector3.Slerp(fromKnee[s], leg[s].Knee, byTurn && active != walking ? w : step));
            bones[BodyShape.Foot + s].rotation = Quaternion.Slerp(fromFootRot[s], leg[s].Rot, step);
        }
    }

    // ───────────────────────── 探格子 ─────────────────────────

    /// 探一会儿能站的格子（每帧最多 ScanMs 毫秒）：从路线上的点和各站点旁边一格格漫出去；探完交给 stroll
    void Scan()
    {
        if (map == null) StartScan();
        var end = Stopwatch.GetTimestamp() + (long)(ScanMs * Stopwatch.Frequency / 1000.0);
        while (todo.Count > 0 && Stopwatch.GetTimestamp() < end)
        {
            var c = todo.Dequeue();
            for (var i = 0; i < 4; i++) Try(c.X + (i == 0 ? 1 : i == 1 ? -1 : 0), c.Z + (i == 2 ? 1 : i == 3 ? -1 : 0), c.Y);
        }
        if (todo.Count > 0) return;
        map.Seal();
        if (map.Count == 0) WarnOnce("HideoutLife.map", "found no walkable floor around the hideout character's places, she stays where she is.");
        stroll.Map = map;
        map = null;
    }

    /// 从头探：挡路的层 = 玩家自己会撞的那些（去掉玩家和按 F 的点），范围 = 路线 + 站点再往外 ScanMore 米
    void StartScan()
    {
        map = new WalkMap();
        todo.Clear();
        tried.Clear();
        var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
        int me = player != null ? player.gameObject.layer : LayerMask.NameToLayer("Player"), talk = LayerMask.NameToLayer("Interactive");
        mask = 0;
        for (var i = 0; i < 32; i++)
            if (i != me && i != talk && !Physics.GetIgnoreLayerCollision(me, i)) mask |= 1 << i;
        var seeds = new List<Num.Vector3> { stroll.At };
        foreach (var s in def.Spots) seeds.Add(s.Via ?? s.At);
        if (def.Lines != null)
            foreach (var p in def.Lines.Points) seeds.Add(p with { Y = stroll.At.Y });
        area = (int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        var more = (int)(ScanMore / WalkMap.Cell);
        foreach (var p in seeds)
        {
            int x = WalkMap.At(p.X), z = WalkMap.At(p.Z);
            area = (Math.Min(area.X0, x - more), Math.Max(area.X1, x + more), Math.Min(area.Z0, z - more), Math.Max(area.Z1, z + more));
        }
        foreach (var p in seeds)
            for (var i = 0; i < 25; i++) Try(WalkMap.At(p.X) + i % 5 - 2, WalkMap.At(p.Z) + i / 5 - 2, p.Y);
    }

    /// 看一格：没看过、在范围里、站得下就记下，接着从它往外漫
    void Try(int x, int z, float y0)
    {
        if (x < area.X0 || x > area.X1 || z < area.Z0 || z > area.Z1 || !tried.Add((x, z)) || !Stands(x, z, y0, out var y)) return;
        map.Add(x, z, y);
        todo.Enqueue((x, z, y));
    }

    /// 这一格站不站得下一个人：往下打一条线找地板（和旁边那格差不多高），再看一个人那么大的胶囊里有没有东西；她自己身上的碰撞体不算
    bool Stands(int x, int z, float y0, out float y)
    {
        float px = WalkMap.Mid(x), pz = WalkMap.Mid(z);
        y = y0;
        if (!Physics.Raycast(new Vector3(px, y0 + 0.6f, pz), Vector3.down, out var hit, 0.6f + StepOver + 0.05f, mask, QueryTriggerInteraction.Ignore)) return false;
        if (!Hers(hit.collider)) y = hit.point.y;
        if (Math.Abs(y - y0) > StepOver) return false;
        var n = Physics.OverlapCapsuleNonAlloc(new Vector3(px, y + Lift + Radius, pz), new Vector3(px, y + Tall - Radius, pz), Radius, touched, mask, QueryTriggerInteraction.Ignore);
        for (var i = 0; i < n; i++)
            if (!Hers(touched[i])) return false;
        return true;
    }

    bool Hers(Collider c) => c != null && c.transform.IsChildOf(anchor);
}
