using System;
using System.Collections.Generic;
using System.Diagnostics;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.AI;

namespace VisitAPI.Client;

/// 现场补地图：玩家走到 AI 导航网格外时，沿他走过的路补一条走廊（每 0.2 米摸地面、站得下的格子拼成薄板、BuildNavMeshData + AddNavMeshData，做法同 ZoneNavPatch），同伴踩着脚印走上去；只在有同伴跟着时补（EscortFollow 每 0.1 秒调 Track）。
/// ⚠️ 补的路只让同伴走（兵算路一律用「全部区域」、不分代理类型）：补丁离原网格留半米多的缝、不加连接、多边形标一个原地图没用的区域号；同伴的路由 Way 经「门」跨缝拼（原生贴网格在 0.4 米内找，半米的缝走着就过去了），误落到补丁上的别的兵每秒挪回原地图。
/// ⚠️ 运行时加的网格不跟场景走，出图必须全部拆掉（Clear）。
static class TrailNav
{
    sealed class Patch
    {
        public int Id;
        public NavMeshDataInstance Data;
        public NavMeshData Keep;
        public Bounds Box;
        public readonly List<NavMeshLinkInstance> Links = new();
    }

    /// 同伴专用的门：Native 在原地图上、Patch 在补丁上，中间隔着缝、直线走得过去（没墙、高差小）
    readonly struct Door
    {
        public readonly Vector3 Native, Patch;
        public Door(Vector3 native, Vector3 patch) { Native = native; Patch = patch; }
    }

    /// 门的一个走向：从 In 进、从 Out 出；InPatch = 从补丁那头进
    readonly struct Gate
    {
        public readonly Vector3 In, Out;
        public readonly int Door;
        public readonly bool InPatch;
        public Gate(Vector3 i, Vector3 o, int door, bool inPatch) { In = i; Out = o; Door = door; InPatch = inPatch; }
    }

    /// 要摸的一格：格号、离它最近的脚印高度、到那个脚印的距离²
    readonly struct Spot
    {
        public readonly int X, Z;
        public readonly float RefY, D;
        public Spot(int x, int z, float refY, float d) { X = x; Z = z; RefY = refY; D = d; }
    }

    /// 摸到的一格地面
    readonly struct Floor
    {
        public readonly int X, Z;
        public readonly Vector3 P;
        public Floor(int x, int z, Vector3 p) { X = x; Z = z; P = p; }
    }

    sealed class Job
    {
        public string Why;
        public float Radius;
        public readonly List<Vector3> Feet = new();
        public readonly List<Spot> Todo = new();
        public int Next;
        public readonly List<Floor> Walk = new();
        /// 挨着原地图、留作缝的格子（地面点、离它最近的原地图点）：找门用
        public readonly List<(Vector3 floor, Vector3 native)> Band = new();
        public Stopwatch Clock;
    }

    sealed class Plan
    {
        public Vector3 From, To;
        public Vector3[] Way;
        public float At;
    }

    const float CellSize = 0.2f;
    /// 走廊左右各多宽（米；够同伴偏开走队形）、开局脚边那块的半径（米）
    const float Corridor = 3.5f, Blob = 6f;
    /// 离原地图这么近（米）的格子不补（留缝，见类说明）
    const float KeepOff = 0.45f;
    /// 玩家离原地图这么远、离补丁这么远（米），算在 AI 地图外
    const float OffNative = 1f, OffPatch = 0.6f;
    const float FootEvery = 0.5f;
    const float TriedWithin = 0.75f;
    const int TriedMax = 400;
    /// 攒够这么长、或者第一个脚印等了这么久就补一段
    const float ChunkLength = 4f, ChunkWait = 1f;
    /// 摸地面：从脚印高度往上这么高开始往下打；格子地面和脚印高差在这么多以内（米）
    const float RayFrom = 1.8f, MaxRise = 1.5f;
    /// 站不站得下：胶囊半径 0.15、脚下 0.25～1.8 米；网格退边 0.1、体素 0.08（同 ZoneNavPatch）
    const float CapsuleRadius = 0.15f, AgentRadius = 0.1f, VoxelSize = 0.08f;
    /// 每帧最多摸多久（毫秒）
    const long FrameBudgetMs = 2;
    /// 一段少于这么多格不补
    const int MinCells = 6;
    /// 门：两点水平 1.3 米内、高差 0.4 米内（原生贴网格往上只认 0.5 米）、中间没墙；门与门隔 2 米；一段最多 4 扇
    const float DoorReach = 1.3f, DoorDy = 0.4f, DoorGap = 2f;
    const int DoorsPerPatch = 4;
    /// 补丁之间的连接：各往自己那块里进 0.4 米取端点，隔 2 米一条，一段最多 6 条；相邻两格高差 0.35 米内才算挨着
    const float LinkIn = 0.4f, LinkGap = 2f, SeamDy = 0.35f;
    const int LinksPerPatch = 6;
    /// 一局最多补多少段（防止内存吃光）
    const int MaxPatches = 600;
    /// 区域号：挑一个原地图方圆 1000 米内都没用到的
    static readonly int[] AreaChoices = { 29, 28, 27, 26, 25, 24 };
    const float AreaProbe = 1000f;
    /// 别的兵落到补丁上：每秒查一次，挪回 10 米内的原地图（没有就放宽到 60 米）
    const float EvictEvery = 1f, EvictReach = 10f, EvictFar = 60f;
    /// 拼路：一扇门的两头各试离起点 / 终点最近的 6 个走向，留走得通的 3 个
    const int GateTry = 6, GateKeep = 3;
    /// 补的路上「直线走不走得过去」：每隔这么远（米）看一次、这么近要有网格、相邻两点高差在这么多以内；超过 SweepMax 不看（见 SeamSweep）
    const float SweepStep = 0.25f, SweepReach = 0.45f, SweepDy = 0.5f, SweepMax = 15f;
    /// 直线走不到头时找最远处：沿线二分几次（15 米的线精度约半米）；终点贴网格时水平挪开超过 EndSlack 米就不算走得到（见 Direct）
    const int StopSteps = 5;
    const float EndSlack = 0.5f;

