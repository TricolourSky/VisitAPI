using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

namespace VisitAPI.Client;

// 藏身处角色「会走、会坐、会看人」里算的那一半：动作数据、照她的身材摆骨头、找路、下一步干什么。
// ⚠️ 这个文件不碰 Unity、不碰游戏（数学全用 System.Numerics，坐标和 Unity 一样：x 右、y 上、z 前），tests\HideoutTests 不开游戏就能跑它；读写骨头、探格子在 HideoutLife.cs。

/// 几个到处用的小算式
static class Calc
{
    internal const float Rad = 0.017453292f, Deg = 57.29578f;

    internal static Vector3 Rot(Quaternion q, Vector3 v) => Vector3.Transform(v, q);
    internal static Vector3 Flat(Vector3 v) => new(v.X, 0f, v.Z);
    internal static Vector3 Unit(Vector3 v) => v.LengthSquared() < 1e-12f ? Vector3.Zero : Vector3.Normalize(v);
    internal static Quaternion Around(Vector3 axis, float deg) => Quaternion.CreateFromAxisAngle(axis, deg * Rad);
    internal static float Smooth(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3f - 2f * x); }
    internal static float Toward(float a, float b, float step) => MathF.Abs(b - a) <= step ? b : a + MathF.Sign(b - a) * step;
    internal static Vector3 Toward(Vector3 a, Vector3 b, float step) => (b - a).Length() <= step ? b : a + Unit(b - a) * step;

    /// 从 yaw 转到 to 要转多少度（-180～180，正 = 右转）
    internal static float Turn(float yaw, float to) => ((to - yaw) % 360f + 540f) % 360f - 180f;

    /// 这个方向朝几度（0 = +z，顺时针）
    internal static float Yaw(Vector3 v) => MathF.Atan2(v.X, v.Z) * Deg;

    /// 把 a 的方向转到 b 的方向，转得最少的那个旋转
    internal static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        a = Unit(a);
        b = Unit(b);
        var d = Vector3.Dot(a, b);
        if (d < -0.999999f) return new Quaternion(Unit(Vector3.Cross(a, MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY)), 0f);
        return Quaternion.Normalize(new Quaternion(Vector3.Cross(a, b), 1f + d));
    }

    /// 从 a 转到 b 的角度，绕 axis 看顺着为正
    internal static float Signed(Vector3 a, Vector3 b, Vector3 axis) =>
        MathF.Acos(Math.Clamp(Vector3.Dot(Unit(a), Unit(b)), -1f, 1f)) * Deg * (Vector3.Dot(axis, Vector3.Cross(a, b)) < 0f ? -1f : 1f);

    /// 主方向 + 副方向定一个朝向（两副骨架用同样的两根方向各定一个，相除就是把一副对到另一副的旋转）
    internal static Quaternion Frame(Vector3 main, Vector3 side)
    {
        var f = Unit(main);
        var r = Unit(side - f * Vector3.Dot(side, f));
        var u = Vector3.Cross(f, r);
        // Matrix4x4 按行存三根轴
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(r.X, r.Y, r.Z, 0f, u.X, u.Y, u.Z, 0f, f.X, f.Y, f.Z, 0f, 0f, 0f, 0f, 1f)));
    }

    /// 正好两个数字的数组（`[x, z]`、`[最少, 最多]`）；不是回 null
    internal static (float A, float B)? Two(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 2 && e[0].ValueKind == JsonValueKind.Number && e[1].ValueKind == JsonValueKind.Number
            ? ((float)e[0].GetDouble(), (float)e[1].GetDouble()) : null;

    /// 有这个键、是字符串就回它，否则 null
    internal static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// 平滑地追上目标（同 Unity 的 SmoothDamp）：time = 大约几秒追上，max = 最快每秒多少
    internal static float Damp(float cur, float target, ref float vel, float time, float max, float dt)
    {
        float om = 2f / time, x = om * dt, ex = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        var gap = Math.Clamp(cur - target, -max * time, max * time);
        var step = (vel + om * gap) * dt;
        vel = (vel - om * step) * ex;
        return cur - gap + (gap + step) * ex;
    }
}

/// 某一刻的身体（模型坐标，米）：她画出来的两胯中点、两个脚踝、肩 → 手腕、膝和肘往哪弯；14 根骨相对参考姿势转了多少；前脚掌贴没贴地。成对的左在前
sealed class BodyPose
{
    public Vector3 Hip;
    public readonly Vector3[] Ankle = new Vector3[2], Knee = new Vector3[2], Arm = new Vector3[2], Elbow = new Vector3[2];
    public readonly Quaternion[] Q = new Quaternion[MotionClip.Bones.Length];
    public readonly bool[] Down = new bool[2];

    /// 变成 a 和 b 按 w 混的样子（0 = a、1 = b），贴地照 b；a、b 可以是自己
    internal void Mix(BodyPose a, BodyPose b, float w)
    {
        Hip = Vector3.Lerp(a.Hip, b.Hip, w);
        for (var s = 0; s < 2; s++)
        {
            Ankle[s] = Vector3.Lerp(a.Ankle[s], b.Ankle[s], w);
            Knee[s] = Vector3.Lerp(a.Knee[s], b.Knee[s], w);
            Arm[s] = Vector3.Lerp(a.Arm[s], b.Arm[s], w);
            Elbow[s] = Vector3.Lerp(a.Elbow[s], b.Elbow[s], w);
            Down[s] = b.Down[s];
        }
        for (var i = 0; i < Q.Length; i++) Q[i] = Quaternion.Slerp(a.Q[i], b.Q[i], w);
    }

    /// 胯换到 b 的地方、两只脚的脚尖转到 b 的方向（脚跟抬多高这些不动）
    internal void Stand(BodyPose b)
    {
        Hip = b.Hip;
        for (var s = 0; s < 2; s++)
        {
            var i = MotionClip.Foot + s;
            var turn = Calc.Around(Vector3.UnitY, Calc.Turn(Calc.Yaw(Calc.Rot(Q[i], Vector3.UnitZ)), Calc.Yaw(Calc.Rot(b.Q[i], Vector3.UnitZ))));
            (Q[i], Q[i + 2]) = (turn * Q[i], turn * Q[i + 2]);
        }
    }
}

/// 一段动作（内容包 `motions\*.json`，一个文件一段，tools\M37\pack_motion.py 出的）：每帧一个 BodyPose；走路的带速度，原地转身的带转多少度（里面的「转到几成」不用：身子怎么转听 Pivot 的）。
/// 还带着「照什么样的身体烘的」（腿长、臂长、几个方向），BodySolver 拿它换算到她身上
sealed class MotionClip
{
    internal static readonly string[] Bones =
        { "Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head", "LCollarbone", "RCollarbone", "LPalm", "RPalm", "LFoot", "RFoot", "LToe", "RToe" };
    internal const int Chest = 3, Head = 5, Collar = 6, Palm = 8, Foot = 10, Toe = 12;

    public string Id;
    public int Frames;
    /// 多长（秒）、走路每秒往前多少米、这段原地转身算多少度的（正 = 右转；0 = 不是转身）
    public float Seconds, Speed, Angle;
    public bool Loop;
    /// 烘的时候照的身体：腿长、臂长（米）、脚踝 → 前脚掌、锁骨指向肩的方向、手掌的朝向
    public float LegLength, ArmLength;
    public readonly Vector3[] ToToe = new Vector3[2], CollarTo = new Vector3[2];
    public readonly Quaternion[] PalmFrame = new Quaternion[2];
    float[] hip;
    readonly float[][] ankle = new float[2][], knee = new float[2][], arm = new float[2][], elbow = new float[2][], down = new float[2][], q = new float[Bones.Length][];

    /// 读一段；缺了东西、长度对不上就抛（调用方兜住，这一段不要）
    internal static MotionClip Read(JsonElement e)
    {
        var m = new MotionClip
        {
            Id = e.GetProperty("id").GetString(), Frames = e.GetProperty("frames").GetInt32(), Seconds = One(e, "seconds"), Speed = One(e, "speed"), Angle = One(e, "angle"),
            Loop = e.TryGetProperty("loop", out var loop) && loop.ValueKind == JsonValueKind.True
        };
        if (m.Frames < 2 || m.Seconds <= 0f) throw new FormatException("it has no frames");
        m.hip = m.Track(e, "hip", 3, true);
        for (var s = 0; s < 2; s++)
        {
            var side = s == 0 ? "L" : "R";
            m.ankle[s] = m.Track(e, "ankle" + side, 3, true);
            m.knee[s] = m.Track(e, "knee" + side, 3, true);
            m.arm[s] = m.Track(e, "arm" + side, 3, true);
            m.elbow[s] = m.Track(e, "elbow" + side, 3, true);
            m.down[s] = m.Track(e, "down" + side, 1, false);
        }
        var bones = e.GetProperty("bones");
        for (var b = 0; b < Bones.Length; b++) m.q[b] = m.Track(bones, Bones[b], 4, true);
        m.ReadBody(e.GetProperty("body"));
        return m;
    }

    /// 这只脚（0 左 1 右）第几秒离地、第几秒落下（离地好几次的算最长那次）；没离过地回 null
    internal (float Up, float Down)? Lift(int s)
    {
        var per = Seconds / (Frames - 1);
        (float Up, float Down)? best = null;
        for (var a = 0; down[s] != null && a < Frames; a++)
        {
            if (down[s][a] > 0.5f) continue;
            var b = a;
            while (b < Frames && down[s][b] < 0.5f) b++;
            if (best is not { } old || (b - a) * per > old.Down - old.Up) best = (a * per, b * per);
            a = b;
        }
        return best;
    }

    /// 左右反过来的同一段（左转 ↔ 右转）。她站着的样子左右不对称，所以只把「比第一帧多动了多少」反过来，头尾照样接得上待机
    internal MotionClip Mirrored()
    {
        var m = new MotionClip { Id = Id + " (mirrored)", Frames = Frames, Seconds = Seconds, Speed = Speed, Angle = -Angle, Loop = Loop, LegLength = LegLength, ArmLength = ArmLength };
        m.hip = Flip(hip, hip);
        for (var s = 0; s < 2; s++)
        {
            var o = 1 - s;
            (m.ankle[s], m.knee[s], m.arm[s], m.elbow[s], m.down[s]) = (Flip(ankle[o], ankle[s]), Flip(knee[o], knee[s]), Flip(arm[o], arm[s]), Flip(elbow[o], elbow[s]), down[o]);
            (m.ToToe[s], m.CollarTo[s], m.PalmFrame[s]) = (ToToe[s], CollarTo[s], PalmFrame[s]);
        }
        for (var b = 0; b < q.Length; b++) m.q[b] = FlipTurn(q[b < Collar ? b : b ^ 1], q[b]);
        return m;
    }

    /// 一条位置 / 方向轨迹：从 rest 的第一帧出发，照 move 动的量左右反着动
    static float[] Flip(float[] move, float[] rest)
    {
        var a = new float[move.Length];
        for (var i = 0; i < a.Length; i++) a[i] = rest[i % 3] + (move[i] - move[i % 3]) * (i % 3 == 0 ? -1f : 1f);
        return a;
    }

    /// 一条旋转轨迹，同上
    static float[] FlipTurn(float[] move, float[] rest)
    {
        var a = new float[move.Length];
        Quaternion back = Quaternion.Conjugate(Quat(move, 0, 0f)), from = Quat(rest, 0, 0f);
        for (var i = 0; i < a.Length; i += 4)
        {
            var d = new Quaternion(move[i], move[i + 1], move[i + 2], move[i + 3]) * back;
            var r = Quaternion.Normalize(new Quaternion(d.X, -d.Y, -d.Z, d.W) * from);
            (a[i], a[i + 1], a[i + 2], a[i + 3]) = (r.X, r.Y, r.Z, r.W);
        }
        return a;
    }

