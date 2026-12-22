using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.AI;

namespace VisitAPI.Client;

/// 同伴带路：剧情刷兵条目写了 `lead`（要写 `as`）的同伴照常归 EscortFollow 管，但沿包里 `routes\` 录好的路线走在玩家前面（RaidCompanion.Lead → SetLead）。
/// `lead` 字段：`route` 路线名；`wait` / `resume` 玩家落后多少米停下等 / 回到多近接着走（默认 15 / 8）；`done` 这些目标都打勾了才出发；`meet: true` 晚到、玩家已走开时先走到玩家身边；
/// `range` 带路时只打多近的敌人（默认 40，打同伴 / 打玩家的不管多远）；`end` 到终点后怎么守（StoryPerch.Spec）；`arrivedVar` 这一局走到终点了没有的档案变量 id（开始带路记 0、到了记 1）。
static partial class EscortFollow
{
    /// 条目的 `lead`（StorySpawns 读；路线点由服务端从包里 routes\ 抄进来）
    internal sealed class LeadSpec
    {
        public string Route;
        public List<Vector3> Points = new();
        /// 这些目标都打勾了才出发
        public readonly List<string> Done = new();
        /// 玩家落后这么远（米）停下等，回到这么近接着走
        public float Wait = 15f, Resume = 8f;
        /// 到终点以后怎么守
        public StoryPerch.Spec End;
        /// 「这一局走到终点了没有」的档案变量 id
        public string ArrivedVar;
        /// 晚到、玩家已走开（done 还没打勾）就先走到玩家身边
        public bool Meet;
        /// 带路时只打这么近（米）的敌人
        public float Range = 40f;
    }

    /// 一只带路的走到哪了
    sealed class LeadState
    {
        public StorySpawns.Entry E;
        public LeadSpec S;
        public bool Started, Waiting, Finished, Ahead;
        /// 会合过了；正在走向玩家；记过「走向玩家」；刚打过（打完那一拍看要不要直接走）
        public bool Met, Meeting, MeetLogged, Fought;
        /// 前面接不上时：Hold = 原地等补好；Chase = 踩玩家脚印追；Detouring = 等满认了绕远（走到 AroundTo 前不再停下等）；Noted = 这一处记过日志。走过 AroundTo 才全清
        public bool Hold, Chase, Detouring, Noted;
        /// 正要绕 / 追过去的那个路线点（缺口后第一个走得上去的点）；-1 = 没有
        public int AroundTo = -1;
        /// 玩家离它 10 米外（回到 7 米内才解除）：步速 / 冲刺据此定，带回差免得在 10 米线上来回跳
        public bool Apart;
        /// lead.done 这一拍查过没有、结果（一拍只查一次）
        public float DoneAskedAt = -1f;
        public bool DoneNow;
        /// 路线上每个点离起点多远（沿路线，平面）
        public float[] Cum;
        /// 下一次看要不要补地图的时刻；原地等补地图累计几秒；玩家沿路线离终点比它远多少米（负 = 在前面；正无穷 = 不在路线 20 米内）
        public float NextPatchAt, Held, Gap;
        /// 走过的最远路线点（只往前）；这一段路给到第几个点；给过几段路
        public int Index, LegEnd, Legs;
        /// 这一段路给出的时刻；下次找「走到第几个点」的时刻；前面一个点都走不上去的起始时刻（0 = 走得上去）；下次判玩家是否在前面的时刻
        public float LegAt = -10f, NextIndexAt, NoWaySince, NextAheadAt;
        /// 走到最后三个点以后：离终点最近到过多少米、最后一次更近的时刻
        public float EndBest = float.MaxValue, EndBestAt;
        /// 连着卡住几次
        public int Stucks;
    }

