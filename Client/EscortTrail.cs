using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

namespace VisitAPI.Client;

/// 玩家的脚印：玩家每走半米在导航网格上记一个点（最多 120 个），给队友一整段「沿脚印到玩家」的路线，而不是每 0.5 秒换一个目标点（原生每换一次路兵就刹一下）。
/// 玩家走到 AI 地图外时脚印先排队，等 TrailNav 补的地图补好再接上；相邻脚印之间走不过去的地方记成断口（LastHop），路线停在断口前由 EscortFollow 想办法过去。
/// 掉头不清空，由 Route 的抄近路和 Back 遇到掉头就停来处理。
static class EscortTrail
{
    /// 脚印间距（米）；最多留多少个；一步超过这么远（米，传送）从头记
    const float Spacing = 0.5f;
    const int Max = 120;
    const float Jump = 5f;
    /// 离脚印这么远（米）以内才算接得上；高差这么多（米）以上的脚印不算
    const float JoinWithin = 4f, NearestDy = 1.2f;
    /// 路线上拐弯（方向变这么多度）或者每隔这么远（米）留一个点
    const float KeepAngle = 15f, KeepEvery = 4f;
    /// 抄近路最多试几次直线
    const int ShortcutTries = 15;
    /// 记的时候 1.5 米内贴网格；排队等补地图的脚印补好后 0.6 米内贴（记的时候就在 1.5 米内的照 1.5）
    const float SnapNow = 1.5f, SnapLater = 0.6f;
    /// 排队的脚印最多等多久（秒）、最多排多少个
    const float PendingFor = 12f;
    const int PendingMax = 240;
    /// 断口：两个脚印之间直线上每隔这么远（米）看一次，这么近以内要有网格（见 IsHop）
    const float HopProbe = 0.25f, HopReach = 0.45f;
    /// 排队的脚印后面已经有贴得上网格的（玩家回到 AI 地图上了）：最前面那个最多再等这么多秒
    const float PendingBackOn = 3f;

    /// 一个断口：From = 断口前最后一个脚印，To = 断口后第一个（按走的方向）
    internal readonly struct Hop
    {
        public readonly Vector3 From, To;
        public Hop(Vector3 from, Vector3 to) { From = from; To = to; }
        /// 往上为正
        public float Rise => To.y - From.y;
    }

    static readonly List<Vector3> points = new();
    /// hops[i] = 从 points[i-1] 到 points[i] 是断口（和 points 一一对应）
    static readonly List<bool> hops = new();
    /// 排队等补地图的脚印：原始位置、记下的时刻、记的时候 1.5 米内有没有网格
    static readonly List<(Vector3 raw, float at, bool near)> pending = new();

    /// 上一条 Route 有一半以上的点偏不出去（窄处）：队友应该踩着脚印排成一列
    public static bool LastSqueezed { get; private set; }

    /// 上一条 Route / Between 停在了这个断口前（null = 没断）
    public static Hop? LastHop { get; private set; }

    public static void Clear()
    {
        points.Clear();
        hops.Clear();
        pending.Clear();
        LastHop = null;
    }

    /// 记脚印（EscortFollow 每 0.1 秒调）：脚离了地不记；离上一个点半米以上才记，1.5 米内贴得上导航网格就记贴上的点；
    /// 贴不上（AI 地图外）或前面还有排队的，就记原始位置排队；一步 5 米以上从头记
    public static void Record(Vector3 at, bool grounded)
    {
        Resolve();
        if (!grounded) return;
        var n = points.Count;
        var last = pending.Count > 0 ? pending[pending.Count - 1].raw : n > 0 ? points[n - 1] : (Vector3?)null;
        if (last.HasValue && (at - last.Value).sqrMagnitude < Spacing * Spacing) return;
        var near = NavMesh.SamplePosition(at, out var hit, SnapNow, NavMesh.AllAreas);
        if (near && pending.Count == 0) { Append(hit.position); return; }
        pending.Add((at, Time.time, near));
        if (pending.Count > PendingMax) pending.RemoveAt(0);
        Resolve();
    }

    /// 排队的脚印：最前面那个贴得上网格了就接到脚印后面，接着看下一个；贴不上的等 12 秒（那里补不出来）就扔掉；
    /// 玩家已回到 AI 地图上（后面排着贴得上的）就只等 3 秒，免得脚印卡着不往前长
    static void Resolve()
    {
        while (pending.Count > 0)
        {
            var (raw, at, near) = pending[0];
            if (NavMesh.SamplePosition(raw, out var hit, near ? SnapNow : SnapLater, NavMesh.AllAreas)) Append(hit.position);
            else if (Time.time - at < PendingFor && (Time.time - at < PendingBackOn || !pending.Exists(p => p.near))) return;
            pending.RemoveAt(0);
        }
    }