    /// 「照什么样的身体烘的」那一块
    void ReadBody(JsonElement body)
    {
        LegLength = One(body, "leg");
        ArmLength = One(body, "arm");
        if (LegLength <= 0f || ArmLength <= 0f) throw new FormatException("its body block has no leg / arm length");
        for (var s = 0; s < 2; s++)
        {
            var side = s == 0 ? "L" : "R";
            float[] t = Numbers(body, "toe" + side, 3), c = Numbers(body, "collar" + side, 3), p = Numbers(body, "palm" + side, 4);
            ToToe[s] = new Vector3(t[0], t[1], t[2]);
            CollarTo[s] = new Vector3(c[0], c[1], c[2]);
            PalmFrame[s] = Quaternion.Normalize(new Quaternion(p[0], p[1], p[2], p[3]));
        }
    }

    static float One(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : 0f;

    /// 一条轨迹（每帧 size 个数）；没有的话 need 就抛，不 need 回 null
    float[] Track(JsonElement e, string key, int size, bool need) => need || e.TryGetProperty(key, out _) ? Numbers(e, key, size * Frames) : null;

    /// 正好 count 个数的数组；不是就抛
    static float[] Numbers(JsonElement e, string key, int count)
    {
        if (!e.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != count) throw new FormatException($"'{key}' should be {count} numbers");
        var a = new float[count];
        var i = 0;
        foreach (var x in v.EnumerateArray()) a[i++] = (float)x.GetDouble();
        return a;
    }

    /// 第 t 秒的身体：循环的自己绕回去，不循环的停在两头；相邻两帧之间插值
    internal void Sample(float t, BodyPose to)
    {
        var at = (Loop ? t % Seconds : Math.Clamp(t, 0f, Seconds)) / Seconds * (Frames - 1);
        var i = Math.Clamp((int)at, 0, Frames - 2);
        var k = at - i;
        to.Hip = Vec(hip, i, k);
        for (var s = 0; s < 2; s++)
        {
            to.Ankle[s] = Vec(ankle[s], i, k);
            to.Knee[s] = Vec(knee[s], i, k);
            to.Arm[s] = Vec(arm[s], i, k);
            to.Elbow[s] = Vec(elbow[s], i, k);
            to.Down[s] = down[s] == null || down[s][Math.Clamp((int)MathF.Round(at), 0, Frames - 1)] > 0.5f;
        }
        for (var b = 0; b < q.Length; b++) to.Q[b] = Quat(q[b], i, k);
    }

    static Vector3 Vec(float[] a, int i, float k)
    {
        i *= 3;
        return Vector3.Lerp(new Vector3(a[i], a[i + 1], a[i + 2]), new Vector3(a[i + 3], a[i + 4], a[i + 5]), k);
    }

    static Quaternion Quat(float[] a, int i, float k)
    {
        i *= 4;
        return Quaternion.Normalize(Quaternion.Lerp(new Quaternion(a[i], a[i + 1], a[i + 2], a[i + 3]), new Quaternion(a[i + 4], a[i + 5], a[i + 6], a[i + 7]), k));
    }
}

/// 她的两副骨架摆成 T 字姿势时量到的（模型坐标：原点在脚下、脸朝 +z）：游戏骨架 26 根骨的位置 / 朝向；画出来的那副同名骨的位置（保比例的衣服自带一副骨架，原版衣服 = 游戏骨架自己）、
/// 她的鞋底和游戏的鞋底（没有记号的 = 脚踝自己）、食指 / 中指 / 小指根。成对的左在前
sealed class BodyShape
{
    internal static readonly string[] Bones =
    {
        "Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head", "LCollarbone", "RCollarbone", "LUpperarm", "RUpperarm", "LForearm1", "RForearm1", "LForearm2", "RForearm2",
        "LForearm3", "RForearm3", "LPalm", "RPalm", "LThigh1", "RThigh1", "LCalf", "RCalf", "LFoot", "RFoot", "LToe", "RToe"
    };
    internal const int Pelvis = 0, Spine2 = 2, Chest = 3, Neck = 4, Head = 5, Collar = 6, Upper = 8, Fore = 10, Fore2 = 12, Fore3 = 14, Palm = 16, Thigh = 18, Calf = 20, Foot = 22, Toe = 24;
    /// 躯干那 8 根（胯～锁骨）各接在哪根上
    internal static readonly int[] Parent = { -1, Pelvis, 1, Spine2, Chest, Neck, Chest, Chest };

    public readonly Vector3[] Pos = new Vector3[Bones.Length], Own = new Vector3[Bones.Length];
    public readonly Quaternion[] Rot = new Quaternion[Bones.Length];
    public readonly Vector3[] Sole = new Vector3[2], GameSole = new Vector3[2], Index = new Vector3[2], Middle = new Vector3[2], Pinky = new Vector3[2];
}

/// 一只踩在地上的脚：前脚掌在哪（世界坐标，高度不看）、脚尖朝几度
struct Tread
{
    public Vector3 Ball;
    public float Yaw;

    /// 身体 p 的第 s 只脚踩在哪：人站在 at、脸朝 yaw 度、比动作里的身体大 size 倍；toe = 动作里的脚踝 → 前脚掌
    internal static Tread Of(BodyPose p, int s, Vector3 toe, Vector3 at, float yaw, float size)
    {
        var q = p.Q[MotionClip.Foot + s];
        var ball = Calc.Flat(p.Ankle[s] + Calc.Rot(q, toe)) * size;
        return new Tread { Ball = Calc.Flat(at) + Calc.Rot(Calc.Around(Vector3.UnitY, yaw), ball), Yaw = yaw + Calc.Yaw(Calc.Rot(q, Calc.Flat(toe))) };
    }

    /// 从前脚掌往脚尖那边 far 米（负 = 往脚跟）、往右 right 米的地方
    internal readonly Vector3 Along(float far, float right = 0f)
    {
        float sin = MathF.Sin(Yaw * Calc.Rad), cos = MathF.Cos(Yaw * Calc.Rad);
        return Ball + new Vector3(sin * far + cos * right, 0f, cos * far - sin * right);
    }
}

/// 一口气转过去：里侧那只脚先打开、外侧那只绕着它走过去，各一步、直接落在转完该站的地方；人边转边挪一点，两只鞋才不打架、两腿不交叉
sealed class Pivot
{
    /// 整个转身的第几成：开始，里侧脚抬起、落下，外侧脚抬起、落下；检查两只鞋打不打架时看哪几成
    internal static readonly float[] Beat = { 0f, 0.15f, 0.42f, 0.52f, 0.92f }, Checks = { 0.22f, 0.25f, 0.28f, 0.31f, 0.34f, 0.38f, 0.42f, 0.47f, 0.52f, 0.6f, 0.7f, 0.76f, 0.8f, 0.84f, 0.9f };
    /// 脚尖相对胯最多往外撇 / 往里扣多少度（真人的腿就这么多；再多，踩着的脚掌就碾着跟过去）；外侧脚绕过去时半路往里收几成；脚比动作里再抬高多少米
    const float OutMax = 80f, InMax = 30f, Tuck = 0.25f, Rise = 0.025f;
    /// 鞋的俯视轮廓：几个圆，圆心在前脚掌前面多远、往另一只脚那边偏多少、半径多大（都是「脚踝 → 前脚掌」水平距离的几倍）；两只鞋至少隔几倍
    static readonly (float At, float In, float R)[] Shoe = { (-1.55f, 0f, 0.34f), (-1f, 0.07f, 0.46f), (-0.5f, 0.2f, 0.54f), (0.21f, 0.37f, 0.63f), (0.71f, 0.48f, 0.46f) };
    const float Gap = 0.4f;

    /// 转多少度（正 = 右转）、原来朝几度；人从哪挪到哪；两只脚从哪抬起、落到哪
    public readonly float By, FromYaw;
    public readonly Vector3 From, To;
    public readonly Tread[] Start, End;
    /// 胯从哪动起、转完在哪（世界坐标，高度不看），脚踝到前脚掌多长
    public Vector3 HipFrom, HipTo;
    public float Long;
    /// 时间走到几成了
    public float Part;

    internal Pivot(float by, float yaw, Vector3 from, Vector3 to, Tread[] start, Tread[] end) => (By, FromYaw, From, To, Start, End) = (by, yaw, from, to, start, end);

    internal float Yaw => FromYaw + By;
    int Inner => By > 0f ? 1 : 0;
    /// 人这会儿该在哪：里侧脚快落下时才开始挪过去
    internal Vector3 At => Vector3.Lerp(From, To, Calc.Smooth((Part - 0.2f) / 0.6f));

    /// 时间走到 x 成时身子转到几成：头尾各四分之一慢慢加速 / 减速，中间匀着转，不停顿
    internal static float Ease(float x)
    {
        const float Edge = 0.25f, Whole = 2f * Edge * (1f - Edge);
        x = Math.Clamp(x, 0f, 1f);
        return x < Edge ? x * x / Whole : x > 1f - Edge ? 1f - (1f - x) * (1f - x) / Whole : (x - Edge * 0.5f) / (1f - Edge);
    }

    /// 这只脚（0 左 1 右）这会儿该在哪，up = 抬高多少米；hip = 胯朝几度
    internal Tread Foot(int s, float hip, out float up)
    {
        var beat = s == Inner ? 1 : 3;
        float x = Math.Clamp((Part - Beat[beat]) / (Beat[beat + 1] - Beat[beat]), 0f, 1f), k = Calc.Smooth(x), side = s == 0 ? -1f : 1f;
        Tread a = Start[s], b = End[s];
        var t = new Tread { Ball = s == Inner ? Vector3.Lerp(a.Ball, b.Ball, k) : Circle(a.Ball, b.Ball, k), Yaw = a.Yaw + Way(a.Yaw, b.Yaw) * k };
        t.Yaw = hip + Math.Clamp(Calc.Turn(hip, t.Yaw) * side, -InMax, OutMax) * side;
        up = Rise * MathF.Sin(MathF.PI * x);
        return t;
    }

    /// 从朝 a 度到朝 b 度，跟着身子那个方向要转多少
    float Way(float a, float b) => By + Calc.Turn(a + By, b);

    /// 外侧脚绕着里侧脚落下的地方走弧线，半路往里收一点（像走路时两腿擦过）
    Vector3 Circle(Vector3 a, Vector3 b, float k)
    {
        var mid = End[Inner].Ball;
        Vector3 from = a - mid, to = b - mid;
        var yaw = Calc.Yaw(from) + Way(Calc.Yaw(from), Calc.Yaw(to)) * k;
        var far = (from.Length() * (1f - k) + to.Length() * k) * (1f - Tuck * MathF.Min(1f, MathF.Abs(By) / 180f) * MathF.Sin(MathF.PI * k));
        return new Tread { Ball = mid, Yaw = yaw }.Along(far);
    }

    /// 胯这会儿在哪（世界坐标，高度不看）：从现在的地方压到外侧脚上、里侧脚打开，再压到里侧脚上、外侧脚绕过去，最后回到站好的地方。feet = 两只脚这会儿在哪
    internal Vector3 Hip(Tread[] feet)
    {
        Tread a = feet[Inner], b = feet[1 - Inner];
        var lean = Vector3.Lerp(a.Along(-0.6f * Long), b.Along(-0.6f * Long), 0.75f - 0.45f * Calc.Smooth((Part - 0.34f) / 0.24f));
        return Part < 0.5f ? Vector3.Lerp(HipFrom, lean, Calc.Smooth(Part / 0.25f)) : Vector3.Lerp(lean, HipTo, Calc.Smooth((Part - 0.75f) / 0.25f));
    }