    /// 一段路长多少米；走到离这段终点这么近（米）就接下一段；最多隔多少秒换一次
    const float LegLength = 35f, LegRenew = 8f, LegEvery = 6f;
    /// 路线点离 AI 地图多远（米）以内算走得上去
    const float LeadOnMesh = 1.5f;
    /// 步速系数：平时（约 2.5 米 / 秒）、玩家落后 10 米时；落后超过 LeadSlowFar 米放慢、回到 LeadSlowBack 米内恢复；玩家在 LeadRunNear 米内冲刺就跟着冲
    const float LeadWalk = 0.85f, LeadSlow = 0.6f, LeadSlowFar = 10f, LeadSlowBack = 7f, LeadRunNear = 6f;
    /// 到终点：离最后一个点多少米；剩下的点都走不上去时等补地图几秒；走到最后三个点以后几秒没再靠近半米就停在那
    const float LeadArrive = 1.5f, LeadNoWayWait = 5f, LeadEndStall = 8f;
    /// 玩家沿路线离终点比它近这么多米才算「在前面」、近不到 AheadKeep 米就不算（回差）
    const float AheadBy = 4f, AheadKeep = 1f;
    /// 算「离终点多远」时只认直线这么近（米）、高差这么小的路线点，免得路线拐回来处隔着坡的玩家被判成在前面
    const float ToEndReach = 20f, ToEndDy = 3f;
    /// 卡住：多少秒没挪窝算一次；连着几次就往前挪
    const float LeadStuckAfter = 3f;
    const int LeadStuckJump = 3;
    /// 走向玩家时停在离玩家多少米
    const float MeetGap = 2.5f;
    /// 找「走到第几个点」往前看多少个点（平时 15、追 / 绕时 70）、离它这么近（米）才算走到；离 AroundTo 在 LegEndNear 米内直接算走到它
    const int IndexWindow = 15, IndexWindowFar = 70;
    const float IndexNear = 8f, LegEndNear = 4f;
    /// 提前补地图：前面这么多个点里不在 AI 地图上的先补
    const int PatchAhead = 20;
    /// 绕远：网格上的路比直线长 DetourRatio 倍再多 DetourExtra 米算绕远；最多原地等补地图 DetourWait 秒，还不行才绕
    const float DetourRatio = 1.6f, DetourExtra = 15f, DetourWait = 20f;

    static readonly NavMeshPath leadPath = new();

