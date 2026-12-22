using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.AI;

namespace VisitAPI.Client;

/// 计时区（StayZones）补路：区域里没有兵的导航网格时，现场补一块网格（射线摸地板、站得下的格子拼成薄板，见 Scan），并在门口接上外面现成的网格，兵才走得进来。
/// 原生覆盖一成以上就不补；每局每个区域只补一次；出图全部拆掉（运行时加的网格不跟场景走，带到别的图会在同样坐标多出一块假网格）。
/// ⚠️ 不能用 NavMeshBuilder 直接拿场景碰撞体做网格：游戏的网格碰撞体运行时不可读，会被全部跳过。
/// ⚠️ 网格退边用 0.1 米（原生 0.3）：胶囊已经离墙 0.15，再按原生退 0.3 会把窄门封死。
static class ZoneNavPatch
{
    sealed class Patch
    {
        public string Id;
        public NavMeshDataInstance Data;
        public NavMeshData Keep;
        public readonly List<NavMeshLinkInstance> Links = new();
    }

    // 单位：米。Cell 取样格距；CapsuleRadius 探站位的胶囊半径；AgentRadius / VoxelSize 网格退边 / 体素；
    // NativeEnough 原生网格覆盖比例达到就不补；LinkReach 门口连接里侧端点的水平搜索半径；LinkGap 两条连接最小间距；LinkDy 允许高差
    const float Cell = 0.2f;
    const float CapsuleRadius = 0.15f;
    const float AgentRadius = 0.1f;
    const float VoxelSize = 0.08f;
    const float NativeEnough = 0.1f;
    const float LinkReach = 3f, LinkGap = 1.5f, LinkDy = 0.5f;

    static readonly List<Patch> patches = new();
    static readonly HashSet<string> tried = new();
    static int solid = -1;