    /// 这么转有多别扭（越小越好）：人挪得越少越好；两只鞋太近、从胯看两腿交叉了，加很多。hip = Checks 那几成时胯比身子偏几度
    internal float Cost(float[] hip)
    {
        float gap = 9f, side = 9f;
        Span<Vector3> left = stackalloc Vector3[Shoe.Length];
        for (var i = 0; i < Checks.Length; i++)
        {
            Part = Checks[i];
            var yaw = FromYaw + By * Ease(Part) + hip[i];
            Tread l = Foot(0, yaw, out _), r = Foot(1, yaw, out _);
            for (var k = 0; k < left.Length; k++) left[k] = l.Along(Shoe[k].At * Long, Shoe[k].In * Long);
            foreach (var b in Shoe)
            {
                var c = r.Along(b.At * Long, -b.In * Long);
                for (var k = 0; k < left.Length; k++) gap = MathF.Min(gap, (left[k] - c).Length() - (Shoe[k].R + b.R) * Long);
            }
            side = MathF.Min(side, Vector3.Dot(r.Along(-Long) - l.Along(-Long), new Vector3(MathF.Cos(yaw * Calc.Rad), 0f, -MathF.Sin(yaw * Calc.Rad))));
        }
        Part = 0f;
        return (To - From).Length() + 0.1f * (End[Inner].Ball - Start[Inner].Ball).Length() + 10f * MathF.Max(0f, Gap * Long - gap) + 10f * MathF.Max(0f, -side) + 0.004f * MathF.Max(0f, MathF.Abs(By) - 180f);
    }
}

/// 一口气转过去时身体照着动的一段动作（往左、往右各一段）：动作里两只脚抬起、落下的时刻对到 Pivot.Beat 上
sealed class Round
{
    public readonly MotionClip Clip;
    /// Pivot.Checks 那几成时胯比身子偏几度
    public readonly float[] Hip = new float[Pivot.Checks.Length];
    readonly float[] beats = new float[5];

    /// clip = null：没有合适的动作，身体照待机的样子（idle）
    internal Round(MotionClip clip, MotionClip idle)
    {
        Clip = clip;
        var inner = clip?.Angle > 0f ? 1 : 0;
        if (clip?.Lift(inner) is { } a && clip.Lift(1 - inner) is { } b) (beats[1], beats[2], beats[3], beats[4]) = (a.Up, a.Down, b.Up, b.Down);
        var p = new BodyPose();
        for (var i = 0; i < Hip.Length; i++)
        {
            (clip ?? idle).Sample(Time(Pivot.Checks[i], 1.3f), p);
            Hip[i] = Calc.Yaw(Calc.Rot(p.Q[0], Vector3.UnitZ));
        }
    }

    /// 转身走到 x 成（可以超过 1 = 收势）时动作放到第几秒；seconds = 整个转身多少秒
    internal float Time(float x, float seconds)
    {
        if (x > Pivot.Beat[4]) return beats[4] + (x - Pivot.Beat[4]) * seconds;
        var i = 0;
        while (i < 3 && x > Pivot.Beat[i + 1]) i++;
        return beats[i] + (beats[i + 1] - beats[i]) * (x - Pivot.Beat[i]) / (Pivot.Beat[i + 1] - Pivot.Beat[i]);
    }
}

/// 看向谁：眼睛在哪（世界坐标）、多近才看（米，0 = 不看）、不管多远都看（在聊天）
struct Gaze
{
    public bool Has, Always;
    public Vector3 Eye;
    public float Within;
}

/// 把「身体该在哪」（BodyPose）换成游戏骨架 26 根骨的朝向 + 胯的位置。她看得见的身体是保比例的衣服照游戏骨架重摆的（AstralDivide 的 KeepProp：脊柱 / 头 / 锁骨 / 手掌 / 脚照抄朝向；
/// 两胯中点 = 鞋底中点 +（游戏两胯中点 − 鞋底中点）× 比例；腿和手臂两节 IK 到鞋底 / 手腕），所以反过来算：她的胯、脚踝、手腕要落在动作说的地方，游戏的该放哪。
/// 原版衣服比例 = 1、偏移 = 0，同一套算式照样成立。
sealed class BodySolver
{
    /// 头最多转多少、上身分几成 / 最多多少、脖子占剩下的几成、最多抬 / 低多少；玩家在多偏的地方开始看 / 不看（度）、走远多少米才不看
    const float YawMax = 80f, ChestShare = 0.25f, ChestMax = 15f, NeckShare = 0.35f, PitchMax = 30f, SeeFrom = 105f, SeeUntil = 125f, Leave = 0.5f, EyeUp = 0.07f;
    /// 上身往后仰多少度开始算躺着、多少度算躺平；躺着时脸最多往玩家那边偏多少度，玩家在脸的多偏的地方就不看了
    const float LieFrom = 35f, LieFull = 55f, LieMax = 60f, LieSee = 110f;
    /// 钉着的脚最多偏多少就放开、放开后每秒收回多少（米）；手搭着东西时小臂的扭转摊给中段 / 靠手腕那段几成
    const float SlipMax = 0.3f, SlipBack = 0.8f, TwistMid = 0.38f, TwistEnd = 0.37f;
    /// 脚比动作里多拧的角度平时每秒收回多少度；膝盖跟着脚拧几成
    const float SpinBack = 150f, KneeShare = 0.5f;

    /// 上身转的时候跟着一起转的：胸和两根锁骨
    static readonly int[] Upper3 = { BodyShape.Chest, BodyShape.Collar, BodyShape.Collar + 1 };

    readonly BodyShape b;
    readonly float ratio, legs, arms;
    readonly Vector3 hipFrom, ownHip;
    readonly Vector3[] soleDiff = new Vector3[2], soleOwn = new Vector3[2], toe = new Vector3[2], fit = new Vector3[2];
    readonly Quaternion[] align = new Quaternion[MotionClip.Bones.Length];
    /// 每根骨相对 T 字姿势转了多少、在哪（都是模型坐标）
    readonly Quaternion[] turn = new Quaternion[BodyShape.Bones.Length];
    readonly Vector3[] pos = new Vector3[BodyShape.Bones.Length];
    readonly Vector3[] pin = new Vector3[2], slip = new Vector3[2];
    readonly bool[] pinned = new bool[2];
    /// 脚比动作里多拧多少度；上一帧是不是听 Pivot 的（刚转完：脚尖留在落下时的方向，再慢慢照动作）
    readonly float[] spin = new float[2];
    readonly bool[] strode = new bool[2];
    float grip, yaw, pitch, chest, vYaw, vPitch, vChest;
    /// 躺着看人时头另外转了多少（绕哪根轴 × 多少度），和它变得多快
    Vector3 roll, vRoll;
    Quaternion facing = Quaternion.Identity;
    Vector3 origin;
    bool solved;

    /// 算好的：每根骨的世界朝向、胯骨的世界位置
    public readonly Quaternion[] World = new Quaternion[BodyShape.Bones.Length];
    public Vector3 PelvisAt;
    /// 她画出来的身体这一帧该在哪（模型坐标；量误差、测试用）、是不是正看着玩家、头多转了多少度
    public Vector3 WantHip;
    public readonly Vector3[] WantAnkle = new Vector3[2], WantWrist = new Vector3[2];
    public bool Looking { get; private set; }
    public float LookYaw => yaw;
    public float LookRoll => roll.Length();
    public float Slip => MathF.Max(slip[0].Length(), slip[1].Length());
    /// 上一帧两只脚踩在哪、胯在哪（世界坐标，高度不看）；她站在哪、朝哪
    public readonly Tread[] Treads = new Tread[2];
    public Vector3 HipAt { get; private set; }
    public Vector3 Origin => origin;
    public Quaternion Facing => facing;

    /// b 量好的两副骨架，like 任意一段动作（用它的「照什么身体烘的」）
    internal BodySolver(BodyShape b, MotionClip like)
    {
        this.b = b;
        var mid = Vector3.Zero;
        for (var s = 0; s < 2; s++)
        {
            int foot = BodyShape.Foot + s;
            soleOwn[s] = b.Sole[s] - b.Own[foot];
            soleDiff[s] = b.GameSole[s] - b.Sole[s];
            mid += (b.Pos[foot] + b.GameSole[s] - b.Own[foot]) * 0.5f;
        }
        var gameHip = (b.Pos[BodyShape.Thigh] + b.Pos[BodyShape.Thigh + 1]) * 0.5f;
        ownHip = (b.Own[BodyShape.Thigh] + b.Own[BodyShape.Thigh + 1]) * 0.5f;
        ratio = (ownHip - mid).Length() / Math.Max(0.01f, (gameHip - mid).Length());
        hipFrom = gameHip - b.Pos[BodyShape.Pelvis];
        legs = Scale(Length(BodyShape.Thigh, BodyShape.Calf, BodyShape.Foot), like.LegLength);
        arms = Scale(Length(BodyShape.Upper, BodyShape.Fore, BodyShape.Palm), like.ArmLength);
        Array.Fill(align, Quaternion.Identity);
        for (var s = 0; s < 2; s++)
        {
            toe[s] = like.ToToe[s] * legs;
            // 只有 T 字姿势和动作的参考姿势真的不一样的两处要对齐：锁骨（按指向肩的方向）、手掌（按手指方向 + 小指 → 食指）
            align[MotionClip.Collar + s] = Calc.FromTo(b.Own[BodyShape.Upper + s] - b.Own[BodyShape.Collar + s], like.CollarTo[s]);
            align[MotionClip.Palm + s] = Quaternion.Normalize(like.PalmFrame[s] * Quaternion.Conjugate(Calc.Frame(b.Middle[s] - b.Own[BodyShape.Palm + s], b.Index[s] - b.Pinky[s])));
        }
    }

    /// 她画出来的一条腿 / 手臂多长（两边平均）
    float Length(int top, int mid, int end)
    {
        var sum = 0f;
        for (var s = 0; s < 2; s++) sum += (b.Own[mid + s] - b.Own[top + s]).Length() + (b.Own[end + s] - b.Own[mid + s]).Length();
        return sum * 0.5f;
    }

    /// 比烘的时候那副身体大多少；差不到 2% 当一样
    static float Scale(float hers, float baked) => MathF.Abs(hers / baked - 1f) < 0.02f ? 1f : hers / baked;

    /// 走路时每秒多少米（腿长不一样，步子也跟着变）
    internal float Pace(MotionClip walk) => walk.Speed * legs;

    /// 瞬移过来 / 从别的姿势换回来：钉着的脚重新落、头从正前方开始转
    internal void Reset()
    {
        pinned[0] = pinned[1] = strode[0] = strode[1] = solved = Looking = false;
        slip[0] = slip[1] = Vector3.Zero;
        spin[0] = spin[1] = 0f;
        yaw = pitch = chest = vYaw = vPitch = vChest = 0f;
        roll = vRoll = Vector3.Zero;
    }

    /// 上一帧画出来的手腕（世界坐标）比游戏的手腕偏多少（保比例的衣服让指节对指节，手腕就不重合）。衣服还没照着摆（手掌朝向对不上）就不量
    internal void Feel(int s, Vector3 wrist, Quaternion palm)
    {
        int i = BodyShape.Palm + s;
        if (!solved || MathF.Abs(Quaternion.Dot(palm, World[i])) < 0.9999995f) return;
        var off = Calc.Rot(Quaternion.Conjugate(facing * turn[i]), wrist - origin - Calc.Rot(facing, pos[i]));
        if (off.LengthSquared() < 0.01f) fit[s] = Vector3.Lerp(fit[s], off, 0.5f);
    }