    /// RaidCompanion.Lead：这一只（刚交给 EscortFollow 的同伴）按条目的 `lead` 带路。找不到这一只返回 false
    internal static bool SetLead(BotOwner bot, StorySpawns.Entry e)
    {
        if (bot == null || e?.Lead == null) return false;
        foreach (var m in mates)
        {
            if (m.Bot == null || m.Bot.Pointer != bot.Pointer) continue;
            m.Lead = new LeadState { E = e, S = e.Lead, Cum = Cumulative(e.Lead.Points) };
            EscortCombat.Guide(bot, m.Name, e.Lead.Range);
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name} guides the player along route '{e.Lead.Route}' ({e.Lead.Points.Count} points, "
                + $"waits when the player is {e.Lead.Wait:0} m behind, goes on within {e.Lead.Resume:0} m; fights within {e.Lead.Range:0} m"
                + (e.Lead.Meet ? "; walks over to the player first if they have not met)." : ")."));
            StoryEvents.SetVar(e.Lead.ArrivedVar, 0, $"{e.Id}: she has not reached the end of her route this raid");
            return true;
        }
        return false;
    }

    /// 路线上每个点离起点多远（沿路线，平面；纯浮点，不走引擎的向量运算）
    static float[] Cumulative(List<Vector3> pts)
    {
        var cum = new float[pts.Count];
        for (var i = 1; i < pts.Count; i++) cum[i] = cum[i - 1] + FlatDist(pts[i], pts[i - 1]);
        return cum;
    }

    static float FlatDist(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x, dz = a.z - b.z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// 从 p 沿路线到终点还有多远：先直线走到路线上第 k 个点（k 从走到的那个点起），再沿路线走到终点，取最短。
    /// ⚠️ 只认直线 20 米内、高差 3 米内的点（路线拐回来、上坡的地方，身后的人隔着坡直线连到前面的点会被算成在前面）；一个都挨不上 = 正无穷
    static float ToEnd(LeadState L, Vector3 p)
    {
        var pts = L.S.Points;
        var total = L.Cum[pts.Count - 1];
        var best = float.PositiveInfinity;
        for (var k = Math.Max(L.Index, 0); k < pts.Count; k++)
        {
            var q = pts[k];
            if (MathF.Abs(q.y - p.y) > ToEndDy) continue;
            var d = FlatDist(q, p);
            if (d <= ToEndReach) best = MathF.Min(best, total - L.Cum[k] + d);
        }
        return best;
    }

    /// 带路的一拍（Step 里接管、顾自己以后）
    static void LeadStep(Mate m)
    {
        var L = m.Lead;
        if (L.Finished) return;
        if (!L.Started && !LeadReady(m)) { LeadHold(m); return; }
        // 先打，打完接着走；打的这段时间不算「走到终点附近没再靠近」
        if (EscortCombat.Engaged(m.Bot)) { L.Fought = true; Park(m); Crouch(m.Bot); L.EndBestAt = Time.time; return; }
        var far = Far(m.Bot);
        var ahead = PlayerAhead(m);
        if (L.Fought) { L.Fought = false; if (far <= L.S.Wait || L.Gap <= L.S.Wait) L.Waiting = false; }   // 打完玩家在 wait 米内就直接走
        if (!ahead && Behind(m, far)) { LeadWait(m, far); return; }
        if (L.Waiting)
        {
            L.Waiting = L.Apart = false;
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: the player {(ahead ? "went ahead" : "caught up")} ({far:0} m); going on from route point {L.Index + 1}/{L.S.Points.Count}.");
        }
        LeadIndex(m);
        LeadPatch(m);
        if (LeadAtEnd(m, out var why)) { LeadFinish(m, why); return; }
        if (m.Parked) Unpark(m);
        if (PassingDoor(m)) return;
        if (LeadNeedLeg(m)) LeadLeg(m);
        if (L.Hold) { LeadHoldStep(m); return; }   // 前面只有绕远的路，原地等补好（不算卡住）
        if (LeadStuck(m)) return;
        LeadPace(m, far, ahead);
    }

    /// 玩家落后了（和 PlayerAhead 同一把尺子）：沿路线离终点比它远 wait 米（在等时 resume 米）以上、直线也在 resume 米外；不在路线 20 米内也算，直线 resume 米内的永远不算
    static bool Behind(Mate m, float far)
    {
        var L = m.Lead;
        return far > L.S.Resume && L.Gap > (L.Waiting ? L.S.Resume : L.S.Wait);
    }

    /// 玩家在它前面：按「沿路线离终点多远」判，比它近 4 米以上算在前面、近不到 1 米才不算（回差）。0.5 秒算一次（Gap 同时更新）
    static bool PlayerAhead(Mate m)
    {
        var L = m.Lead;
        if (Time.time < L.NextAheadAt) return L.Ahead;
        L.NextAheadAt = Time.time + 0.5f;
        var mine = ToEnd(L, m.Bot.Position);
        if (float.IsPositiveInfinity(mine)) mine = L.Cum[L.S.Points.Count - 1] - L.Cum[L.Index];   // 自己偏出路线 20 米（绕路 / 踩脚印）：按走到的点算
        L.Gap = ToEnd(L, owner.Position) - mine;
        L.Ahead = L.Gap < (L.Ahead ? -AheadKeep : -AheadBy);
        return L.Ahead;
    }

    /// 能不能出发：对话关着、没在和玩家说话、lead.done 都打勾了、玩家在 wait 米内。能就从离它最近的路线点开始
    static bool LeadReady(Mate m)
    {
        var L = m.Lead;
        if (RaidCompanion.DialogOpen() || NpcTalk.IsWith(m.Bot) || Far(m.Bot) > L.S.Wait) return false;
        if (!LeadDone(L)) return false;
        L.Started = true;
        L.Met = true;
        var pts = L.S.Points;
        L.Index = NearestPoint(pts, m.Bot.Position, 0, pts.Count - 1, out var d);
        if (d == float.MaxValue) L.Index = Nearest3D(pts, m.Bot.Position, out d);   // 走到玩家身边会合的，可能和路线差着一层高
        L.LegAt = -10f;
        Plugin.L.LogInfo($"VisitAPI: companion {m.Name} sets off along route '{L.S.Route}' from point {L.Index + 1}/{pts.Count} ({d:0.0} m away).");
        return true;
    }

    /// lead.done 的目标是不是都打勾了。一拍只查一次（查一次要翻玩家的整张任务表）
    static bool LeadDone(LeadState L)
    {
        if (L.DoneAskedAt == Time.time) return L.DoneNow;
        L.DoneAskedAt = Time.time;
        var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        return L.DoneNow = StorySpawns.ObjectivesDone(L.E, L.S.Done, world);
    }

    /// 还没出发：站住、看着玩家。写了 meet 的先看要不要走到玩家身边
    static void LeadHold(Mate m)
    {
        if (m.Lead.S.Meet && LeadMeet(m)) return;
        Park(m);
        LookAtOwner(m);
    }

    /// `lead.meet`：会合的目标还没打勾就走到玩家身边（离他 2.5 米）、站住看着他；对话开着 / 在和玩家说话就站住，会合过了不再走。返回 true = 这一拍归它管
    static bool LeadMeet(Mate m)
    {
        var L = m.Lead;
        if (L.Met || RaidCompanion.DialogOpen() || NpcTalk.IsWith(m.Bot)) return false;
        if (LeadDone(L)) { L.Met = true; return false; }
        var far = Far(m.Bot);
        if (!L.MeetLogged && far > MeetGap + 1f)
        {
            L.MeetLogged = true;
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: the player is {far:0} m away and they have not met yet; she walks over to the player first.");
        }
        var there = Approach(m, MeetSpot(m), far < 8f);
        L.Meeting = !there;
        if (there) LookAtOwner(m);
        return true;
    }

    /// 走向玩家时停在哪：玩家和它之间、离玩家 2.5 米，贴到导航网格上；贴不上用离玩家最近的导航网格点
    static Vector3 MeetSpot(Mate m)
    {
        var p = owner.Position;
        var dir = Flat(m.Bot.Position - p);
        var at = dir.sqrMagnitude > 0.01f ? p + dir.normalized * MeetGap : p;
        if (NavMesh.SamplePosition(at, out var h, 2f, NavMesh.AllAreas)) return h.position;
        return ownerOrigin ?? m.Bot.Position;
    }

    /// 玩家落后了：停下、站直、回头看着玩家（第一次记一条）
    static void LeadWait(Mate m, float far)
    {
        var L = m.Lead;
        if (!L.Waiting)
        {
            L.Waiting = true;
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: the player is {far:0} m behind; waiting at route point {L.Index + 1}/{L.S.Points.Count}.");
        }
        Park(m);
        StandUp(m.Bot);
        LookAtOwner(m);
        L.EndBestAt = Time.time;   // 等人的这段时间不算「走到终点附近没再靠近」
    }

    /// 回头看着玩家（0.5 秒转一次；在打就让瞄准自己转）
    static void LookAtOwner(Mate m)
    {
        if (Time.time < m.NextLook || EscortCombat.Engaged(m.Bot)) return;
        m.NextLook = Time.time + 0.5f;
        m.Bot.Steering.LookToPoint(NpcTalk.Head(owner));
    }

    /// 走到第几个点了（0.25 秒找一次）：往前一个窗口里离它最近、够近的路线点，只往前不往回；往前走了就清卡住次数。
    /// ⚠️ 这个数落后了，下一段路就会从身后的点起（= 往回走）：踩脚印追时玩家抄的近路会偏出路线，所以那时放宽到 20 米
    static void LeadIndex(Mate m)
    {
        var L = m.Lead;
        if (Time.time < L.NextIndexAt) return;
        L.NextIndexAt = Time.time + 0.25f;
        var pts = L.S.Points;
        var at = m.Bot.Position;
        var window = L.Chase || L.Detouring ? IndexWindowFar : IndexWindow;
        var i = NearestPoint(pts, at, L.Index, Mathf.Min(L.Index + window, pts.Count - 1), out var d);
        // 走到了绕向的那个点就直接算到那里（绕过来的路可能偏出路线，按「够近」认不出来）
        var a = L.AroundTo;
        if (a > i && FlatDist(pts[a], at) <= LegEndNear && MathF.Abs(pts[a].y - at.y) <= ToEndDy) { i = a; d = 0f; }
        if (d > (L.Chase ? ToEndReach : IndexNear) || i <= L.Index) return;
        L.Index = i;
        L.Stucks = 0;
        if (a >= 0 && L.Index >= a) ClearDetour(L);   // 绕过去 / 追过去了：这一处的等、追、绕都清掉
    }

    /// 前面那一处「接不上」的记号都清掉（走过缺口了）
    static void ClearDetour(LeadState L)
    {
        L.Hold = L.Chase = L.Detouring = L.Noted = false;
        L.Held = 0f;
        L.AroundTo = -1;
    }

    /// 正要绕 / 追去缺口那头（AroundTo），而且人已经离开缺口起点 8 米外：这时从走到的那个点接旧路 = 往回走
    static bool LeadLeftGap(Mate m)
    {
        var L = m.Lead;
        return L.AroundTo > L.Index && FlatDist(L.S.Points[L.Index], m.Bot.Position) > IndexNear;
    }

    /// 前面约 60 米路线里不在 AI 地图上的，提前现场补进地图（只给同伴走）。1 秒看一次
    static void LeadPatch(Mate m)
    {
        var L = m.Lead;
        if (Time.time < L.NextPatchAt) return;
        L.NextPatchAt = Time.time + 1f;
        TrailNav.EnsureAlong(L.S.Points, L.Index + 1, Mathf.Min(L.Index + PatchAhead, L.S.Points.Count - 1));
    }

    /// 到终点了：走到最后三个点、离最后一个点 1.5 米内；或走到最后三个点后 8 秒没再靠近半米（终点贴不上网格）；
    /// 或剩下的点都走不上去、等补地图 5 秒也没用。后两种停在走得到的最远处
    static bool LeadAtEnd(Mate m, out string why)
    {
        var L = m.Lead;
        var pts = L.S.Points;
        why = null;
        if (L.Index >= pts.Count - 3)
        {
            var d = Flat(pts[pts.Count - 1] - m.Bot.Position).magnitude;
            if (d <= LeadArrive) { why = "reached the last point"; return true; }
            if (d < L.EndBest - 0.5f) { L.EndBest = d; L.EndBestAt = Time.time; }
            else if (Time.time - L.EndBestAt > LeadEndStall) { why = $"could not get closer than {d:0.0} m to the last point"; return true; }
        }
        if (L.NoWaySince <= 0f || Time.time - L.NoWaySince < LeadNoWayWait || Flat(m.Goal - m.Bot.Position).magnitude > LeadArrive * 2f) return false;
        why = "the rest of the route is off the AI ground";
        return true;
    }

    /// 带完了：站住、`arrivedVar` 记 1、记剧情事件 `条目id.arrived`；之后由 HandOff 在 Tick 末尾交给 StoryPerch
    static void LeadFinish(Mate m, string why)
    {
        var L = m.Lead;
        Park(m);
        L.Finished = true;
        Plugin.L.LogInfo($"VisitAPI: companion {m.Name} finished leading along route '{L.S.Route}' ({why}), {Far(m.Bot):0} m from the player.");
        StoryEvents.SetVar(L.S.ArrivedVar, 1, $"{L.E.Id}: she reached the end of her route");
        StoryEvents.Raise(L.E.Id + ".arrived");
    }

    /// 要不要给下一段路：0.5 秒内刚给过不给；原生那条路没了 / 6 秒没换 / 快走到这一段的头（8 米内）就给
    static bool LeadNeedLeg(Mate m)
    {
        var L = m.Lead;
        var since = Time.time - L.LegAt;
        if (since < 0.5f) return false;
        if (!m.Bot.Mover.HasPathAndNoComplete || since > LegEvery) return true;
        return L.LegEnd < L.S.Points.Count - 1 && Flat(m.Goal - m.Bot.Position).magnitude < LegRenew;
    }

    /// 给下一段路：从走到的那个点往前攒够约 35 米的路线点，交给原生 GoToByWay。前面一个点都走不上去就记下来（LeadAtEnd 据此收尾）
    static void LeadLeg(Mate m)
    {
        var L = m.Lead;
        L.LegAt = Time.time;
        // 已经离开缺口起点在绕 / 追：接着去缺口那头，不回头接旧路
        if (LeadLeftGap(m)) { LeadAround(m, L.AroundTo); return; }
        var way = LeadWay(m, out var last);
        if (way.Count > 0)
        {
            L.NoWaySince = 0f;
            L.Hold = L.Chase = false;   // 接上了。等过多久、认没认绕留到走过缺口那头才清：不然同一处缺口又从头等 20 秒
            L.LegEnd = last;
            L.Legs++;
            m.Goal = way[way.Count - 1];
            m.PathOk = Go(m, way.ToArray(), 0.8f, last >= L.S.Points.Count - 1);   // 最后一段快到终点减速
            return;
        }
        // 前面这一段接不上：往后找第一个走得上去的点绕过去
        var next = NextOnMesh(L.S.Points, L.Index + 1);
        if (next >= 0) { LeadAround(m, next); return; }
        // 剩下到终点的点都走不上去：补地图等一会，还不行 LeadAtEnd 就让它停在走得到的最远处
        if (L.NoWaySince <= 0f)
        {
            L.NoWaySince = Time.time;
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: the rest of the route after point {L.Index + 1}/{L.S.Points.Count} is off the AI ground; patching it and waiting {LeadNoWayWait:0} s.");
        }
        m.Goal = m.Bot.Position;
    }

    /// 这一段的拐点（从脚下起，last = 用到第几个路线点）：离 AI 地图 1.5 米外的点跳过（补地图归 LeadPatch），连着 3 个点走不上去就停在它前面（交给 LeadLeg 绕）。
    /// ⚠️ 从走到的那个点的下一个点起（从走到的那个点起的话，绕路时每 6 秒会掉头往回走一次）；只有第一段、离路线还远时才先去最近的那个点，已算到最后一个点、人还没贴上去就再去一次最后一个点
    static List<Vector3> LeadWay(Mate m, out int last)
    {
        var L = m.Lead;
        var pts = L.S.Points;
        var way = new List<Vector3>();
        var from = m.Bot.Position;
        var start = L.Legs == 0 && Flat(pts[L.Index] - from).magnitude >= 2f ? L.Index : L.Index + 1;
        if (start > pts.Count - 1) start = pts.Count - 1;
        var length = 0f;
        var off = 0;
        last = L.Index;
        for (var k = start; k < pts.Count && length < LegLength; k++)
        {
            if (!NavMesh.SamplePosition(pts[k], out var hit, LeadOnMesh, NavMesh.AllAreas))
            {
                if (++off >= 3) break;
                continue;
            }
            off = 0;
            if (!LeadLink(from, hit.position, way)) break;
            length += Flat(hit.position - from).magnitude;
            from = hit.position;
            last = k;
        }
        return way;
    }

    /// 前面接不上、往后第一个走得上去的点是 next：网格上（或经补地图的门拼）去 next 的路不绕远就照它走；绕远 / 算不通时玩家在前面就踩脚印追，不然原地等补好（Hold），等满 20 秒才认了绕（Detouring）。
    /// ⚠️ 算不通也不能交给原生找路：它可能绕回来路，越走离玩家越远
    static void LeadAround(Mate m, int next)
    {
        var L = m.Lead;
        var to = OnMesh(L.S.Points[next], LeadOnMesh);
        var slow = next >= L.S.Points.Count - 1;
        L.NoWaySince = 0f;
        L.LegEnd = L.AroundTo = next;
        L.Hold = false;
        var way = WayTo(m.Bot.Position, to, out var detour);
        if (detour && !L.Detouring)
        {
            if (L.Ahead && Footprints(m)) return;
            L.Chase = false;
            if (L.Held < DetourWait) { LeadHoldStart(m); return; }
            L.Detouring = true;   // 等满 20 秒还是只有绕远的路：认了，绕过去
            Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: waited {DetourWait:0} s for the route ahead; she goes the long way round to route point {next + 1}/{L.S.Points.Count}.");
        }
        if (!detour) L.Chase = false;   // 有不绕远的路：照它走（等过多久、认没认绕留到走过那个点才清）
        m.Goal = to;
        if (way != null && Go(m, way, 1f, slow)) { m.PathOk = true; return; }
        Path(m, to, 1f, false, slow);
    }

    /// 从 from 到 to 的路：网格上整条算得通用它，不然（这一局补过地图）经补地图的门拼。
    /// detour = 有路但比直线长 1.6 倍再多 15 米、或者都算不通。返回拐点（算不通是 null）
    static Vector3[] WayTo(Vector3 from, Vector3 to, out bool detour)
    {
        var way = NavMesh.CalculatePath(from, to, NavMesh.AllAreas, leadPath) && leadPath.status == NavMeshPathStatus.PathComplete ? PathCorners(leadPath) : null;
        if (way == null && TrailNav.Active) way = TrailNav.Way(from, to);
        detour = way == null || way.Length == 0 || TooLong(from, to, way);
        return way != null && way.Length > 0 ? way : null;
    }

    /// 网格路的拐点（普通数组）；只有一个点的不算路
    static Vector3[] PathCorners(NavMeshPath path)
    {
        var arr = TrailNav.CornersOf(path);
        return arr.Length > 1 ? arr : null;
    }

    /// 这条路（从 from 起）比 from 到 to 的直线长 1.6 倍再多 15 米 = 绕远
    static bool TooLong(Vector3 from, Vector3 to, Vector3[] way)
    {
        var length = Vector3.Distance(from, way[0]) + Length(way);
        return length > Vector3.Distance(from, to) * DetourRatio + DetourExtra;
    }

    /// 玩家在前面、前面的路线又只有绕远的路：踩着玩家的脚印走到他那里（EscortTrail.Between）。走了返回 true。
    /// ⚠️ 不用 Stitch：它先拿整张网格算路，算出来的正是那条绕回去的路；脚印也绕远、或停在断口前（带路不处理跳下 / 翻上去的断口）都不算
    static bool Footprints(Mate m)
    {
        var L = m.Lead;
        var at = m.Bot.Position;
        var way = EscortTrail.Between(at, owner.Position);
        if (way == null || way.Length == 0 || EscortTrail.LastHop.HasValue || TooLong(at, owner.Position, way) || !Go(m, way, 1.5f, false)) return false;
        m.Goal = owner.Position;
        m.PathOk = true;
        L.Hold = false;
        if (!L.Chase) LeadDetourNote(m, "follows the player's footprints instead");
        L.Chase = true;
        return true;
    }

    /// 原地等前面补好：停步、收冲刺（每一拍的站直 / 看玩家 / 计时在 LeadHoldStep）
    static void LeadHoldStart(Mate m)
    {
        var L = m.Lead;
        if (!L.Hold) LeadDetourNote(m, "waits for the route ahead to be patched");
        L.Hold = true;
        m.Bot.StopMove();
        Sprint(m, false);
        m.Goal = m.Bot.Position;
    }

    /// 原地等的每一拍：只累计真在等的时间（每拍按 0.1 秒和这一帧的真实时长取大的：帧率低于 10 时一拍不止 0.1 秒）；站直（打完架蹲着进来的别一直蹲着）、看着玩家。
    /// ⚠️ 要刷新 MovedAt：这段时间不能算卡住，否则几秒后就被趁玩家不看传过缺口
    static void LeadHoldStep(Mate m)
    {
        var L = m.Lead;
        L.Held += Mathf.Max(TickEvery, Time.deltaTime);
        m.MovedAt = Time.time;
        L.EndBestAt = Time.time;   // 等的这段时间不算「走到终点附近没再靠近」
        StandUp(m.Bot);
        LookAtOwner(m);
    }

    /// 前面只有绕远的路：这一处第一次记一条（它怎么办）
    static void LeadDetourNote(Mate m, string what)
    {
        var L = m.Lead;
        if (L.Noted) return;
        L.Noted = true;
        Plugin.L.LogInfo($"VisitAPI: companion {m.Name}: the route after point {L.Index + 1}/{L.S.Points.Count} only connects by a long way round; she {what}.");
    }

    /// 路线上从 from 起第一个走得上去（1.5 米内有 AI 地图）的点；没有返回 -1
    static int NextOnMesh(List<Vector3> pts, int from)
    {
        for (var k = Mathf.Max(from, 0); k < pts.Count; k++)
            if (NavMesh.SamplePosition(pts[k], out _, LeadOnMesh, NavMesh.AllAreas)) return k;
        return -1;
    }

    /// 从 from 到 to 接进 way：直线走得过去就直接接（补出来的路上也认）；不然导航网格整条算得通就接拐点；再不然经补地图的门拼。都不行返回 false。
    /// ⚠️ 网格路 / 拼出来的路比直线长 1.6 倍再多 15 米（隔着栏杆、坎、网格洞，或缺口还没补好）也当接不上，不然这一段就是那条绕回头的路；交给 LeadAround 等 / 追
    static bool LeadLink(Vector3 from, Vector3 to, List<Vector3> way)
    {
        if (TrailNav.Straight(from, to)) { way.Add(to); return true; }
        if (NavMesh.CalculatePath(from, to, NavMesh.AllAreas, leadPath) && leadPath.status == NavMeshPathStatus.PathComplete)
        {
            var c = PathCorners(leadPath);
            if (c == null || TooLong(from, to, c)) return false;
            for (var i = 1; i < c.Length; i++) way.Add(c[i]);
            return true;
        }
        var patched = TrailNav.Active ? TrailNav.Way(from, to) : null;
        if (patched == null || patched.Length == 0 || TooLong(from, to, patched)) return false;
        for (var i = (patched[0] - from).sqrMagnitude < 0.09f ? 1 : 0; i < patched.Length; i++) way.Add(patched[i]);
        return true;
    }

    /// 卡住：3 秒没挪窝先重给一段；连着 3 次还不动、玩家没看着它也没在打，就往前挪到路线上 2～8 个点外第一个能站的点（MoveTo 会对齐原生 Mover）；返回 true = 这一拍挪过了
    static bool LeadStuck(Mate m)
    {
        if (Time.time - m.MovedAt <= LeadStuckAfter) return false;
        var L = m.Lead;
        m.MovedAt = Time.time;
        if (++L.Stucks < LeadStuckJump) { L.LegAt = -10f; return false; }
        if (InSight(m.Bot) || EscortCombat.Engaged(m.Bot)) return false;
        var pts = L.S.Points;
        for (var k = L.Index + 2; k <= Mathf.Min(L.Index + 8, pts.Count - 1); k++)
        {
            if (!NavMesh.SamplePosition(pts[k], out var hit, 1f, NavMesh.AllAreas)) continue;
            MoveTo(m, hit.position, $"was stuck while leading at route point {L.Index + 1}/{pts.Count}; moved ahead to point {k + 1}, out of the player's sight");
            L.Index = k;
            L.Stucks = 0;
            L.LegAt = -10f;
            ClearDetour(L);   // 挪过去了：之前那一处的等、追、绕不带到下一处
            return true;
        }
        return false;
    }

    /// 步速：站直；玩家在前面且隔 10 米外就冲刺赶上，玩家在身后 6 米内冲刺就跟着冲；不然走路（玩家在后面隔 10 米外放慢）；打药换弹时 0.7。
    /// ⚠️ 「10 米外」带回差（出 10 米算、回到 7 米内才不算）：不然玩家跟在 10 米上下时速度 / 冲刺每拍翻一次，一顿一顿
    static void LeadPace(Mate m, float far, bool ahead)
    {
        var L = m.Lead;
        var bot = m.Bot;
        var busy = Busy(bot);
        StandUp(bot);
        if (far > LeadSlowFar) L.Apart = true;
        else if (far < LeadSlowBack) L.Apart = false;
        var run = ahead ? L.Apart : far < LeadRunNear && OwnerSprinting;
        Sprint(m, !busy && !m.DoorBlocksRun && run);
        if (!m.SprintWant) FaceWay(m, m.Goal);
        Speed(m, m.SprintWant ? 1f : busy ? 0.7f : !ahead && L.Apart ? LeadSlow : LeadWalk, true);
    }

    /// Tick 末尾：带路走到终点的从队友名单里拿出来（大脑继续摘着），交给 StoryPerch.Take 照 `lead.end` 就地守着；返回 true = 拿出来了。
    /// ⚠️ 交接出错也拿出来、大脑装回去交给原生：不能同时留在队友名单和趴点里，两边一起推
    static bool HandOff(Mate m)
    {
        if (m.Lead == null || !m.Lead.Finished) return false;
        try
        {
            EscortCombat.Arm(m.Bot, m.Name, "her route is done");   // 收手；StoryPerch 按「只还手」重新管
            Sprint(m, false);
            StoryPerch.Take(m.Lead.E, m.Lead.S.End, m.Bot, m.Agent, m.Controller);
        }
        catch (System.Exception e)
        {
            Warn("handoff", $"companion {m.Name} finished her route but could not be set to hold her spot; she uses her own AI: {e.GetBaseException().Message}");
            Release(m);
        }
        return true;
    }

    /// 剧情里这一只要离开地图了（StoryLeave）：收手、收冲刺、大脑装回去、从队友名单里拿掉。
    /// 在 RaidWatcher 的拍子里调，不在 EscortFollow.Tick 的循环里，可以直接删。不在名单里的不管
    internal static void Forget(BotOwner bot)
    {
        var m = mates.Find(x => x.Bot != null && bot != null && x.Bot.Pointer == bot.Pointer);
        if (m == null) return;
        EscortCombat.Arm(m.Bot, m.Name, "leaving the map");
        Release(m);
        mates.Remove(m);
    }

    /// 10 秒状态行：带路的在干什么
    static string LeadDoing(Mate m)
    {
        var L = m.Lead;
        var n = L.S.Points.Count;
        if (!L.Started) return L.Meeting && !L.Met ? "walking over to meet the player" : "waiting to set off";
        if (L.Finished) return "at the end of her route";
        if (L.Waiting) return $"waiting for the player at point {L.Index + 1}/{n}";
        var extra = L.Detouring ? ", going the long way round" : L.Chase ? ", on the player's footprints" : L.Hold ? $", waiting {L.Held:0} s for the route ahead" : "";
        return $"leading, point {L.Index + 1}/{n}" + (L.Ahead ? ", the player is ahead" : "") + extra;
    }

    /// 整条路线里离 p 最近的点（按立体距离，不挑高差）；返回下标，d = 多远。出发时 NearestPoint 一个都挑不上才用
    static int Nearest3D(List<Vector3> pts, Vector3 p, out float d)
    {
        var best = 0;
        d = float.MaxValue;
        for (var i = 0; i < pts.Count; i++)
        {
            var dd = Vector3.Distance(pts[i], p);
            if (dd < d) { d = dd; best = i; }
        }
        return best;
    }

    /// 路线点 from～to（含）里离 p 最近的（平面距离，高差 3 米外的不要）；返回下标，d = 多远
    static int NearestPoint(List<Vector3> pts, Vector3 p, int from, int to, out float d)
    {
        var best = from;
        d = float.MaxValue;
        for (var i = Mathf.Max(from, 0); i <= to && i < pts.Count; i++)
        {
            if (Mathf.Abs(pts[i].y - p.y) > 3f) continue;
            var dd = Flat(pts[i] - p).magnitude;
            if (dd < d) { d = dd; best = i; }
        }
        return best;
    }
}