    static readonly List<Patch> patches = new();
    static readonly List<Door> doors = new();
    /// 补过的格子：格号 → 地面高度；同一格上下还有别的层的记在 upper（少见，分开放省内存）
    static readonly Dictionary<long, float> taken = new();
    static readonly Dictionary<long, List<float>> upper = new();
    static readonly List<Vector3> feet = new();
    /// 补过的脚印（最近 400 个，见 Tried）
    static readonly List<Vector3> tried = new();
    static readonly List<Plan> cache = new();
    static readonly HashSet<string> bounced = new();
    static readonly NavMeshPath path = new();
    static readonly int[] Dx = { 1, -1, 0, 0 }, Dz = { 0, 0, 1, -1 };
    static Job job;
    /// 补丁用的区域号：-1 = 还没挑，-2 = 挑不到（这一局不补）
    static int area = -1;
    static int made, solid = -1;
    static float feetSince, nextSample, nextEvict, nextBlob;

    /// 这一局补过地图（拼路、查补丁才有意义）
    public static bool Active => patches.Count > 0;

    static int PatchMask => area >= 0 ? 1 << area : 0;

    /// 只有原地图（不含现场补的）：别的兵取刷兵点用（StorySpawns），补丁只给同伴走
    internal static int NativeMask => area >= 0 ? ~(1 << area) : NavMesh.AllAreas;

    // ───────────────────────── 什么时候补 ─────────────────────────

    /// EscortFollow 每 0.1 秒调：0.25 秒看一次玩家，脚落地、离原地图 1 米外也不在补丁上就每半米记一个脚印，攒够 4 米或等了 1 秒补一段；走回能走的地方时把剩下的补完
    public static void Track(Player owner)
    {
        if (owner == null || area == -2 || Time.time < nextSample) return;
        nextSample = Time.time + 0.25f;
        if (owner.MovementContext?.IsGrounded != true) return;
        var p = owner.Position;
        if (Walkable(p)) { Flush(); return; }
        if (Tried(p)) return;   // 这里补过了还是站不了（太陡、太窄），别每秒重补一遍
        if (feet.Count == 0) feetSince = Time.time;
        if (feet.Count == 0 || (p - feet[feet.Count - 1]).sqrMagnitude >= FootEvery * FootEvery) feet.Add(p);
        if (Length(feet) >= ChunkLength || Time.time - feetSince >= ChunkWait) Flush();
    }

    /// 0.75 米内有补过的脚印（补过就不再补：补好了玩家在补丁上，补不出来再补也一样）
    static bool Tried(Vector3 p)
    {
        for (var i = tried.Count - 1; i >= 0; i--)
            if ((tried[i] - p).sqrMagnitude < TriedWithin * TriedWithin) return true;
        return false;
    }

    /// 刷在玩家身边的同伴取不到点（玩家站在 AI 地图外）时调（StorySpawns、EscortRaid.StepPlacing、StoryPerch）：
    /// 在那里补一块半径 6 米的，补好后下一次取点就取得到；5 秒最多开工一次。
    public static void EnsureAround(Vector3 at)
    {
        if (job != null || area == -2 || Time.time < nextBlob || Walkable(at) || Tried(at)) return;
        nextBlob = Time.time + 5f;
        if (!ChooseArea(at)) return;
        Start(new List<Vector3> { at }, Blob, "next to the player, for a companion to stand on");
    }