    /// 算一帧：p 身体，at / yawAt 她站哪、脸朝几度，act 在坐着那一套里（手搭着东西），gaze 看谁
    internal void Solve(BodyPose p, Vector3 at, float yawAt, float dt, bool act, in Gaze gaze, Pivot pivot = null)
    {
        grip = Calc.Toward(grip, act ? 1f : 0f, solved ? dt / 0.4f : 1f);
        facing = Calc.Around(Vector3.UnitY, yawAt);
        origin = at;
        Feet(p, yawAt, dt, pivot);
        for (var i = 0; i < BodyShape.Parent.Length; i++) turn[i] = p.Q[i] * align[i];
        Trunk();
        for (var s = 0; s < 2; s++) WantWrist[s] = OwnShoulder(s) + p.Arm[s] * arms;      // 按「没转上身」算：转过去看人时手还搭在原处
        Look(p, dt, gaze);
        for (var s = 0; s < 2; s++)
        {
            Arm(p, s);
            Leg(p, s);
        }
        PelvisAt = at + Calc.Rot(facing, pos[BodyShape.Pelvis]);
        for (var i = 0; i < World.Length; i++) World[i] = Quaternion.Normalize(facing * turn[i] * b.Rot[i]);
        solved = true;
    }

    /// 脚和胯：每只脚先定落在哪、拧多少（Step），两只鞋底的中点定了，胯才定得下来
    void Feet(BodyPose p, float yawAt, float dt, Pivot pivot)
    {
        var mid = Vector3.Zero;
        for (var s = 0; s < 2; s++)
        {
            int foot = BodyShape.Foot + s;
            var ankle = p.Ankle[s] * legs;
            var ball = ankle + Calc.Rot(p.Q[MotionClip.Foot + s], toe[s]);
            var step = origin + Calc.Rot(facing, ball);
            var toeYaw = yawAt + Calc.Yaw(Calc.Rot(p.Q[MotionClip.Foot + s], Calc.Flat(toe[s])));
            var up = 0f;
            if (pivot != null) up = Stride(s, pivot, step, toeYaw, yawAt + Calc.Yaw(Calc.Rot(p.Q[0], Vector3.UnitZ)));
            else
            {
                if (strode[s]) spin[s] = Calc.Turn(toeYaw, Treads[s].Yaw);
                Step(s, p.Down[s], step, dt);
            }
            strode[s] = pivot != null;
            Treads[s] = new Tread { Ball = Calc.Flat(step + slip[s]), Yaw = toeYaw + spin[s] };
            var more = Calc.Around(Vector3.UnitY, spin[s]);
            var q = more * p.Q[MotionClip.Foot + s];
            turn[foot] = q;
            turn[BodyShape.Toe + s] = more * p.Q[MotionClip.Toe + s];
            // 脚绕前脚掌拧、前脚掌再挪 slip
            WantAnkle[s] = ball + Calc.Rot(more, ankle - ball) + Calc.Rot(Quaternion.Conjugate(facing), slip[s]) + Vector3.UnitY * up;
            pos[foot] = WantAnkle[s] - Calc.Rot(q, soleDiff[s]);
            mid += (WantAnkle[s] + Calc.Rot(q, soleOwn[s])) * 0.5f;
        }
        WantHip = p.Hip * legs;
        if (pivot != null) WantHip = Calc.Rot(Quaternion.Conjugate(facing), pivot.Hip(Treads) - Calc.Flat(origin)) + Vector3.UnitY * WantHip.Y;
        HipAt = Calc.Flat(origin + Calc.Rot(facing, WantHip));
        turn[BodyShape.Pelvis] = p.Q[0];
        pos[BodyShape.Pelvis] = mid + (WantHip - mid) / ratio - Calc.Rot(turn[BodyShape.Pelvis], hipFrom);
    }

    /// 平时的一只脚：贴地就钉在落脚的地方（人转了、胯挪了它不跟着滑，脚尖朝哪照动作）；抬起来以后偏差慢慢收回去。ball = 动作里前脚掌这一刻在世界的哪
    void Step(int s, bool down, Vector3 ball, float dt)
    {
        spin[s] = Calc.Toward(spin[s], 0f, SpinBack * dt);
        if (down)
        {
            if (!pinned[s]) (pin[s], pinned[s]) = (ball + slip[s], true);
            slip[s] = Calc.Flat(pin[s] - ball);
            if (slip[s].Length() <= SlipMax) return;
        }
        pinned[s] = false;
        slip[s] = Calc.Toward(slip[s], Vector3.Zero, SlipBack * dt);
    }

    /// 一口气转过去时的一只脚：在哪、朝哪都听 Pivot 的；转完就钉在它落下的地方。回要多抬多高
    float Stride(int s, Pivot pivot, Vector3 ball, float toeYaw, float hip)
    {
        var to = pivot.Foot(s, hip, out var up);
        (slip[s], spin[s]) = (Calc.Flat(to.Ball - ball), Calc.Turn(toeYaw, to.Yaw));
        (pin[s], pinned[s]) = (to.Ball, true);
        return up;
    }

    /// 这会儿是站姿那套在摆：两只游戏脚骨、胯在哪告诉这边，转身好从那儿迈出去
    internal void See(Vector3 hip, Vector3[] foot, Quaternion[] rot)
    {
        HipAt = Calc.Flat(hip);
        for (var s = 0; s < 2; s++)
        {
            var q = rot[s] * Quaternion.Conjugate(b.Rot[BodyShape.Foot + s]);
            Treads[s] = new Tread { Ball = Calc.Flat(foot[s] + Calc.Rot(q, soleDiff[s] + toe[s])), Yaw = Calc.Yaw(Calc.Rot(q, Calc.Flat(toe[s]))) };
        }
    }

    /// 游戏的两只脚骨现在这么踩着（她站在 at、脸朝 yawAt 度），记成动作数据的说法：转身直接往这个站姿落脚时用
    internal BodyPose Stance(Vector3 at, float yawAt, Vector3[] foot, Quaternion[] rot)
    {
        var p = new BodyPose();
        var back = Calc.Around(Vector3.UnitY, -yawAt);
        for (var s = 0; s < 2; s++)
        {
            var q = Quaternion.Normalize(back * rot[s] * Quaternion.Conjugate(b.Rot[BodyShape.Foot + s]));
            p.Q[MotionClip.Foot + s] = q;
            p.Ankle[s] = (Calc.Rot(back, foot[s] - at) + Calc.Rot(q, soleDiff[s])) / legs;
        }
        return p;
    }

    /// 游戏骨架的躯干从胯一节节接上去，接到两个肩
    void Trunk()
    {
        for (var i = 1; i < BodyShape.Parent.Length; i++)
        {
            var up = BodyShape.Parent[i];
            pos[i] = pos[up] + Calc.Rot(turn[up], b.Pos[i] - b.Pos[up]);
        }
        for (var s = 0; s < 2; s++)
            pos[BodyShape.Upper + s] = pos[BodyShape.Collar + s] + Calc.Rot(turn[BodyShape.Collar + s], b.Pos[BodyShape.Upper + s] - b.Pos[BodyShape.Collar + s]);
    }

    /// 她画出来的那副骨架，从两胯中点一节节接到 to（躯干那 8 根里的一根）
    Vector3 OwnAt(int to)
    {
        if (to == BodyShape.Pelvis) return WantHip + Calc.Rot(turn[to], b.Own[to] - ownHip);
        var up = BodyShape.Parent[to];
        return OwnAt(up) + Calc.Rot(turn[up], b.Own[to] - b.Own[up]);
    }

    Vector3 OwnShoulder(int s) => OwnAt(BodyShape.Collar + s) + Calc.Rot(turn[BodyShape.Collar + s], b.Own[BodyShape.Upper + s] - b.Own[BodyShape.Collar + s]);

    /// 看向玩家：离得够近、又不在背后 → 头和脖子转过去，上身带一点；远了 / 绕到背后就慢慢转回来。弯着腰（坐下、站起来那一会儿）不硬抬头，躺着换另一种转法（Roll）
    void Look(BodyPose p, float dt, in Gaze gaze)
    {
        var face = Calc.Rot(p.Q[MotionClip.Head], Vector3.UnitZ);
        float yaw0 = Calc.Yaw(face), nod0 = MathF.Asin(Math.Clamp(face.Y, -1f, 1f)) * Calc.Deg, toYaw = 0f, toPitch = 0f;
        // 上身往前弯多少度（往后躺是负的）；躺下去几成
        var lean = -MathF.Asin(Math.Clamp(Calc.Rot(p.Q[MotionClip.Chest], Vector3.UnitZ).Y, -1f, 1f)) * Calc.Deg;
        var lie = Math.Clamp((-lean - LieFrom) / (LieFull - LieFrom), 0f, 1f);
        var near = false;
        var d = Vector3.Zero;
        if (gaze.Has && (gaze.Always || gaze.Within > 0f))
        {
            d = Calc.Rot(Quaternion.Conjugate(facing), gaze.Eye - origin) - OwnAt(BodyShape.Head) - Vector3.UnitY * EyeUp;
            float flat = MathF.Sqrt(d.X * d.X + d.Z * d.Z), side = Calc.Yaw(d), off = lie > 0.5f ? Calc.Signed(face, d, Vector3.UnitY) / LieSee * SeeFrom : side;
            near = (gaze.Always || flat < gaze.Within + (Looking ? Leave : 0f)) && MathF.Abs(off) < (Looking ? SeeUntil : SeeFrom);
            if (near)
            {
                var ease = (1f - Math.Clamp((lean - 15f) / 25f, 0f, 1f)) * (1f - lie);
                toYaw = (Math.Clamp(side, -YawMax, YawMax) - yaw0) * ease;
                toPitch = (Math.Clamp(MathF.Atan2(d.Y, flat) * Calc.Deg, -PitchMax, PitchMax) - nod0) * ease;
            }
        }
        Looking = near;
        Roll(face, near ? d : Vector3.Zero, lie, dt);
        yaw = Calc.Damp(yaw, toYaw, ref vYaw, near ? 0.20f : 0.35f, 260f, dt);
        pitch = Calc.Damp(pitch, toPitch, ref vPitch, near ? 0.20f : 0.35f, 160f, dt);
        chest = Calc.Damp(chest, Math.Clamp(toYaw * ChestShare, -ChestMax, ChestMax), ref vChest, 0.45f, 60f, dt);
        if (MathF.Abs(yaw) + MathF.Abs(pitch) + MathF.Abs(chest) < 0.05f) return;
        var ear = Calc.Unit(Vector3.Cross(Vector3.UnitY, face));
        turn[BodyShape.Spine2] = Calc.Around(Vector3.UnitY, chest * 0.4f) * turn[BodyShape.Spine2];
        var twist = Calc.Around(Vector3.UnitY, chest);
        foreach (var i in Upper3) turn[i] = twist * turn[i];
        turn[BodyShape.Neck] = Calc.Around(Vector3.UnitY, chest + (yaw - chest) * NeckShare) * Calc.Around(ear, -pitch * NeckShare) * turn[BodyShape.Neck];
        turn[BodyShape.Head] = Calc.Around(Vector3.UnitY, yaw) * Calc.Around(ear, -pitch) * turn[BodyShape.Head];
        Trunk();
    }

    /// 躺着看人：脸从朝天往玩家那边偏过去（最多 LieMax 度），脖子跟着转一部分。to = 玩家在脸的哪边（零 = 不看），lie = 躺下去几成
    void Roll(Vector3 face, Vector3 to, float lie, float dt)
    {
        var want = Vector3.Zero;
        if (lie > 0f && to != Vector3.Zero)
        {
            var axis = Calc.Unit(Vector3.Cross(face, to));
            want = axis * Math.Min(Calc.Signed(face, to, axis), LieMax) * lie;
        }
        roll.X = Calc.Damp(roll.X, want.X, ref vRoll.X, 0.35f, 120f, dt);
        roll.Y = Calc.Damp(roll.Y, want.Y, ref vRoll.Y, 0.35f, 120f, dt);
        roll.Z = Calc.Damp(roll.Z, want.Z, ref vRoll.Z, 0.35f, 120f, dt);
        var deg = roll.Length();
        if (deg < 0.05f) return;
        turn[BodyShape.Neck] = Calc.Around(roll / deg, deg * NeckShare) * turn[BodyShape.Neck];
        turn[BodyShape.Head] = Calc.Around(roll / deg, deg) * turn[BodyShape.Head];
        Trunk();
    }