    /// 接一个贴好的点：离上一个点不到半米不要；5 米以上从头记；记下它前面是不是断口
    static void Append(Vector3 p)
    {
        var n = points.Count;
        if (n > 0 && (p - points[n - 1]).sqrMagnitude < Spacing * Spacing) return;
        if (n > 0 && (p - points[n - 1]).sqrMagnitude > Jump * Jump) { points.Clear(); hops.Clear(); n = 0; }
        hops.Add(n > 0 && IsHop(points[n - 1], p));
        points.Add(p);
        if (points.Count <= Max) return;
        points.RemoveAt(0);
        hops.RemoveAt(0);
        hops[0] = false;
    }

    /// 断口：从 a 直线走到 b，每 0.25 米看一次 0.45 米内有没有网格，有一处没有就是断口（半空、墙、箱子侧面）；
    /// 膝盖高度中间有东西挡着也是（翻过去的栏杆、矮墙、窗台：网格在它两边退了边，缝不到 0.9 米，光看网格看不出来）。
    /// ⚠️ 不按高差判：从原地图走上山坡的两步，一个贴在原地图边上、一个在补丁上，高差能有半米多，可中间是门、走得过去
    static bool IsHop(Vector3 a, Vector3 b)
    {
        if (Physics.Linecast(a + Vector3.up * 0.4f, b + Vector3.up * 0.4f, TrailNav.Solid, QueryTriggerInteraction.Ignore)) return true;
        var n = Mathf.CeilToInt(Vector3.Distance(a, b) / HopProbe);
        for (var k = 1; k < n; k++)
            if (!NavMesh.SamplePosition(Vector3.Lerp(a, b, (float)k / n), out _, HopReach, NavMesh.AllAreas)) return true;
        return false;
    }