    /// 计时区开始计时时调。每局每个区域只试一次，失败只写警告（兵停在门口）。
    public static void Ensure(GameObject area, string id)
    {
        if (area == null || string.IsNullOrEmpty(id) || !tried.Add(id)) return;
        try { Build(area, id); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: zone {id}: could not patch the bot navmesh, bots will stop at its doors: {e.GetBaseException().Message}"); }
    }

    /// 出图时调：拆掉这一局补的网格和门口连接。
    public static void Clear()
    {
        foreach (var p in patches) Remove(p);
        patches.Clear();
        tried.Clear();
    }

    /// 补一个区域：先量原生覆盖，不够就摸地板、建网格、接门口。
    static void Build(GameObject area, string id)
    {
        var box = area.GetComponent<BoxCollider>();
        if (box == null) return;
        var sw = Stopwatch.StartNew();
        var native = Coverage(area, box);
        if (native >= NativeEnough) { Plugin.L.LogInfo($"VisitAPI: zone {id}: bots can already walk in ({native:P0} of it has navmesh), not patched."); return; }
        var outside = Entrances(area, box);   // 必须补之前找：这时候只有现成的网格
        var floor = new List<Vector3>();
        var sources = Scan(area, box, floor);
        if (sources.Count == 0) { Plugin.L.LogWarning($"VisitAPI: zone {id}: found no floor to patch; bots will stop at its doors."); return; }
        var data = NavMeshBuilder.BuildNavMeshData(Settings(), sources, Bounds(area, box), Vector3.zero, Quaternion.identity);
        if (data == null) { Plugin.L.LogWarning($"VisitAPI: zone {id}: building the navmesh patch failed; bots will stop at its doors."); return; }
        // ⚠️ 1.3.5 上一个参数的 AddNavMeshData 是补出来的、一调就抛，用游戏本体有的三个参数那个（原点、不转）
        var p = new Patch { Id = id, Data = NavMesh.AddNavMeshData(data, Vector3.zero, Quaternion.identity), Keep = data };
        patches.Add(p);
        var doors = Link(p, area, outside, floor);
        Plugin.L.LogInfo($"VisitAPI: zone {id}: no bot navmesh inside, patched {floor.Count} walkable cells ({sources.Count} strips) "
            + $"and linked {p.Links.Count} entrance(s) {doors}, {sw.ElapsedMilliseconds} ms.");
    }

    /// 区域里本来有多少比例的点有网格：每 1.5 米、盒底往上 0.5 米找一次（半径 1 米），贴到的点还要在盒子里。
    static float Coverage(GameObject area, BoxCollider box)
    {
        int hit = 0, total = 0;
        foreach (var local in Grid(box, 1.5f))
        {
            total++;
            var p = area.transform.TransformPoint(local + new Vector3(0f, -box.size.y * 0.5f + 0.5f, 0f));
            if (NavMesh.SamplePosition(p, out var h, 1f, NavMesh.AllAreas) && RaidTriggers.Contains(area, h.position)) hit++;
        }
        return total == 0 ? 1f : (float)hit / total;
    }

    /// 盒子四周往外 1 / 2 米的现成网格点（在盒子外面），0.5 米内只留一个。
    static List<Vector3> Entrances(GameObject area, BoxCollider box)
    {
        var found = new List<Vector3>();
        var half = box.size * 0.5f;
        var y = -half.y + 0.5f;
        foreach (var d in new[] { 1f, 2f })
            foreach (var local in Ring(half.x + d, half.z + d, 0.5f))
            {
                var p = area.transform.TransformPoint(box.center + new Vector3(local.x, y, local.y));
                if (!NavMesh.SamplePosition(p, out var h, 1f, NavMesh.AllAreas) || RaidTriggers.Contains(area, h.position)) continue;
                if (!found.Exists(f => (f - h.position).sqrMagnitude < 0.25f)) found.Add(h.position);
            }
        return found;
    }

    /// 射线摸地：站得下的格子按行（本地 x 方向）拼成薄板；floor 收集每个站得下的格子（接门口用）。
    static Il2CppSystem.Collections.Generic.List<NavMeshBuildSource> Scan(GameObject area, BoxCollider box, List<Vector3> floor)
    {
        var sources = new Il2CppSystem.Collections.Generic.List<NavMeshBuildSource>();
        var half = box.size * 0.5f;
        for (var z = -half.z; z <= half.z; z += Cell)
        {
            var run = new List<Vector3>();
            for (var x = -half.x; x <= half.x; x += Cell)
            {
                var f = FloorAt(area, box, x, z);
                if (f.HasValue && (run.Count == 0 || Mathf.Abs(f.Value.y - run[0].y) <= 0.08f)) { run.Add(f.Value); floor.Add(f.Value); continue; }
                Strip(sources, run, area);
                run.Clear();
                if (f.HasValue) { run.Add(f.Value); floor.Add(f.Value); }
            }
            Strip(sources, run, area);
        }
        return sources;
    }

    /// 本地 (x, z) 这一格的地板：从盒顶往下打射线，要朝上、在盒子里、上面站得下人；不行返回 null。
    static Vector3? FloorAt(GameObject area, BoxCollider box, float x, float z)
    {
        var half = box.size * 0.5f;
        var top = area.transform.TransformPoint(box.center + new Vector3(x, half.y, z));
        // ⚠️ 射线和胶囊都必须忽略触发体（同 TrailNav）：Default 层上的触发体不是地板、也不挡人
        if (!Physics.Raycast(top, Vector3.down, out var hit, box.size.y + 0.3f, Solid, QueryTriggerInteraction.Ignore)) return null;
        if (hit.normal.y < 0.7f || !RaidTriggers.Contains(area, hit.point + Vector3.up * 0.05f)) return null;
        var p = hit.point;
        return Shared.CapsuleBlocked(p + Vector3.up * (0.25f + CapsuleRadius), p + Vector3.up * (1.8f - CapsuleRadius), CapsuleRadius, Solid) ? null : p;
    }

    /// 一行里连着的格子拼成一块 0.1 米厚的薄板（顶面就是地板）。
    static void Strip(Il2CppSystem.Collections.Generic.List<NavMeshBuildSource> sources, List<Vector3> run, GameObject area)
    {
        if (run.Count == 0) return;
        var first = run[0];
        var last = run[run.Count - 1];
        var src = new NavMeshBuildSource();
        src.shape = NavMeshBuildSourceShape.Box;
        src.size = new Vector3(Vector3.Distance(first, last) + Cell, 0.1f, Cell);
        src.transform = Matrix4x4.TRS((first + last) * 0.5f - new Vector3(0f, 0.05f, 0f), area.transform.rotation, Vector3.one);
        src.area = 0;
        sources.Add(src);
    }

    /// 兵（0 号代理）的网格设置，退边改成 0.1 米、体素 0.08 米（原因见类说明）。
    static NavMeshBuildSettings Settings()
    {
        var s = NavMesh.GetSettingsByID(0);
        s.agentRadius = AgentRadius;
        s.overrideVoxelSize = true;
        s.voxelSize = VoxelSize;
        return s;
    }

    static Bounds Bounds(GameObject area, BoxCollider box) =>
        new(area.transform.TransformPoint(box.center), Vector3.Scale(box.size, area.transform.lossyScale) + Vector3.one * 2f);

    /// 门口连接：外面的现成网格点 ↔ 盒子里贴在补好的网格上、中间没墙挡的一格；返回接上的位置（写日志用）。
    static string Link(Patch p, GameObject area, List<Vector3> outside, List<Vector3> floor)
    {
        var made = new List<Vector3>();
        foreach (var e in outside)
        {
            if (made.Exists(m => (m - e).sqrMagnitude < LinkGap * LinkGap)) continue;
            var inside = Inside(area, floor, e);
            if (!inside.HasValue) continue;
            var link = NavMesh.AddLink(new NavMeshLinkData
            {
                startPosition = e, endPosition = inside.Value, width = 0.8f,
                costModifier = -1f, bidirectional = true, area = 0, agentTypeID = 0
            });
            if (!link.valid) continue;
            p.Links.Add(link);
            made.Add(e);
        }
        return made.Count == 0 ? "" : "at " + string.Join(", ", made.ConvertAll(m => $"({m.x:0.#}, {m.y:0.#}, {m.z:0.#})"));
    }

    /// 连接的里侧端点：盒子里离 e 水平 3 米内、高差 0.5 米内的地板格按远近试（最多 40 格），
    /// 先贴到补好的网格上（贴完还要在盒子里），再看和 e 之间有没有墙挡，第一个过关的就是。
    /// ⚠️ 端点必须贴到网格上：网格边缘会往里退一点，直接拿边缘格子当端点会落在网格外，连接接不上、兵绕路原地不动。
    /// ⚠️ 要按远近挨个试，不能只看最近一格：最近那格可能隔着门框斜过去被墙挡。
    static Vector3? Inside(GameObject area, List<Vector3> floor, Vector3 e)
    {
        var near = new List<(float d, Vector3 f)>();
        foreach (var f in floor)
        {
            if (Mathf.Abs(f.y - e.y) > LinkDy) continue;
            var d = (f.x - e.x) * (f.x - e.x) + (f.z - e.z) * (f.z - e.z);
            if (d <= LinkReach * LinkReach) near.Add((d, f));
        }
        near.Sort((a, b) => a.d.CompareTo(b.d));
        for (var i = 0; i < near.Count && i < 40; i++)
        {
            if (!NavMesh.SamplePosition(near[i].f, out var h, 0.5f, NavMesh.AllAreas) || !RaidTriggers.Contains(area, h.position)) continue;
            if (Clear(e, h.position)) return h.position;
        }
        return null;
    }

    /// 两点之间膝盖（0.4 米）和胸口（1.4 米）高度都没有墙挡：穿的是门。窗户下面有墙，膝盖高度会被挡。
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
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: zone {p.Id}: could not remove its navmesh patch: {e.GetBaseException().Message}"); }
    }

    /// 墙、地板、家具所在的层（门的两层 DoorLowPolyCollider / Interactive 不算，门口才走得通）。
    static int Solid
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

    /// 盒子本地坐标里的格点（x, 0, z），相对盒心。
    static IEnumerable<Vector3> Grid(BoxCollider box, float step)
    {
        var half = box.size * 0.5f;
        for (var z = -half.z; z <= half.z; z += step)
            for (var x = -half.x; x <= half.x; x += step)
                yield return box.center + new Vector3(x, 0f, z);
    }

    /// 本地平面上 hx × hz 这个矩形一圈的点（每 step 米一个）
    static IEnumerable<Vector2> Ring(float hx, float hz, float step)
    {
        for (var x = -hx; x <= hx; x += step) { yield return new Vector2(x, -hz); yield return new Vector2(x, hz); }
        for (var z = -hz + step; z < hz; z += step) { yield return new Vector2(-hx, z); yield return new Vector2(hx, z); }
    }
}