    /// 两节骨 IK：top 那节带着 mid、end 从 rest 的样子开始转，让 end 落在 target，中间关节朝 pole 那边弯（够不着就差一点伸直）
    void Bend(int top, int mid, int end, Quaternion rest, Vector3 target, Vector3 pole)
    {
        Vector3 one = b.Pos[mid] - b.Pos[top], two = b.Pos[end] - b.Pos[mid], from = pos[top], to = target - from;
        float la = one.Length(), lb = two.Length(), d = Math.Clamp(to.Length(), MathF.Abs(la - lb) + 0.005f, la + lb - 0.005f);
        var dir = Calc.Unit(to);
        var x = (la * la - lb * lb + d * d) / (2f * d);
        var bend = Calc.Unit(pole - dir * Vector3.Dot(pole, dir));
        if (bend == Vector3.Zero) bend = Vector3.UnitY;
        pos[mid] = from + dir * x + bend * MathF.Sqrt(Math.Max(0f, la * la - x * x));
        pos[end] = from + dir * d;
        turn[top] = Calc.FromTo(Calc.Rot(rest, one), pos[mid] - from) * rest;
        turn[mid] = Calc.FromTo(Calc.Rot(turn[top], two), pos[end] - pos[mid]) * turn[top];
    }

    void Leg(BodyPose p, int s)
    {
        int top = BodyShape.Thigh + s;
        var foot = pos[BodyShape.Foot + s];
        pos[top] = pos[BodyShape.Pelvis] + Calc.Rot(turn[BodyShape.Pelvis], b.Pos[top] - b.Pos[BodyShape.Pelvis]);
        Bend(top, BodyShape.Calf + s, BodyShape.Foot + s, turn[BodyShape.Pelvis], foot, Calc.Rot(Calc.Around(Vector3.UnitY, spin[s] * KneeShare), p.Knee[s]));
    }

    /// 手臂：先定手掌朝哪、手腕落哪，再两节 IK。手搭着东西时（grip）再让手肘按真人的样子弯、把手掌多转的角度匀到整条小臂上，不然全拧在手腕一节
    void Arm(BodyPose p, int s)
    {
        int top = BodyShape.Upper + s, mid = BodyShape.Fore + s, end = BodyShape.Palm + s;
        turn[end] = p.Q[MotionClip.Palm + s] * align[MotionClip.Palm + s];
        Bend(top, mid, end, turn[BodyShape.Collar + s], WantWrist[s] - Calc.Rot(turn[end], fit[s]), p.Elbow[s]);
        turn[BodyShape.Fore2 + s] = turn[BodyShape.Fore3 + s] = turn[mid];
        if (grip <= 0f) return;
        Vector3 along = pos[end] - pos[mid], u = Calc.Unit(pos[mid] - pos[top]), n = Vector3.Cross(u, Calc.Unit(along));
        var sin = n.Length();
        if (sin > 0.05f)
        {
            // T 字姿势里手肘绕着竖直的轴往前弯；大臂绕自己转，让这根轴对上现在弯的面（手臂快伸直时这个面不准，按弯了多少慢慢加）。小臂从「肘伸直」重新折过去
            var hinge = Calc.Rot(turn[top], new Vector3(0f, s == 0 ? 1f : -1f, 0f));
            var roll = Calc.Signed(hinge - u * Vector3.Dot(hinge, u), n, u) * grip * Math.Clamp((sin - 0.1f) / 0.3f, 0f, 1f);
            turn[top] = Calc.Around(u, roll) * turn[top];
            turn[mid] = Calc.FromTo(Calc.Rot(turn[top], b.Pos[end] - b.Pos[mid]), along) * turn[top];
        }
        var axis = Calc.Unit(along);
        var more = turn[end] * Quaternion.Conjugate(turn[mid]);
        var tw = 2f * MathF.Atan2(more.X * axis.X + more.Y * axis.Y + more.Z * axis.Z, more.W) * Calc.Deg;
        tw = (tw % 360f + 540f) % 360f - 180f;
        turn[BodyShape.Fore2 + s] = Calc.Around(axis, tw * TwistMid * grip) * turn[mid];
        turn[BodyShape.Fore3 + s] = Calc.Around(axis, tw * (TwistMid + TwistEnd) * grip) * turn[mid];
    }
}

/// 绕开一个人：离 At 多近的格子不能走
struct KeepOff
{
    public bool On;
    public Vector3 At;
    public float Radius;

    internal readonly bool Hits(float x, float z, float more = 0f)
    {
        float dx = x - At.X, dz = z - At.Z, r = Radius + more;
        return On && dx * dx + dz * dz < r * r;
    }
}

/// 能站的格子（0.2 米一格，HideoutLife 探的；藏身处没有导航网格）和在上面找路
sealed class WalkMap
{
    internal const float Cell = 0.2f;
    const int MaxLook = 80000;
    const long None = long.MinValue;

    readonly Dictionary<long, float> floor = new();
    readonly HashSet<long> edge = new();

    internal int Count => floor.Count;
    internal static int At(float v) => (int)MathF.Floor(v / Cell);
    internal static float Mid(int i) => (i + 0.5f) * Cell;
    static long Key(int x, int z) => ((long)x << 32) | (uint)z;
    static int X(long k) => (int)(k >> 32);
    static int Z(long k) => (int)(uint)k;
    static bool Free(Dictionary<long, float> cells, long k, in KeepOff off) => cells.ContainsKey(k) && !off.Hits(Mid(X(k)), Mid(Z(k)));

    internal bool Has(int x, int z) => floor.ContainsKey(Key(x, z));
    internal void Add(int x, int z, float y) => floor[Key(x, z)] = y;

    /// 探完了：挨着「站不下」的格子记成贴边的（找路时尽量不走）
    internal void Seal()
    {
        edge.Clear();
        foreach (var k in floor.Keys)
            for (var i = 0; i < 9; i++)
                if (!floor.ContainsKey(Key(X(k) + i % 3 - 1, Z(k) + i / 3 - 1))) { edge.Add(k); break; }
    }

    /// 离 p 最近的能站的格子（r 格以内）
    long Near(Vector3 p, int r, in KeepOff off)
    {
        int cx = At(p.X), cz = At(p.Z);
        var (best, far) = (None, float.MaxValue);
        for (var x = cx - r; x <= cx + r; x++)
            for (var z = cz - r; z <= cz + r; z++)
            {
                float dx = Mid(x) - p.X, dz = Mid(z) - p.Z, d = dx * dx + dz * dz;
                if (d < far && Free(floor, Key(x, z), off)) (best, far) = (Key(x, z), d);
            }
        return best;
    }

    /// p 旁边（1 米内）能站的那一点；没有回 null
    internal Vector3? Beside(Vector3 p)
    {
        var k = Near(p, 5, default);
        return k == None ? null : Point(k);
    }

    /// 这一点的地板多高；这格没探到用 other
    internal float Floor(Vector3 p, float other) => floor.TryGetValue(Key(At(p.X), At(p.Z)), out var y) ? y : other;

    Vector3 Point(long k) => new(Mid(X(k)), floor[k], Mid(Z(k)));

    /// a 到 b 直着走通不通（每 10 厘米看一格）；strict = 贴边的格子也不行
    internal bool Clear(Vector3 a, Vector3 b, bool strict, in KeepOff off = default)
    {
        var d = Calc.Flat(b - a);
        var n = (int)MathF.Ceiling(d.Length() / (Cell * 0.5f));
        for (var i = 1; i < n; i++)
        {
            var p = a + d * ((float)i / n);
            var k = Key(At(p.X), At(p.Z));
            if (!Free(floor, k, off) || (strict && edge.Contains(k))) return false;
        }
        return true;
    }

    /// 找一条从 a 到 b 的路（拉直过，不含 a）；b 被人占着就到它旁边。走不到回 null
    internal List<Vector3> Path(Vector3 a, Vector3 b, in KeepOff off = default)
    {
        long start = Near(a, 3, default), goal = Near(b, off.On ? 8 : 3, off);
        if (start == None || goal == None || Search(start, goal, off) is not { } came) return null;
        var pts = new List<Vector3>();
        for (var k = goal; ; k = came[k])
        {
            pts.Add(Point(k));
            if (k == start) break;
        }
        pts.Reverse();
        pts[0] = new Vector3(a.X, pts[0].Y, a.Z);
        if (!off.Hits(b.X, b.Z)) pts[^1] = new Vector3(b.X, pts[^1].Y, b.Z);
        // 拉直：从一个点直着看得到的最远那个点，中间的都不要
        var line = new List<Vector3>();
        for (var i = 0; i < pts.Count - 1;)
        {
            var j = pts.Count - 1;
            while (j > i + 1 && !Clear(pts[i], pts[j], true, off)) j--;
            line.Add(pts[j]);
            i = j;
        }
        return line;
    }

    /// A*：贴边的格子贵三倍（路线尽量走中间），挨着要绕开的人的也贵一点；回「每格是从哪格过来的」，走不到回 null
    Dictionary<long, long> Search(long start, long goal, in KeepOff off)
    {
        var cost = new Dictionary<long, float> { [start] = 0f };
        var came = new Dictionary<long, long>();
        var done = new HashSet<long>();
        var open = new PriorityQueue<long, float>();
        open.Enqueue(start, 0f);
        while (done.Count < MaxLook && open.TryDequeue(out var cur, out _))
        {
            if (cur == goal) return came;
            if (!done.Add(cur)) continue;
            int cx = X(cur), cz = Z(cur);
            for (var i = 0; i < 9; i++)
            {
                int x = cx + i % 3 - 1, z = cz + i / 3 - 1;
                var k = Key(x, z);
                if (done.Contains(k) || !Free(floor, k, off)) continue;
                var diagonal = x != cx && z != cz;
                if (diagonal && (!Free(floor, Key(x, cz), off) || !Free(floor, Key(cx, z), off))) continue;       // 不许斜着擦墙角
                var g = cost[cur] + (diagonal ? 1.4142f : 1f) * (edge.Contains(k) ? 3f : 1f) * (off.Hits(Mid(x), Mid(z), 0.4f) ? 1.5f : 1f);
                if (cost.TryGetValue(k, out var old) && old <= g) continue;
                cost[k] = g;
                came[k] = cur;
                int ax = Math.Abs(x - X(goal)), az = Math.Abs(z - Z(goal));
                open.Enqueue(k, g + Math.Max(ax, az) + 0.4142f * Math.Min(ax, az));
            }
        }
        return null;
    }
}

/// 作者画的路线（角色的 `paths`）：起了名字的点 + 点和点之间的线。她平时沿着线走
sealed class WalkLines
{
    readonly Dictionary<string, int> names = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Vector3> points = new();
    readonly List<(int A, int B)> lines = new();

    internal IReadOnlyList<Vector3> Points => points;
    internal int Lines => lines.Count;