    /// 带路的同伴（EscortLead，1 秒一次）：路线 from～to 里不在 AI 地图上、也没补过的点，挑第一段连着的（最多 12 个，约 36 米）当脚印补走廊，
    /// 让它走到跟前就接得上；正在补别的就等下一次。
    public static void EnsureAlong(List<Vector3> pts, int from, int to)
    {
        if (job != null || area == -2 || pts == null) return;
        var run = new List<Vector3>();
        for (var k = Math.Max(from, 0); k <= to && k < pts.Count && run.Count < 12; k++)
        {
            if (!Walkable(pts[k]) && !Tried(pts[k])) { run.Add(pts[k]); continue; }
            if (run.Count > 0) break;
        }
        if (run.Count == 0 || !ChooseArea(run[0])) return;
        Start(run, Corridor, "the guide's route ahead");
    }

    /// 战局里每帧调（RaidWatcher）：推进正在补的那段；补过地图的话每秒查一次有没有别的兵落到补丁上。
    public static void Work()
    {
        if (job != null) Advance(job);
        if (patches.Count == 0 || Time.time < nextEvict) return;
        nextEvict = Time.time + EvictEvery;
        try { Evict(); }
        catch (Exception e) { Warn("evict", "companion path patches: checking that only companions use them failed: " + e.GetBaseException().Message); }
    }

    /// 进图 / 出图：拆掉这一局补的网格和连接，忘掉门、格子、区域号（下一张图重挑）。
    public static void Clear()
    {
        job = null;
        foreach (var p in patches) Remove(p);
        patches.Clear();
        doors.Clear();
        taken.Clear();
        upper.Clear();
        feet.Clear();
        tried.Clear();
        cache.Clear();
        bounced.Clear();
        area = -1;
        made = 0;
        nextSample = nextEvict = nextBlob = 0f;
    }

    /// 这一点 AI 走得了：原地图 1 米内，或者补丁 0.6 米内。
    static bool Walkable(Vector3 p) =>
        NavMesh.SamplePosition(p, out _, OffNative, NativeMask) || area >= 0 && patches.Count > 0 && NavMesh.SamplePosition(p, out _, OffPatch, PatchMask);

    /// 把攒的脚印补成一段（正在补别的就等它补完）
    static void Flush()
    {
        if (feet.Count == 0 || job != null) return;
        var at = new List<Vector3>(feet);
        feet.Clear();
        if (ChooseArea(at[0])) Start(at, Corridor, "the player's walk off the AI map");
    }

    static float Length(List<Vector3> pts)
    {
        var s = 0f;
        for (var i = 1; i < pts.Count; i++) s += Vector3.Distance(pts[i - 1], pts[i]);
        return s;
    }

    /// 挑补丁的区域号：从 29 往下，原地图方圆 1000 米内一块都没用到的就用（补丁的多边形全标这个号，靠它分清哪块是补的）；都被用了就这一局不补。
    static bool ChooseArea(Vector3 near)
    {
        if (area >= 0) return true;
        if (area == -2) return false;
        foreach (var a in AreaChoices)
        {
            if (NavMesh.SamplePosition(near, out _, AreaProbe, 1 << a)) continue;
            area = a;
            Plugin.L.LogInfo($"VisitAPI: companion path patches use navmesh area {a} (the game's AI map has none within {AreaProbe:0} m), so they stay apart from it.");
            return true;
        }
        area = -2;
        Warn("area", "companion path patches: every spare navmesh area is used by the game's AI map; companions get no patched paths this raid.");
        return false;
    }

    // ───────────────────────── 补一段 ─────────────────────────

    static void Start(List<Vector3> at, float radius, string why)
    {
        if (patches.Count >= MaxPatches) { Warn("max", $"companion path patches: {MaxPatches} pieces already this raid; not patching more."); return; }
        var j = new Job { Why = why, Radius = radius, Clock = Stopwatch.StartNew() };
        j.Feet.AddRange(at);
        tried.AddRange(at);
        if (tried.Count > TriedMax) tried.RemoveRange(0, tried.Count - TriedMax);
        Cells(j);
        job = j;
    }

    /// 要摸的格子：每个脚印方圆 radius 米内的格子（世界坐标 0.2 米一格），一格只摸一次，高度参照离它最近的那个脚印
    static void Cells(Job j)
    {
        var index = new Dictionary<long, int>();
        var r2 = j.Radius * j.Radius;
        foreach (var f in j.Feet)
        {
            int x0 = Mathf.FloorToInt((f.x - j.Radius) / CellSize), x1 = Mathf.CeilToInt((f.x + j.Radius) / CellSize);
            int z0 = Mathf.FloorToInt((f.z - j.Radius) / CellSize), z1 = Mathf.CeilToInt((f.z + j.Radius) / CellSize);
            for (var x = x0; x <= x1; x++)
                for (var z = z0; z <= z1; z++)
                {
                    float dx = x * CellSize - f.x, dz = z * CellSize - f.z, d = dx * dx + dz * dz;
                    if (d > r2) continue;
                    var key = Key(x, z);
                    if (!index.TryGetValue(key, out var i)) { index[key] = j.Todo.Count; j.Todo.Add(new Spot(x, z, f.y, d)); }
                    else if (d < j.Todo[i].D) j.Todo[i] = new Spot(x, z, f.y, d);
                }
        }
    }