    /// 离 pos 最近的脚印点（下标），JoinWithin 米外没有就 -1；一样近的取新的（掉头走回来时认后来那一段）。
    /// ⚠️ 高差 1.2 米以上的不算：玩家翻上集装箱沿着顶走时队友在旁边地上，认了箱顶的脚印路线就跳过断口、让它往箱子侧面走
    public static int Nearest(Vector3 pos)
    {
        var best = -1;
        var bestD = JoinWithin * JoinWithin;
        for (var i = points.Count - 1; i >= 0; i--)
        {
            if (Mathf.Abs(points[i].y - pos.y) > NearestDy) continue;
            var d = Flat(points[i] - pos).sqrMagnitude;
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    /// 沿脚印从 index 量到玩家现在的位置有多远
    public static float Along(int index, Vector3 player)
    {
        var n = points.Count;
        if (index < 0 || index >= n) return Flat(player - (n > 0 ? points[n - 1] : player)).magnitude;
        var s = 0f;
        for (var i = index; i < n - 1; i++) s += Vector3.Distance(points[i], points[i + 1]);
        return s + Flat(player - points[n - 1]).magnitude;
    }

    /// 沿脚印从玩家往回 back 米的点；遇到掉头（相邻两段差 135° 以上）就停在掉头处，不数到玩家前头去。脚印不够长返回 false
    public static bool Back(Vector3 player, float back, out Vector3 point)
    {
        point = player;
        Vector3? lastDir = null;
        for (var k = points.Count - 1; k >= 0; k--)
        {
            var seg = points[k] - point;
            var len = seg.magnitude;
            if (len > 0.01f && lastDir.HasValue && Vector3.Angle(Flat(seg), lastDir.Value) > 135f) return true;
            if (len > 0.01f && len >= back) { point = Vector3.Lerp(point, points[k], back / len); return true; }
            if (len > 0.01f) lastDir = Flat(seg);
            back -= len;
            point = points[k];
        }
        return false;
    }

    /// 给一只队友的路线：从 from 直线走得过去的最远一个脚印点起（抄近路），沿脚印到玩家，再接上 ahead（可为空）；每个点往右（side 正）/ 左偏 |side| 米，偏不过去就贴着脚印。
    /// 只留起点、终点、拐弯处和每 4 米一个点；离 from 不到 1 米或在它身后的起点丢掉；停在断口前（最后一个点不偏）；接不上脚印返回 null
    public static Vector3[] Route(Vector3 from, Vector3? ahead, float side)
    {
        LastHop = null;
        var start = Shortcut(from);
        if (start < 0) return null;
        var raw = new List<Vector3>();
        for (var i = start; i < points.Count; i++)
        {
            if (i > start && hops[i]) { LastHop = new Hop(points[i - 1], points[i]); break; }
            raw.Add(points[i]);
        }
        if (!LastHop.HasValue && ahead.HasValue && raw.Count > 0 && TrailNav.Straight(raw[raw.Count - 1], ahead.Value)) raw.Add(ahead.Value);
        var route = Thin(Shift(raw, side));
        if (LastHop.HasValue && route.Count > 0) route[route.Count - 1] = LastHop.Value.From;
        while (route.Count > 1 && (Flat(route[0] - from).sqrMagnitude < 1f || Vector3.Dot(Flat(route[1] - route[0]), Flat(route[0] - from)) < 0f))
            route.RemoveAt(0);
        return route.ToArray();
    }

    /// 沿脚印从 from 走到 to（两头都要在脚印 4 米内，往前往后都行），断口前停（LastHop）；没断就最后接上 to。
    /// 网格上算不出路时的兜底（原地图和补出来的地图之间、几块补丁之间连不上）。接不上脚印返回 null
    public static Vector3[] Between(Vector3 from, Vector3 to)
    {
        LastHop = null;
        int i = Nearest(from), j = Nearest(to);
        if (i < 0 || j < 0) return null;
        var step = j >= i ? 1 : -1;
        var raw = new List<Vector3>();
        for (var k = i; ; k += step)
        {
            // 从 k - step 走到 k 跨过的那一段，断口记号在两者中靠后的那个下标上
            if (k != i && hops[Mathf.Max(k, k - step)]) { LastHop = new Hop(points[k - step], points[k]); break; }
            raw.Add(points[k]);
            if (k == j) break;
        }
        if (!LastHop.HasValue) raw.Add(to);
        return Thin(raw).ToArray();
    }

    /// 抄近路：从最新的脚印往回试，第一个直线走得过去的就是起点；一个都不行就从最近的那个脚印点开始；接不上脚印返回 -1
    static int Shortcut(Vector3 from)
    {
        var near = Nearest(from);
        if (near < 0) return -1;
        var last = points.Count - 1;
        var step = Mathf.Max(1, (last - near) / ShortcutTries);
        for (var j = last; j > near; j -= step)
            if (TrailNav.Straight(from, points[j])) return j;   // 补出来的路上也能抄近路
        return near;
    }

    /// 整条路线往一侧平移 side 米（按每一段的走向算左右），记下是不是窄处（一半以上偏不过去）：
    /// 窄处整条贴着脚印走、一个点都不偏，不然路线在脚印和旁边之间折来折去，人左右摆
    static List<Vector3> Shift(List<Vector3> raw, float side)
    {
        var shifted = ShiftEach(raw, side, out var squeezed);
        LastSqueezed = side != 0f && squeezed * 2 > raw.Count;
        return LastSqueezed ? new List<Vector3>(raw) : shifted;
    }

    /// 每个点往一侧偏 side 米，偏不过去（导航网格上被挡）的留在脚印上；squeezed = 偏不过去的点数
    static List<Vector3> ShiftEach(List<Vector3> raw, float side, out int squeezed)
    {
        var outList = new List<Vector3>(raw.Count);
        squeezed = 0;
        for (var i = 0; i < raw.Count; i++)
        {
            var p = raw[i];
            var dir = Flat(i + 1 < raw.Count ? raw[i + 1] - p : i > 0 ? p - raw[i - 1] : Vector3.zero);
            if (side == 0f || dir.sqrMagnitude < 0.0001f) { outList.Add(p); continue; }
            var q = p + Vector3.Cross(Vector3.up, dir.normalized) * side;
            if (TrailNav.Straight(p, q) && NavMesh.SamplePosition(q, out var hit, 0.5f, NavMesh.AllAreas)) outList.Add(hit.position);   // 补出来的路上也偏得出去
            else { outList.Add(p); squeezed++; }
        }
        return outList;
    }

    /// 只留起点、终点、拐弯处（方向变 15° 以上）和每 4 米一个点：点太密的话兵一个点一个点地走，不顺
    static List<Vector3> Thin(List<Vector3> pts)
    {
        var kept = new List<Vector3>();
        if (pts.Count == 0) return kept;
        kept.Add(pts[0]);
        var since = 0f;
        for (var i = 1; i < pts.Count - 1; i++)
        {
            since += Vector3.Distance(pts[i - 1], pts[i]);
            var bend = Vector3.Angle(Flat(pts[i] - kept[kept.Count - 1]), Flat(pts[i + 1] - pts[i]));
            if (bend < KeepAngle && since < KeepEvery) continue;
            kept.Add(pts[i]);
            since = 0f;
        }
        if (pts.Count > 1) kept.Add(pts[pts.Count - 1]);
        return kept;
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);
}