    /// 读 `{ points: { 名字: [x, z] }, lines: [[名字, 名字], …] }`；写坏的点 / 线跳过，一条线都没有回 null
    internal static WalkLines Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Object
            || !e.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array) return null;
        var w = new WalkLines();
        foreach (var p in pts.EnumerateObject())
            if (Calc.Two(p.Value) is { } xz && w.names.TryAdd(p.Name, w.points.Count)) w.points.Add(new Vector3(xz.A, 0f, xz.B));
        foreach (var l in lines.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Array || l.GetArrayLength() != 2) continue;
            int a = w.Index(l[0].ValueKind == JsonValueKind.String ? l[0].GetString() : null), b = w.Index(l[1].ValueKind == JsonValueKind.String ? l[1].GetString() : null);
            if (a >= 0 && b >= 0 && a != b) w.lines.Add((a, b));
        }
        return w.lines.Count > 0 ? w : null;
    }

    /// 这个名字的点是第几个；没有 / 没写回 -1
    internal int Index(string name) => name != null && names.TryGetValue(name, out var i) ? i : -1;

    /// 从 a 沿着线去 b 要经过的点（含上线、下线的地方）；from / to = 指定从哪个点上线 / 下线（-1 = 离得最近的地方）。两头不连着回 null
    internal List<Vector3> Route(Vector3 a, Vector3 b, int from, int to)
    {
        var pts = new List<Vector3>(points);
        var links = new List<(int A, int B)>(lines);
        int la = -1, lb = -1;
        if (from < 0) from = Hook(a, pts, links, out la);
        if (to < 0) to = Hook(b, pts, links, out lb);
        if (la >= 0 && la == lb) links.Add((from, to));
        return Shortest(pts, links, from, to);
    }

    /// 从 p 上线的地方：最近那条线上离它最近的一点，当成一个临时的点接到线的两头
    int Hook(Vector3 p, List<Vector3> pts, List<(int A, int B)> links, out int line)
    {
        line = 0;
        var (best, far) = (Vector3.Zero, float.MaxValue);
        for (var i = 0; i < lines.Count; i++)
        {
            Vector3 a = points[lines[i].A], d = points[lines[i].B] - a;
            var q = a + d * Math.Clamp(Vector3.Dot(Calc.Flat(p) - a, d) / Math.Max(1e-6f, d.LengthSquared()), 0f, 1f);
            var gap = (Calc.Flat(p) - q).Length();
            if (gap < far) (best, far, line) = (q, gap, i);
        }
        pts.Add(best);
        links.Add((pts.Count - 1, lines[line].A));
        links.Add((pts.Count - 1, lines[line].B));
        return pts.Count - 1;
    }

    /// 沿着线从 from 到 to 最短怎么走；走不到回 null
    static List<Vector3> Shortest(List<Vector3> pts, List<(int A, int B)> links, int from, int to)
    {
        var dist = new float[pts.Count];
        var came = new int[pts.Count];
        var done = new bool[pts.Count];
        Array.Fill(dist, float.MaxValue);
        dist[from] = 0f;
        for (var n = 0; n < pts.Count; n++)
        {
            var cur = -1;
            for (var i = 0; i < pts.Count; i++)
                if (!done[i] && dist[i] < float.MaxValue && (cur < 0 || dist[i] < dist[cur])) cur = i;
            if (cur < 0 || cur == to) break;
            done[cur] = true;
            foreach (var (a, b) in links)
            {
                var other = a == cur ? b : b == cur ? a : -1;
                if (other < 0) continue;
                var d = dist[cur] + (pts[other] - pts[cur]).Length();
                if (d >= dist[other]) continue;
                dist[other] = d;
                came[other] = cur;
            }
        }
        if (dist[to] == float.MaxValue) return null;
        var path = new List<Vector3> { pts[to] };
        for (var i = to; i != from;) path.Add(pts[i = came[i]]);
        path.Reverse();
        return path;
    }
}

/// 在一个站点做的事（`acts` 的一条）：坐下、坐着（循环）、站起来三段
sealed class Act
{
    public MotionClip In, Loop, Out;
}

/// 她会待的一个地方（`spots` 的一条）：站哪、脸朝哪；从哪一点直着走过去（格子上站不下的地方要写，如沙发跟前）、在路线的哪个点拐过来；
/// 到了自动做什么（几样里随机一样）、没有要做的就摆哪个站姿（名字，空的 = 就站着）；待多少秒
sealed class Spot
{
    public string Id, On, Pose;
    public Vector3 At;
    public Vector3? Via;
    public float Facing, StayMin, StayMax;
    public readonly List<Act> Acts = new();
}

/// 一个会走动的角色要的全部数据（hideout\*.json 那一条里的 motion / paths / spots / stay / lookAt）
sealed class StrollDef
{
    public MotionClip Idle, Walk;
    public readonly List<MotionClip> Turns = new();
    public readonly List<Spot> Spots = new();
    public WalkLines Lines;
    /// 一口气转过去（Pivot）时身体照哪段动作动：往左、往右（第一次用到才挑）
    Round[] rounds;
    /// 玩家离多近她会看过来（米，0 = 不看）
    public float LookAt = 3f;

    /// 读一条；没写 motion 回 null、why 也是 null（老写法，一直站着）；写了但用不了回 null、why 说为什么
    internal static StrollDef Read(JsonElement e, Dictionary<string, MotionClip> clips, string pose, out string why)
    {
        why = null;
        if (!e.TryGetProperty("motion", out var m) || m.ValueKind != JsonValueKind.Object) return null;
        var d = new StrollDef { Idle = Clip(m, "idle", clips), Walk = Clip(m, "walk", clips) };
        if (d.Idle == null || d.Walk == null || d.Walk.Speed <= 0f) { why = "its motion.idle / motion.walk is missing or not a walking motion"; return null; }
        if (m.TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array)
            foreach (var t in turns.EnumerateArray())
                if (t.ValueKind == JsonValueKind.String && clips.TryGetValue(t.GetString(), out var c) && c.Angle != 0f) d.Turns.Add(c);
        if (e.TryGetProperty("paths", out var paths)) d.Lines = WalkLines.Read(paths);
        if (e.TryGetProperty("lookAt", out var look) && look.ValueKind == JsonValueKind.Number) d.LookAt = Math.Clamp((float)look.GetDouble(), 0f, 20f);
        var stay = Range(e, 40f, 120f);
        if (e.TryGetProperty("spots", out var spots) && spots.ValueKind == JsonValueKind.Array)
            foreach (var s in spots.EnumerateArray())
                if (ReadSpot(s, clips, pose, stay) is { } spot) d.Spots.Add(spot);
        if (d.Spots.Count > 0) return d;
        why = "it has no usable spots";
        return null;
    }

    static MotionClip Clip(JsonElement e, string key, Dictionary<string, MotionClip> clips) => Calc.Text(e, key) is { } name && clips.TryGetValue(name, out var c) ? c : null;

    /// 往左 / 往右一口气转过去用哪段动作：转身动作里挑里侧脚先迈、外侧脚后迈、起步最快的一段，另一边用它的镜像
    internal Round Round(bool right)
    {
        if (rounds != null) return rounds[right ? 1 : 0];
        var first = float.MaxValue;
        MotionClip best = null;
        foreach (var c in Turns)
        {
            var inner = c.Angle > 0f ? 1 : 0;
            if (c.Lift(inner) is { } a && c.Lift(1 - inner) is { } b && a.Down <= b.Up && a.Up < first) (first, best) = (a.Up, c);
        }
        var other = best?.Mirrored();
        rounds = new[] { new Round(best?.Angle < 0f ? best : other, Idle), new Round(best?.Angle < 0f ? other : best, Idle) };
        return rounds[right ? 1 : 0];
    }

    static float At(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : 0f;

    /// `stay: [最少, 最多]`（秒，最少 5）；没写用给的
    static (float Min, float Max) Range(JsonElement e, float min, float max)
    {
        if (e.TryGetProperty("stay", out var v) && Calc.Two(v) is { } two) (min, max) = two;
        min = Math.Max(5f, min);
        return (min, Math.Max(min, max));
    }

    /// 一个站点；没写 at 的不要。acts 里三段不齐的那一样不要
    static Spot ReadSpot(JsonElement e, Dictionary<string, MotionClip> clips, string pose, (float, float) stay)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("at", out var at) || at.ValueKind != JsonValueKind.Object) return null;
        var s = new Spot
        {
            Id = Calc.Text(e, "id") ?? "?", On = Calc.Text(e, "on"), Pose = Calc.Text(e, "pose") ?? pose, At = new Vector3(At(at, "x"), At(at, "y"), At(at, "z")), Facing = At(at, "facing")
        };
        (s.StayMin, s.StayMax) = Range(e, stay.Item1, stay.Item2);
        if (e.TryGetProperty("via", out var via) && Calc.Two(via) is { } xz) s.Via = new Vector3(xz.A, s.At.Y, xz.B);
        if (e.TryGetProperty("acts", out var acts) && acts.ValueKind == JsonValueKind.Array)
            foreach (var a in acts.EnumerateArray())
                if (a.ValueKind == JsonValueKind.Object && new Act { In = Clip(a, "in", clips), Loop = Clip(a, "loop", clips), Out = Clip(a, "out", clips) } is { In: not null, Loop: not null, Out: not null } act)
                    s.Acts.Add(act);
        return s;
    }
}

/// 她这一帧感觉到的：玩家在不在、站在哪（脚下）；玩家正和她说话（按了 F / 对话屏开着）
struct Senses
{
    public bool HasPlayer, Engaged;
    public Vector3 Player;
}

/// 接下来干什么：在一个站点待一会儿（坐下 / 摆站姿 / 站着）→ 随机挑下一个站点、排好路 → 转过去、走过去、转到站点的朝向 → 接着待。
/// 路上玩家挡着就停、等一会儿不让就绕开；走着的时候被叫住就停下转过来说话，说完接着走。
sealed class HideoutStroll
{
    internal enum Doing { Stand, Turn, Walk, ActIn, Act, ActOut, Pose }

    /// 差多少度以上才原地转身、超过多少度左转右转都试试；转到几成开始摆站姿
    const float TurnMin = 20f, EitherWay = 150f, LandFrom = 0.45f;
    /// 到了点多近算到、中间的拐点多近算过、转身最多能顺便挪多远（米）；起步收步各多少秒；平时最快每秒拐多少度；下一段拐多少度以上算掉头（停下来原地转）
    const float Reach = 0.05f, Pass = 0.3f, Far = 0.45f, StepIn = 0.35f, Steer = 150f, Sharp = 100f;
    /// 看路：往前看多远、离路线多近算挡着、贴身多近算挡着、绕的时候离玩家多远（米）；等多久才绕、隔多久再试、等多久就改去别处（秒）
    const float Ahead = 1f, Aside = 0.5f, Touch = 0.6f, Around = 0.6f, WaitFirst = 2.5f, WaitAgain = 1.5f, GiveUp = 20f;
    /// 快走的时候提前多久要格子、哪都去不了隔多久再试、说完话至少再待多久、站姿换回来要多久、说完话停多久再走（秒）
    const float MapLead = 3f, RetryLater = 15f, StayAfterTalk = 10f, PoseFade = 0.8f, TalkTail = 0.8f;

    readonly StrollDef def;
    readonly Random dice;
    readonly bool canChat;
    readonly BodyPose now = new(), step = new(), snap = new(), idle = new();
    readonly List<Vector3> route = new();
    int next;
    float left, tIdle, tWalk, tAct, tTurn, turned, turnT, turnFor, pace, settle, tail, fadeT, fadeFor, clearFor, heldFor, nextPlan;
    bool go, halting, blocked, held;
    /// 路线最后那个点格子上站不下（沙发跟前），直接走过去、绕不了
    bool tailOff;
    /// 转身：身体照哪段动作动、转完接着摆哪个站姿（null = 站着，空的 = 聊天的）
    Round round;
    string land;

    /// 每秒走多少米（HideoutLife 量完身材填）；探好的格子（同上，null = 还没探）；要不要探
    public float Speed;
    public WalkMap Map;
    public bool WantMap { get; private set; }
    /// 算骨头的那位：脚和胯现在在哪问它（HideoutLife 量完身材填；null = 当她照待机站着）
    public BodySolver Solver;
    /// 各站姿里两只脚怎么踩（HideoutLife 装好站姿以后填，空名字 = 聊天的）：有的才能边转身边摆
    public readonly Dictionary<string, BodyPose> Stands = new();