    /// 每帧摸 2 毫秒，摸完了做网格；出错就扔掉这一段（只记一次警告），不让它每帧报错。
    static void Advance(Job j)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            while (j.Next < j.Todo.Count)
            {
                Scan(j, j.Todo[j.Next++]);
                if ((j.Next & 15) == 0 && sw.ElapsedMilliseconds >= FrameBudgetMs) return;
            }
            job = null;
            Finish(j);
        }
        catch (Exception e)
        {
            job = null;
            Warn("build", "companion path patches: building a piece failed; companions may not follow off the AI map there: " + e.GetBaseException().Message);
        }
    }

    /// 一格：摸地面 → 补过了就跳过 → 离原地图 0.45 米内的留作缝（记下找门用）→ 其余的补
    static void Scan(Job j, Spot s)
    {
        var floor = FloorAt(s);
        if (!floor.HasValue) return;
        var p = floor.Value;
        if (Taken(s.X, s.Z, p.y, 0.5f, out _)) return;
        if (NavMesh.SamplePosition(p, out var near, KeepOff, NativeMask)) { j.Band.Add((p, near.position)); return; }
        j.Walk.Add(new Floor(s.X, s.Z, p));
    }

    /// 这一格的地面：从脚印高度往上 1.8 米往下打，碰到的面要朝上（不超过 45°）、和脚印高差 1.5 米内、上面站得下人（胶囊）。
    /// 碰到的东西比脚印高 1.5 米以上（树冠、檐、头顶的桥）就从它下面接着往下打，最多 3 次；在高度范围内却不合格的就不要这一格（下面多半是石头 / 地形内部）。
    static Vector3? FloorAt(Spot s)
    {
        var from = new Vector3(s.X * CellSize, s.RefY + RayFrom, s.Z * CellSize);
        var bottom = s.RefY - MaxRise;
        for (var i = 0; i < 3; i++)
        {
            if (!Physics.Raycast(from, Vector3.down, out var hit, from.y - bottom + 0.3f, Solid, QueryTriggerInteraction.Ignore)) return null;
            var p = hit.point;
            if (p.y - s.RefY > MaxRise) { from = p + Vector3.down * 0.05f; continue; }
            if (hit.normal.y < 0.7f || s.RefY - p.y > MaxRise) return null;
            return Shared.CapsuleBlocked(p + Vector3.up * (0.25f + CapsuleRadius), p + Vector3.up * (1.8f - CapsuleRadius), CapsuleRadius, Solid) ? null : p;
        }
        return null;
    }

    /// 摸完一段：拼薄板做网格并加进去 → 记下和老补丁挨着的地方（必须在记格子之前）→ 记格子 → 找门 → 和老补丁连上；每段一条日志（只在 Verbose 打开时记，正常玩每走几米一段）。
    static void Finish(Job j)
    {
        var c = j.Feet[j.Feet.Count - 1];
        if (j.Walk.Count < MinCells)
        {
            if (Plugin.Verbose.Value)
                Plugin.L.LogInfo($"VisitAPI: companion path patches: no ground to patch near ({c.x:0.#}, {c.y:0.#}, {c.z:0.#}) ({j.Walk.Count} cells; too steep, too tight or already patched).");
            return;
        }
        var box = BoundsOf(j.Walk);
        var data = NavMeshBuilder.BuildNavMeshData(Settings(), Strips(j.Walk), box, Vector3.zero, Quaternion.identity);
        if (data == null) { Warn("data", "companion path patches: the game could not build a navmesh piece; companions may not follow off the AI map."); return; }
        // ⚠️ 一个参数的 AddNavMeshData 游戏本体里没有（互操作层补出来的，一调就抛）：用三个参数那个（原点、不转）
        var p = new Patch { Id = ++made, Data = NavMesh.AddNavMeshData(data, Vector3.zero, Quaternion.identity), Keep = data, Box = box };
        patches.Add(p);
        cache.Clear();
        var seams = Seams(j.Walk);
        Take(j.Walk);
        var d = Doors(j.Band);
        var l = Link(p, seams);
        if (!Plugin.Verbose.Value) return;
        Plugin.L.LogInfo($"VisitAPI: companion path patch #{p.Id} ({j.Why}): {j.Walk.Count} walkable cells around {j.Feet.Count} footprint(s) up to ({c.x:0.#}, {c.y:0.#}, {c.z:0.#}), "
            + $"{d} door(s) to the AI map ({doors.Count} in all), {l} link(s) to earlier pieces, {j.Clock.ElapsedMilliseconds} ms.");
    }

    /// 站得下的格子按行（同一个 z、x 连着、高差 0.08 米内）拼成 0.1 米厚的薄板（顶面就是地面），标补丁的区域号
    static Il2CppSystem.Collections.Generic.List<NavMeshBuildSource> Strips(List<Floor> walk)
    {
        var sources = new Il2CppSystem.Collections.Generic.List<NavMeshBuildSource>();
        walk.Sort((a, b) => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X));
        var run = new List<Floor>();
        foreach (var f in walk)
        {
            var joins = run.Count > 0 && f.Z == run[0].Z && f.X == run[run.Count - 1].X + 1 && Mathf.Abs(f.P.y - run[0].P.y) <= 0.08f;
            if (!joins) { Strip(sources, run); run.Clear(); }
            run.Add(f);
        }
        Strip(sources, run);
        return sources;
    }

    static void Strip(Il2CppSystem.Collections.Generic.List<NavMeshBuildSource> sources, List<Floor> run)
    {
        if (run.Count == 0) return;
        var a = run[0].P;
        var b = run[run.Count - 1].P;
        var src = new NavMeshBuildSource();
        src.shape = NavMeshBuildSourceShape.Box;
        src.size = new Vector3(b.x - a.x + CellSize, 0.1f, CellSize);
        src.transform = Matrix4x4.TRS(new Vector3((a.x + b.x) * 0.5f, (a.y + b.y) * 0.5f - 0.05f, a.z), Quaternion.identity, Vector3.one);
        src.area = area;
        sources.Add(src);
    }

    static Bounds BoundsOf(List<Floor> walk)
    {
        var b = new Bounds(walk[0].P, Vector3.zero);
        foreach (var f in walk) b.Encapsulate(f.P);
        b.Expand(new Vector3(2f, 4f, 2f));
        return b;
    }

    /// 兵（0 号代理）的网格设置，退边 0.1 米、体素 0.08 米（同 ZoneNavPatch：胶囊已经离障碍 0.15 米）
    static NavMeshBuildSettings Settings()
    {
        var s = NavMesh.GetSettingsByID(0);
        s.agentRadius = AgentRadius;
        s.overrideVoxelSize = true;
        s.voxelSize = VoxelSize;
        return s;
    }

    // ───────────────────────── 格子、门、补丁之间的连接 ─────────────────────────

    static long Key(int x, int z) => ((long)x << 32) | (uint)z;

    /// 这一格在 y 上下 tol 米内补过没有（found = 补过的那一层的高度）
    static bool Taken(int x, int z, float y, float tol, out float found)
    {
        found = 0f;
        var k = Key(x, z);
        if (!taken.TryGetValue(k, out var h)) return false;
        if (Mathf.Abs(h - y) <= tol) { found = h; return true; }
        if (!upper.TryGetValue(k, out var ys)) return false;
        foreach (var u in ys)
            if (Mathf.Abs(u - y) <= tol) { found = u; return true; }
        return false;
    }

    static void Take(List<Floor> walk)
    {
        foreach (var f in walk)
        {
            var k = Key(f.X, f.Z);
            if (!taken.ContainsKey(k)) { taken[k] = f.P.y; continue; }
            if (!upper.TryGetValue(k, out var ys)) upper[k] = ys = new List<float>(1);
            ys.Add(f.P.y);
        }
    }

    /// 新的一段里挨着老补丁的格子（前后左右一格、高差 0.35 米内）：(新格地面, 老格地面)
    static List<(Vector3 mine, Vector3 theirs)> Seams(List<Floor> walk)
    {
        var list = new List<(Vector3, Vector3)>();
        foreach (var f in walk)
            for (var k = 0; k < 4; k++)
            {
                int x = f.X + Dx[k], z = f.Z + Dz[k];
                if (Taken(x, z, f.P.y, SeamDy, out var y)) list.Add((f.P, new Vector3(x * CellSize, y, z * CellSize)));
            }
        return list;
    }

    /// 门：留作缝的格子里，离它最近的原地图点 ↔ 离它最近的补丁点（1.3 米内），水平 1.3 米内、高差 0.4 米内、膝盖和胸口高度都没墙挡；
    /// 门与门隔 2 米，一段最多 4 扇。门不是导航网格的连接，只有 Way 知道它。
    static int Doors(List<(Vector3 floor, Vector3 native)> band)
    {
        var n = 0;
        foreach (var (floor, native) in band)
        {
            if (n >= DoorsPerPatch) break;
            if (doors.Exists(d => (d.Native - native).sqrMagnitude < DoorGap * DoorGap)) continue;
            if (!NavMesh.SamplePosition(floor, out var mine, DoorReach, PatchMask)) continue;
            var b = mine.position;
            if (Flat(b - native).magnitude > DoorReach || Mathf.Abs(b.y - native.y) > DoorDy || !Clear(native, b)) continue;
            doors.Add(new Door(native, b));
            n++;
        }
        return n;
    }

    /// 新的一段和老补丁连上：挨着的地方各往自己那块里进 0.4 米、贴到补丁上当端点（⚠️ 端点一定要贴到网格上），中间没墙就加一条双向连接（标补丁的区域号）；
    /// 隔 2 米一条，最多 6 条。连不上的地方同伴仍能沿脚印走过去（缝只有 0.2 米），只是拼路算不过去。
    static int Link(Patch p, List<(Vector3 mine, Vector3 theirs)> seams)
    {
        var ends = new List<Vector3>();
        foreach (var (mine, theirs) in seams)
        {
            if (ends.Count >= LinksPerPatch) break;
            if (ends.Exists(m => (m - mine).sqrMagnitude < LinkGap * LinkGap)) continue;
            var dir = Flat(mine - theirs).normalized;
            if (!NavMesh.SamplePosition(mine + dir * LinkIn, out var a, 0.3f, PatchMask)) continue;
            if (!NavMesh.SamplePosition(theirs - dir * LinkIn, out var b, 0.3f, PatchMask)) continue;
            if ((a.position - b.position).sqrMagnitude < 0.09f || !Clear(a.position, b.position)) continue;
            var link = NavMesh.AddLink(new NavMeshLinkData
            {
                startPosition = b.position, endPosition = a.position, width = 0.6f,
                costModifier = -1f, bidirectional = true, area = area, agentTypeID = 0
            });
            if (!link.valid) continue;
            p.Links.Add(link);
            ends.Add(mine);
        }
        return ends.Count;
    }

    /// 两点之间膝盖（0.4 米）和胸口（1.4 米）高度都没东西挡（同 ZoneNavPatch.Clear）
    static bool Clear(Vector3 a, Vector3 b) =>
        !Physics.Linecast(a + Vector3.up * 0.4f, b + Vector3.up * 0.4f, Solid, QueryTriggerInteraction.Ignore)
        && !Physics.Linecast(a + Vector3.up * 1.4f, b + Vector3.up * 1.4f, Solid, QueryTriggerInteraction.Ignore);

    static void Remove(Patch p)
    {
        foreach (var l in p.Links)
        {
            try { if (l.valid) NavMesh.RemoveLink(l); }
            catch { }
        }
        try { if (p.Data.valid) NavMesh.RemoveNavMeshData(p.Data); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: companion path patch #{p.Id}: could not remove it: {e.GetBaseException().Message}"); }
    }

    /// 墙、地面、石头、家具所在的层（同 ZoneNavPatch；门的两层不算）；触发体一律不算。EscortTrail 判断断口也用。
    internal static int Solid
    {
        get
        {
            if (solid >= 0) return solid;
            var m = 0;
            foreach (var n in new[] { "LowPolyCollider", "HighPolyCollider", "Terrain", "Default" })
            {
                var l = LayerMask.NameToLayer(n);
                if (l >= 0) m |= 1 << l;
            }
            return solid = m;
        }
    }

    // ───────────────────────── 同伴的路 ─────────────────────────

    /// 这一点 0.5 米内是补出来的地图
    internal static bool OnPatch(Vector3 p) => area >= 0 && patches.Count > 0 && NavMesh.SamplePosition(p, out _, 0.5f, PatchMask);

    /// 同伴从 a 能不能直线走到 b（不要最远处时用这个，省得二分）。
    /// ⚠️ 游戏本体没有 NavMesh.Raycast（互操作层补出来的那个一调就抛）：用算路判，只有起点终点两个拐点 = 直线走得过去（Direct）；补丁上跨缝的看 SeamSweep
    internal static bool Straight(Vector3 a, Vector3 b) => Direct(a, b, out _) || SeamSweep(a, b, out _);

    /// 同上，走不过去时 stop = 这条直线上走得到的最远处（贴在网格上，Farthest）
    internal static bool Straight(Vector3 a, Vector3 b, out Vector3 stop)
    {
        if (Direct(a, b, out _)) { stop = b; return true; }
        stop = Farthest(a, b);
        if (SeamSweep(a, b, out var far)) { stop = b; return true; }
        if ((far - a).sqrMagnitude > (stop - a).sqrMagnitude) stop = far;
        return false;
    }

    /// a → b 在全部网格上算得通、路上只有起点终点两个拐点、终点贴网格时水平挪开不到 EndSlack 米（b 在墙里 / 坎下就不算）；end = 贴好的终点
    static bool Direct(Vector3 a, Vector3 b, out Vector3 end)
    {
        end = a;
        if (!NavMesh.CalculatePath(a, b, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete) return false;
        var c = path.corners;
        if (c.Length != 2) return false;
        var e = c[1];
        float dx = e.x - b.x, dz = e.z - b.z;
        if (dx * dx + dz * dz > EndSlack * EndSlack) return false;
        end = e;
        return true;
    }

    /// a → b 这条直线上从 a 直线走得到的最远处：二分 StopSteps 次，回最后一个走得通的点；一个都不通回 a
    static Vector3 Farthest(Vector3 a, Vector3 b)
    {
        float lo = 0f, hi = 1f;
        var best = a;
        for (var i = 0; i < StopSteps; i++)
        {
            var mid = (lo + hi) * 0.5f;
            if (Direct(a, Vector3.Lerp(a, b, mid), out var end)) { lo = mid; best = end; }
            else hi = mid;
        }
        return best;
    }

    /// 有一头在补出来的路上、15 米以内：沿直线每 0.25 米看一次（块与块之间的缝算路要绕门，Direct 过不去）；far = 最后一个合格的点
    static bool SeamSweep(Vector3 a, Vector3 b, out Vector3 far)
    {
        far = a;
        if (patches.Count == 0 || (a - b).sqrMagnitude > SweepMax * SweepMax || !OnPatch(a) && !OnPatch(b)) return false;
        return Sweep(a, b, out far);
    }

    /// 沿直线每 0.25 米：0.45 米内有网格（哪一块都行，原生贴网格在 0.4 米内找）、和上一点贴上去的高差 0.5 米内（不是坎）、膝盖高度没东西挡
    /// （同 EscortTrail.IsHop 的判法）。far = 最后一个合格的点。
    static bool Sweep(Vector3 a, Vector3 b, out Vector3 far)
    {
        far = a;
        var prev = a;
        var n = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(a, b) / SweepStep));
        for (var k = 1; k <= n; k++)
        {
            var p = Vector3.Lerp(a, b, (float)k / n);
            if (!NavMesh.SamplePosition(p, out var h, SweepReach, NavMesh.AllAreas) || Mathf.Abs(h.position.y - prev.y) > SweepDy) return false;
            if (Physics.Linecast(prev + Vector3.up * 0.4f, h.position + Vector3.up * 0.4f, Solid, QueryTriggerInteraction.Ignore)) return false;
            prev = far = h.position;
        }
        return true;
    }

    /// 同伴从 from 走到 to 的路（拐点）：先在全部网格上直接算，整条通就用；不通就经过门拼（ViaDoors）；拼不出返回 null。同样的起点终点（1 米内）2 秒内不重算。
    internal static Vector3[] Way(Vector3 from, Vector3 to)
    {
        if (Full(from, to, out var direct)) return direct;
        if (doors.Count == 0) return null;
        foreach (var c in cache)
            if (Time.time - c.At < 2f && (c.From - from).sqrMagnitude < 1f && (c.To - to).sqrMagnitude < 1f) return c.Way;
        var way = ViaDoors(from, to);
        if (cache.Count >= 6) cache.RemoveAt(0);
        cache.Add(new Plan { From = from, To = to, Way = way, At = Time.time });
        return way;
    }

    /// 经过门拼路：先试一扇门（起点走得到门的这头、门的那头走得到终点），不行再试两扇（孤岛 → 门 → 补丁 → 门 → 另一块原地图）。
    /// 走向按起点 / 终点在补丁还是原地图上先筛一遍，每头只试离得最近的 6 个、留走得通的 3 个，最多算十几次路，挑总长最短的。
    static Vector3[] ViaDoors(Vector3 from, Vector3 to)
    {
        var gates = Gates();
        bool fromPatch = OnPatch(from), toPatch = OnPatch(to);
        var firsts = Reach(gates, g => g.InPatch == fromPatch, g => (g.In - from).sqrMagnitude, g => Full(from, g.In, out var w) ? w : null);
        Vector3[] best = null;
        var bestLen = float.MaxValue;
        foreach (var (g, a) in firsts)
            if (g.InPatch != toPatch && Full(g.Out, to, out var b)) Keep(ref best, ref bestLen, a, b);
        if (best != null || firsts.Count == 0) return best;
        // 第二扇门的出口在终点那一侧；第一扇的出口和第二扇的入口在同一侧（出口一侧 = 入口的另一侧）
        var lasts = Reach(gates, g => g.InPatch != toPatch, g => (g.Out - to).sqrMagnitude, g => Full(g.Out, to, out var w) ? w : null);
        foreach (var (f, a) in firsts)
            foreach (var (l, c) in lasts)
                if (f.Door != l.Door && f.InPatch != l.InPatch && Full(f.Out, l.In, out var b)) Keep(ref best, ref bestLen, a, b, c);
        return best;
    }

    static List<Gate> Gates()
    {
        var list = new List<Gate>(doors.Count * 2);
        for (var i = 0; i < doors.Count; i++)
        {
            list.Add(new Gate(doors[i].Native, doors[i].Patch, i, false));
            list.Add(new Gate(doors[i].Patch, doors[i].Native, i, true));
        }
        return list;
    }

    /// 合 side 的走向里按 order 从近到远试前 6 个，leg 算得出路的留下（最多 3 个）
    static List<(Gate g, Vector3[] w)> Reach(List<Gate> gates, Func<Gate, bool> side, Func<Gate, float> order, Func<Gate, Vector3[]> leg)
    {
        var pick = gates.FindAll(g => side(g));
        pick.Sort((a, b) => order(a).CompareTo(order(b)));
        var kept = new List<(Gate, Vector3[])>();
        for (var i = 0; i < pick.Count && i < GateTry && kept.Count < GateKeep; i++)
        {
            var w = leg(pick[i]);
            if (w != null) kept.Add((pick[i], w));
        }
        return kept;
    }

    /// 几段拐点接起来，比现在最好的短就留下
    static void Keep(ref Vector3[] best, ref float bestLen, params Vector3[][] legs)
    {
        var all = new List<Vector3>();
        foreach (var leg in legs) all.AddRange(leg);
        var len = 0f;
        for (var i = 1; i < all.Count; i++) len += Vector3.Distance(all[i - 1], all[i]);
        if (len >= bestLen) return;
        bestLen = len;
        best = all.ToArray();
    }

    /// 在全部网格上算 a → b，整条通才算（拐点抄出来）
    static bool Full(Vector3 a, Vector3 b, out Vector3[] corners)
    {
        corners = null;
        if (!NavMesh.CalculatePath(a, b, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete) return false;
        var c = CornersOf(path);
        if (c.Length == 0) return false;
        corners = c;
        return true;
    }

    /// 网格路的拐点抄成普通数组（不在循环里反复读引擎的数组）。EscortFollow 也用
    internal static Vector3[] CornersOf(NavMeshPath path)
    {
        var c = path.corners;
        var arr = new Vector3[c.Length];
        for (var i = 0; i < arr.Length; i++) arr[i] = c[i];
        return arr;
    }

    // ───────────────────────── 只让同伴走 ─────────────────────────

    /// 每秒一次：活着的兵里，不是同伴、站在补丁上（0.4 米内有补丁、没有原地图）的，挪回 10 米内的原地图。
    static void Evict()
    {
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null) return;
        foreach (var pl in alive)
        {
            // 趴在高处的同伴还没登记成同伴（叫它跟上时才登记），但它脚下的补丁就是给它补的，不能挪走
            if (pl == null || !pl.IsAI || EscortRaid.IsEscortProfile(pl.ProfileId) || StoryPerch.Holds(pl)) continue;
            var pos = pl.Position;
            if (!NearPatch(pos) || !NavMesh.SamplePosition(pos, out _, 0.4f, PatchMask) || NavMesh.SamplePosition(pos, out _, 0.4f, NativeMask)) continue;
            Bounce(pl, pos);
        }
    }

    static bool NearPatch(Vector3 pos)
    {
        foreach (var p in patches)
            if (p.Box.Contains(pos)) return true;
        return false;
    }

    static void Bounce(Player pl, Vector3 pos)
    {
        var bot = pl.AIData?.BotOwner;
        if (bot == null) return;
        var name = pl.Profile?.Info?.Nickname ?? pl.ProfileId;
        if (!NavMesh.SamplePosition(pos, out var back, EvictReach, NativeMask) && !NavMesh.SamplePosition(pos, out back, EvictFar, NativeMask))
        {
            Warn("bounce-" + pl.ProfileId, $"companion path patches: {name} ended up on a patch, but there is no AI map within {EvictFar:0} m to move it back to.");
            return;
        }
        var err = Put(bot, back.position);
        if (!bounced.Add(pl.ProfileId ?? "?")) return;
        Plugin.L.LogInfo($"VisitAPI: companion path patches: {name} ended up on a patch (only companions may walk there); "
            + $"moved it {Vector3.Distance(pos, back.position):0.0} m back onto the AI map" + (err != null ? $" (resync failed: {err})." : "."));
    }

    /// 把兵挪到 at（贴在网格上的点），再把原生 Mover 记的路点 / 贴网格点对齐到新位置，⚠️ 不对齐的话它以为自己还在老地方。
    /// 挪本身出错照常抛；对齐出错返回错误信息（人已挪过去）。EscortFollow 掉队传送 / 过断口也用。
    internal static string Put(BotOwner bot, Vector3 at)
    {
        bot.StopMove();
        bot.GetPlayer.Teleport(at + Vector3.up * 0.25f, false);
        return Resync(bot, at);
    }

    /// 把原生 Mover 记的路点 / 贴网格点对齐到 at（人已经在那里），出错返回错误信息。EscortHop 跳 / 翻完也用。
    internal static string Resync(BotOwner bot, Vector3 at)
    {
        try
        {
            var mover = bot.Mover;
            mover.PositionOnWayInner = at;
            mover._lastGoodCastPoint = at;
            mover._prevSuccessLinkedFrom = at;
            mover._prevLinkPos = at;
            mover.SetPlayerToNavMesh(at, Vector3.zero, out _);
            return null;
        }
        catch (Exception e) { return e.GetBaseException().Message; }
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);

    static void Warn(string key, string message) => Shared.WarnOnce("TrailNav." + key, message);
}