    public Vector3 At { get; private set; }
    /// 脸朝几度（0 = +z，顺时针）
    public float Yaw { get; private set; }
    public Doing Now { get; private set; }
    /// 正待在哪个站点（走着的时候是 null）、要去哪个；正在做的事
    public Spot Here { get; private set; }
    public Spot Goal { get; private set; }
    public Act Act { get; private set; }
    /// 现在这个站姿是走到半路被叫住摆的（聊天用）
    public bool Chatting { get; private set; }
    /// 这一刻的身体；正一口气转过去（不是就 null）；转到一半、已经在摆转完的站姿了
    public BodyPose Body { get; } = new();
    public Pivot Pivot { get; private set; }
    public bool Landing => land != null && (Pivot == null || Pivot.Part >= LandFrom);
    /// 给测试和日志看的：走了多少米、绕开几次、换了几个站点
    public float Walked { get; private set; }
    public int Detours { get; private set; }
    public int Visits { get; private set; }

    /// canChat = 有聊天姿势（走着被叫住时摆）
    internal HideoutStroll(StrollDef def, Random dice, bool canChat)
    {
        this.def = def;
        this.dice = dice;
        this.canChat = canChat;
        Speed = def.Walk.Speed;
        def.Idle.Sample(0f, idle);
    }

    internal bool Acting => Now is Doing.ActIn or Doing.Act or Doing.ActOut;

    /// 随便挑一个站点，直接摆在那儿、当她早就在了（刚出现、玩家走开好一会儿又回来）
    internal void Place()
    {
        var s = def.Spots[dice.Next(def.Spots.Count)];
        route.Clear();
        next = 0;
        Goal = null;
        (At, Yaw) = (s.At, s.Facing);
        go = halting = blocked = held = Chatting = WantMap = false;
        pace = settle = fadeT = fadeFor = tIdle = tWalk = 0f;
        (Pivot, land, Map) = (null, null, null);
        Settle(s);
        if (Now == Doing.ActIn) (Now, tAct) = (Doing.Act, (float)dice.NextDouble() * Act.Loop.Seconds);
        fadeFor = 0f;
        Shape(0f);
    }

    /// 每帧一次（dt 秒）
    internal void Frame(float dt, in Senses s)
    {
        dt = Math.Min(dt, 0.1f);
        Watch(dt, s);
        if (Here != null) Stay(dt, s);
        if (Now == Doing.Pose) Posing(dt, s);
        if (Now == Doing.Stand) Stand(dt, s);
        if (Now == Doing.Turn) Turning(dt);
        else if (Now == Doing.Walk) Walking(dt, s);
        else if (Acting) DoAct(dt);
        Shape(dt);
    }

    // ───────────────────────── 待着、挑下一个地方 ─────────────────────────

    /// 到站：待多久、做什么
    void Settle(Spot s)
    {
        Here = s;
        Goal = null;
        (Map, WantMap) = (null, false);           // 家具可能会变（设施升级），下次动身前重新探
        Visits++;
        left = s.StayMin + (float)dice.NextDouble() * (s.StayMax - s.StayMin);
        Act = s.Acts.Count > 0 ? s.Acts[dice.Next(s.Acts.Count)] : null;
        Now = Act != null ? Doing.ActIn : string.IsNullOrEmpty(s.Pose) ? Doing.Stand : Doing.Pose;
        tAct = 0f;
        Fade(0.25f);
    }

    /// 待着：时间到了、格子也探好了就走；玩家正和她说话不走
    void Stay(float dt, in Senses s)
    {
        if (s.Engaged || Chatting) { left = Math.Max(left, StayAfterTalk); return; }
        left -= dt;
        if (left < MapLead) WantMap = true;
        if (left > 0f || Map == null || Now is Doing.Turn or Doing.ActIn || settle > 0f) return;
        if (Leave(s)) return;
        left = RetryLater;
        (Map, WantMap) = (null, false);
    }

    /// 挑下一个站点（玩家正站在那儿的不去）、排好路，动身。哪都去不了回 false
    bool Leave(in Senses s)
    {
        if (!Pick(s, Here)) return false;
        Here = null;
        WantMap = false;
        if (Now == Doing.Act) { Now = Doing.ActOut; tAct = 0f; Fade(0.2f); }
        else if (Now == Doing.Pose) Unpose();
        return true;
    }

    /// 从现在的地方随机挑一个走得到的站点（except 不要），路线排进 route
    bool Pick(in Senses s, Spot except)
    {
        var others = new List<Spot>(def.Spots);
        others.Remove(except);
        while (others.Count > 0)
        {
            var i = dice.Next(others.Count);
            var to = others[i];
            others.RemoveAt(i);
            if (s.HasPlayer && Calc.Flat(s.Player - to.At).Length() < 1f && MathF.Abs(s.Player.Y - to.At.Y) < 1.5f) continue;
            if (Plan(to) is not { } path) continue;
            route.Clear();
            route.AddRange(path);
            next = 0;
            Goal = to;
            return true;
        }
        return false;
    }

    /// 排一条去 to 的路：平时沿作者画的线走；某一段在格子上走不通（门框、家具）就换成找路；没画线 / 沿线走不通就整条找路。走不到回 null
    List<Vector3> Plan(Spot to)
    {
        var path = new List<Vector3>();
        var from = At;
        if (Here?.Via is { } via) path.Add(from = via);
        if ((to.Via ?? Map.Beside(to.At)) is not { } door) return null;
        var line = def.Lines?.Route(from, door, def.Lines.Index(Here?.On), def.Lines.Index(to.On));
        line?.Add(door);
        var legs = (line != null ? Legs(from, line) : null) ?? Map.Path(from, door);
        if (legs == null) return null;
        path.AddRange(legs);
        tailOff = to.Via != null || !Map.Has(WalkMap.At(to.At.X), WalkMap.At(to.At.Z));
        if (tailOff || path.Count == 0) path.Add(to.At);
        else path[^1] = to.At;
        if (!tailOff) Approach(path, to);
        return path;
    }

    /// 到了站点要转过身去的：先停在旁边一点（path 的最后一点换成那儿），转身那两步正好把她送进站点
    void Approach(List<Vector3> path, Spot to)
    {
        var from = path.Count > 1 ? path[^2] : At;
        var stand = PoseAt(to);
        for (var i = 0; i < 2; i++)
        {
            var way = Calc.Flat(path[^1] - from);
            float yaw = Calc.Yaw(way), ang = Calc.Turn(yaw, to.Facing);
            if (way.Length() < 0.8f || MathF.Abs(ang) <= TurnMin) return;
            var p = Smoothest(ang, yaw, to.At, Feet(idle, to.At, yaw), stand != null ? Stands[stand] : idle, null, null, d => Fits(from, to.At - d));
            path[^1] = to.At - (p.To - p.From) + Calc.Unit(way) * Reach;       // 收步停在离最后一点 Reach 的地方
        }
    }

    /// 在这个站点摆哪个站姿（能边转边摆的；要坐下的、没写的、没装上的是 null）
    string PoseAt(Spot s) => s.Acts.Count == 0 && !string.IsNullOrEmpty(s.Pose) && Stands.ContainsKey(s.Pose) ? s.Pose : null;

    /// 从 a 直着挪到 b 有没有地方站
    bool Fits(Vector3 a, Vector3 b) => Map != null && Map.Has(WalkMap.At(b.X), WalkMap.At(b.Z)) && Map.Clear(a, b, false);

    /// 一段段核：直着走得通的照走，走不通的那一段找路绕；有一段绕不过去回 null
    List<Vector3> Legs(Vector3 from, List<Vector3> line)
    {
        var path = new List<Vector3>();
        foreach (var p in line)
        {
            if (Calc.Flat(p - from).Length() < 0.1f) continue;
            if (Map.Clear(from, p, false)) path.Add(p with { Y = Map.Floor(p, At.Y) });
            else if (Map.Path(from, p) is { } way) path.AddRange(way);
            else return null;
            from = path[^1];
        }
        return path;
    }

    // ───────────────────────── 站着、转身、走 ─────────────────────────

    /// 站着：在换姿势就等着；边转边摆完了就算到了；有人跟她说话就转过去听；路没走完接着走；到地方了转到该朝的方向
    void Stand(float dt, in Senses s)
    {
        if (settle > 0f) { settle -= dt; return; }
        if (land != null) { Landed(); return; }
        if (s.Engaged) { Listen(s); return; }
        if (next < route.Count) { Depart(s); return; }
        var spot = Here ?? Goal;
        if (spot == null) return;
        if (Calc.Flat(spot.At - At).Length() > Far) { route.Add(spot.At); return; }        // 半路聊天挪开了：走回去
        var ang = Calc.Turn(Yaw, spot.Facing);
        if (MathF.Abs(ang) > TurnMin) { BeginTurn(ang, PoseAt(spot)); return; }
        Slide(dt);
        Yaw += Math.Clamp(ang, -40f * dt, 40f * dt);
        if (Goal != null && MathF.Abs(ang) < 0.5f && Calc.Flat(Goal.At - At).Length() < 0.01f) Settle(Goal);
    }

    /// 边转边摆完了，两只脚已经踩在站姿该踩的地方：直接算到站，或者开始聊天
    void Landed()
    {
        var chat = land.Length == 0;
        land = null;
        if (chat) (Now, Chatting, tail) = (Doing.Pose, true, TalkTail);
        else if (Goal != null)
        {
            (At, Yaw) = (Goal.At, Goal.Facing);
            Settle(Goal);
        }
    }

    /// 走着 / 站着被叫住：转过来面对玩家，再摆聊天的姿势（没有就站着听）
    void Listen(in Senses s)
    {
        var to = Calc.Flat(s.Player - At);
        var ang = s.HasPlayer && to.Length() > 0.1f ? Calc.Turn(Yaw, Calc.Yaw(to)) : 0f;
        if (MathF.Abs(ang) > TurnMin)
        {
            BeginTurn(ang, canChat ? "" : null, s.Player);
            Chatting = land != null;
        }
        else if (canChat) (Now, Chatting, tail) = (Doing.Pose, true, TalkTail);
    }

    /// 摆着站姿；半路聊天的那种，说完停一下换回来接着走
    void Posing(float dt, in Senses s)
    {
        if (!Chatting) return;
        if (s.Engaged) { tail = TalkTail; return; }
        if ((tail -= dt) > 0f) return;
        Chatting = false;
        Unpose();
    }

    /// 从站姿里出来：接着要转身的，直接从站姿转出去；不用转的先花 PoseFade 秒换回站着的样子
    void Unpose()
    {
        Now = Doing.Stand;
        settle = !held && !blocked && Heading() is { } ang && MathF.Abs(ang) > TurnMin ? 0f : PoseFade;
    }

    /// 出发去下一个点：玩家挡着就等 / 绕；方向差得多先原地转过去
    void Depart(in Senses s)
    {
        if (held)
        {
            if (blocked && heldFor > nextPlan) Detour(s);
            return;
        }
        if (Heading() is not { } ang) return;
        if (MathF.Abs(ang) > TurnMin) BeginTurn(ang, null, route[next]);
        else (Now, go) = (Doing.Walk, true);
    }

    /// 下一个点在多偏的方向（度）；就在脚边的点跳过，没有点了回 null
    float? Heading()
    {
        for (; next < route.Count; next++)
        {
            var to = Calc.Flat(route[next] - At);
            if (to.Length() >= Reach + 0.05f) return Calc.Turn(Yaw, Calc.Yaw(to));
        }
        return null;
    }

    /// 开始一次原地转身（度，正 = 右转）：一口气转过去，每只脚一步。stand = 转完接着摆哪个站姿（null = 站着）、face = 转完要正对着哪（没写 = 站点的朝向）
    void BeginTurn(float ang, string stand, Vector3? face = null)
    {
        var end = stand != null ? Stands.GetValueOrDefault(stand) : null;
        var feet = Solver != null ? new[] { Solver.Treads[0], Solver.Treads[1] } : Feet(idle, At, Yaw);
        Pivot = Smoothest(ang, Yaw, At, feet, end ?? idle, face, face == null ? (Goal ?? Here)?.At : null, d => Fits(At, At + d));
        if (Solver != null) Pivot.HipFrom = Solver.HipAt;
        round = def.Round(Pivot.By > 0f);
        (Now, land, turnT, turnFor, tTurn, turned) = (Doing.Turn, end != null ? stand : null, 0f, 0.75f + MathF.Abs(Pivot.By) / 255f, 0f, 0f);
        Fade(0.2f);
    }

    /// 身体 p 站在 at、脸朝 yaw 度时两只脚踩在哪
    Tread[] Feet(BodyPose p, Vector3 at, float yaw) => new[] { Tread.Of(p, 0, def.Idle.ToToe[0], at, yaw, Size), Tread.Of(p, 1, def.Idle.ToToe[1], at, yaw, Size) };

    /// 两只脚这么踩着、脸朝 yaw 度站着时胯在哪（世界坐标，高度不看）
    Vector3 Hips(Tread[] feet, float yaw)
    {
        var stand = Feet(idle, Vector3.Zero, 0f);
        return (feet[0].Ball + feet[1].Ball) * 0.5f + Calc.Rot(Calc.Around(Vector3.UnitY, yaw), Calc.Flat(idle.Hip) * Size - (stand[0].Ball + stand[1].Ball) * 0.5f);
    }

    /// 她的腿比动作里的长几倍（走路按这个换算过）
    float Size => Speed / def.Walk.Speed;

    /// 一口气转过去怎么转最顺：往哪边转、人顺便挪多少，一样样试（Pivot.Cost）。at / yaw 现在站哪、朝哪，feet 两只脚现在踩在哪，end 转完的身体；
    /// face = 转完要正对着哪（写了就不看 ang），to = 一定要停在哪，free = 挪这么多有没有地方站
    Pivot Smoothest(float ang, float yaw, Vector3 at, Tread[] feet, BodyPose end, Vector3? face, Vector3? to, Func<Vector3, bool> free)
    {
        float low = float.MaxValue, foot = Calc.Flat(def.Idle.ToToe[0]).Length() * Size;
        Pivot best = null;
        var turn = Calc.Around(Vector3.UnitY, yaw);
        foreach (var n in Nudges)
        {
            var d = to is { } t ? t - at : Calc.Rot(turn, n);
            if (best != null && (to != null || n.Length() >= low)) break;
            if (best != null && !free(d)) continue;
            var by = face is { } f ? Calc.Turn(yaw, Calc.Yaw(Calc.Flat(f - at - d))) : ang;
            for (var k = MathF.Abs(by) > EitherWay ? 2 : 1; k > 0; k--, by -= 360f * MathF.Sign(by))
            {
                var p = new Pivot(by, yaw, at, at + d, feet, Feet(end, at + d, yaw + by)) { Long = foot };
                var cost = p.Cost(def.Round(by > 0f).Hip);
                if (cost < low) (best, low) = (p, cost);
            }
        }
        (best.HipFrom, best.HipTo) = (Hips(feet, yaw), Hips(best.End, best.Yaw));
        return best;
    }

    /// 转身时人可以顺便挪的那些量（右、前各多少米，5 厘米一格，从近到远；第一个是不挪）
    static readonly Vector3[] Nudges = MakeNudges();

    static Vector3[] MakeNudges()
    {
        var all = new List<Vector3>();
        for (var x = -8; x <= 8; x++)
            for (var z = -5; z <= 5; z++) all.Add(new Vector3(x * 0.05f, 0f, z * 0.05f));
        all.Sort((a, b) => a.LengthSquared().CompareTo(b.LengthSquared()));
        return all.ToArray();
    }

    /// 转身中：身子匀着转过去，人跟着挪，动作里抬脚、落脚的时刻对到 Pivot 的那几拍上。转完后面没有别的事就等收势放完
    void Turning(float dt)
    {
        turnT += dt;
        var x = turnT / turnFor;
        var part = Pivot.Ease(x);
        Yaw += Pivot.By * (part - turned);
        turned = part;
        Pivot.Part = MathF.Min(1f, x);
        At = Pivot.At;
        tTurn = round.Time(x, turnFor);
        if (x < 1f || (land == null && next >= route.Count && round.Clip != null && tTurn < round.Clip.Seconds && Goal is not { Acts.Count: > 0 })) return;
        Yaw = Calc.Turn(0f, Yaw);
        Body.Stand(idle);
        (Now, tIdle, Pivot) = (Doing.Stand, 0f, null);
        Fade(0.3f);
    }

    /// 到站时停得差几厘米：趁转身 / 站定慢慢挪准（脚钉着，看不出来）
    void Slide(float dt)
    {
        if (Goal != null && Calc.Flat(Goal.At - At).Length() < 0.4f) At = Calc.Toward(At, Goal.At, 0.08f * dt);
    }

    /// 走：朝下一个点拐着走；挡路 / 被叫住 / 到头 / 要掉头就收步停下，停稳了回到「站着」
    void Walking(float dt, in Senses s)
    {
        if (blocked || s.Engaged || halting || next >= route.Count) go = false;
        else
        {
            var to = Calc.Flat(route[next] - At);
            bool stop = next == route.Count - 1 || TurnsBack(next);
            if (to.Length() < (stop ? Reach + Speed * StepIn * 0.5f : Pass))
            {
                next++;
                if (stop) (go, halting) = (false, true);
            }
            else
            {
                go = true;
                // 平时最快每秒拐 Steer 度；离目标近又没对准时按「走到之前刚好拐过去」再快一点，不然会绕着目标打转
                float ang = Calc.Turn(Yaw, Calc.Yaw(to)), need = MathF.Abs(ang) / Math.Max(0.05f, to.Length() / Math.Max(0.1f, Speed));
                var most = Math.Max(Steer * Math.Max(pace, 0.3f), Math.Min(need, 540f)) * dt;
                Yaw += Math.Clamp(ang, -most, most);
            }
        }
        pace = Calc.Toward(pace, go ? 1f : 0f, dt / StepIn);
        if (pace <= 0f && !go) { (Now, tWalk, halting) = (Doing.Stand, 0f, false); return; }
        var far = Speed * Calc.Smooth(pace) * dt;
        At += Calc.Rot(Calc.Around(Vector3.UnitY, Yaw), Vector3.UnitZ) * far;
        if (next < route.Count) At = At with { Y = Calc.Toward(At.Y, route[next].Y, 0.3f * dt) };
        Walked += far;
        tWalk += dt;
    }

    /// 路线走到第 i 个点以后要不要掉头（死胡同）
    bool TurnsBack(int i)
    {
        Vector3 came = Calc.Flat(route[i] - (i > 0 ? route[i - 1] : At)), then = Calc.Flat(route[i + 1] - route[i]);
        return then.Length() > 0.2f && MathF.Abs(Calc.Turn(Calc.Yaw(came), Calc.Yaw(then))) > Sharp;
    }

    // ───────────────────────── 看路 ─────────────────────────

    /// 玩家挡没挡着，等了多久
    void Watch(float dt, in Senses s)
    {
        blocked = InWay(s);
        if (blocked)
        {
            clearFor = 0f;
            if (!held) (held, heldFor, nextPlan) = (true, 0f, WaitFirst);
        }
        else if (held)
        {
            clearFor += dt;
            if (clearFor > 0.3f || next >= route.Count) held = false;
        }
        if (held) heldFor += dt;
    }

    /// 沿剩下的路线往前看 1 米，玩家离这段路不到半米，或者贴到身边了（在背后的不算）
    bool InWay(in Senses s)
    {
        if (!s.HasPlayer || next >= route.Count || Here != null || MathF.Abs(s.Player.Y - At.Y) > 1.5f) return false;
        var (from, see) = (At, Ahead);
        for (var i = next; i < route.Count && i < next + 8 && see > 0f; i++)
        {
            var seg = Calc.Flat(route[i] - from);
            var len = seg.Length();
            if (len < 1e-3f) continue;
            Vector3 u = seg / len, q = Calc.Flat(s.Player - from);
            float along = Vector3.Dot(q, u), use = Math.Min(len, see);
            if (i == next && q.Length() < Touch && along > -0.05f) return true;
            if (!(i == next && along < 0f) && (q - u * Math.Clamp(along, 0f, use)).Length() < Aside) return true;
            see -= use;
            from = route[i];
        }
        return false;
    }

    /// 等不到让路：绕开玩家，接回原路线上第一个离玩家 1 米以外的点，后面的照走；绕不过去过一会儿再试，等太久就改去别处
    void Detour(in Senses s)
    {
        nextPlan = heldFor + WaitAgain;
        if (Map == null) return;
        if (heldFor > GiveUp && Pick(s, Goal)) { held = false; return; }
        // 已经贴得更近了就按现在的距离算，不然起步那格就走不了
        var off = new KeepOff { On = true, At = s.Player, Radius = Math.Clamp(Calc.Flat(s.Player - At).Length() - 0.05f, 0.3f, Around) };
        var tailAt = tailOff ? route.Count - 1 : route.Count;       // 最后那一小段绕不了，只能等
        for (var j = next; j < tailAt && j < next + 12; j++)
        {
            if (j < tailAt - 1 && Calc.Flat(route[j] - s.Player).Length() < 1f) continue;
            if (Map.Path(At, route[j], off) is not { } way) continue;
            route.RemoveRange(next, j - next + 1);
            route.InsertRange(next, way);
            held = false;
            Detours++;
            return;
        }
    }

    // ───────────────────────── 坐下 / 姿势 ─────────────────────────

    /// 坐下 → 坐着 → （Stay 说走）站起来 → 站着
    void DoAct(float dt)
    {
        tAct += dt;
        if (Now == Doing.ActIn && tAct >= Act.In.Seconds) (Now, tAct) = (Doing.Act, 0f);
        else if (Now == Doing.ActOut && tAct >= Act.Out.Seconds) (Now, tAct, tIdle, Act) = (Doing.Stand, 0f, 0f, null);
    }

    /// 从现在的样子慢慢过渡到接下来的（秒）
    void Fade(float seconds)
    {
        snap.Mix(Body, Body, 0f);
        (fadeT, fadeFor) = (0f, seconds);
    }

    /// 这一刻的身体：转身 / 坐下用那一段，别的 = 待机和走路按快慢混；换段的头零点几秒从上一段过渡过来
    void Shape(float dt)
    {
        tIdle += dt;
        if (Now == Doing.Turn && round.Clip != null) round.Clip.Sample(tTurn, now);
        else if (Now == Doing.ActIn) Act.In.Sample(tAct, now);
        else if (Now == Doing.Act) Act.Loop.Sample(tAct, now);
        else if (Now == Doing.ActOut) Act.Out.Sample(tAct, now);
        else
        {
            def.Idle.Sample(tIdle, now);
            var e = Now == Doing.Walk ? Calc.Smooth(pace) : 0f;
            if (e > 0f)
            {
                def.Walk.Sample(tWalk, step);
                now.Mix(now, step, e);
                now.Down[0] = now.Down[1] = false;           // 走路不钉脚
            }
        }
        if (fadeT < fadeFor)
        {
            fadeT += dt;
            Body.Mix(snap, now, Calc.Smooth(fadeT / fadeFor));
        }
        else Body.Mix(now, now, 0f);
    }
}
