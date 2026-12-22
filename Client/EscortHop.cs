using System;
using System.Collections.Generic;
using EFT;
using EFT.Vaulting;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AI;

namespace VisitAPI.Client;

/// 同伴过玩家跳下 / 翻过去的断口（EscortTrail.Hop）时用原生动作：跳 = 朝落脚点每帧 Player.Move、跳过原生贴网格让它自己掉下去；翻 / 爬 = 建翻越组件、面朝障碍慢走、原生说能翻就做；做完重新贴网格。
/// EscortFollow 每拍用 Take 问结果，动作期间不管它（不交给原生、不兜底传送）；没成就改走绕路 / 玩家看不见时挪过去。
/// ⚠️ 翻越组件必须 InitVaultingComponent(false) 才会建（参数意思是「AI 控制就不建」，传 true 什么都不建）；离障碍约 0.5 米内 GetVaultingStrategy 才给出能翻，所以往障碍走要慢。
static class EscortHop
{
    public enum State { None, Running, Done, Failed }

    sealed class Act
    {
        public BotOwner Bot;
        public IntPtr Key;
        public bool Vault;
        public Vector3 Dir;
        public float Until, StartY;
        /// 跳：已经掉下去了（离地、比起跳低）；翻：已经发了翻的动作、已经看见在翻
        public bool Left, Started, Seen;
        public State Result = State.Running;
        public string What;
    }

    /// 跳下去最多 / 最少多高（米）；前后两个脚印水平最远隔多少（米）
    const float DropMax = 4f, DropMin = 0.3f, DropReach = 6f;
    /// 跳：往前走多久还没掉下去算没成；掉下去以后多久还没落地也收
    const float DropWalk = 2.5f, DropFall = 3f;
    /// 翻：往障碍走多久还量不出能翻算没成；翻的动作最多给多久
    const float VaultApproach = 3f, VaultFor = 4f;
    /// 翻：原生过了 VaultFor 还一直报「在翻」，再等这么多秒就算没成（别卡死在翻越里）
    const float VaultOverrun = 2f;
    /// 翻：往障碍走的速度档（约 1.2 米/秒）
    const float VaultSpeed = 0.4f;

    static readonly Dictionary<IntPtr, Act> acts = new();
    static readonly HashSet<IntPtr> skip = new();
    /// 趴在高处的同伴（StoryPerch）：一直跳过原生贴网格（那里没有网格）。记 BotMover 指针，前缀直接比，免得每帧给每个兵取一次 _owner；
    /// 和跳 / 翻分开记，Clear 不清它。
    static readonly HashSet<IntPtr> held = new();
    static bool patched;

    /// 给 BotMover.NavMeshLinker（原生贴回网格）挂前缀。
    public static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(BotMover), nameof(BotMover.NavMeshLinker)), prefix: new HarmonyMethod(typeof(EscortHop), nameof(LinkerPrefix)));
            patched = true;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: AI teammates: could not hook the bots' nav-mesh snap; they cross the player's jumps and railings the old way "
                + "(moved over when out of the player's sight): " + e.GetBaseException().Message);
        }
    }

    /// 正在跳 / 翻的和趴着的那几只跳过原生贴网格。每帧每个兵都过这里，两张表都空着就直接放行。
    static bool LinkerPrefix(BotMover __instance)
    {
        if (skip.Count == 0 && held.Count == 0) return true;
        try
        {
            if (held.Count > 0 && __instance != null && held.Contains(__instance.Pointer)) return false;
            if (skip.Count == 0) return true;
            var p = __instance?._owner?.GetPlayer;
            return p == null || !skip.Contains(p.Pointer);
        }
        catch { return true; }
    }

    /// 趴在没有导航网格的高处：一直跳过原生贴网格。起身跟玩家走之前要 Unhold（跟随靠原生走路，走路靠贴网格落实）。
    public static void Hold(BotOwner bot)
    {
        var m = bot?.Mover;
        if (m != null) held.Add(m.Pointer);
    }

    public static void Unhold(BotOwner bot)
    {
        var m = bot?.Mover;
        if (m != null) held.Remove(m.Pointer);
    }

    /// 出图时清掉趴着的记录（StoryPerch.Clear 调）。
    public static void ClearHeld() => held.Clear();

    public static void Clear()
    {
        acts.Clear();
        skip.Clear();
    }

    /// 断口能用原生动作过就开始（返回 true）：往下、落脚点不远、中间没有沟、膝盖高度没东西挡 = 跳；别的 = 翻（要建得出翻越组件）。
    /// 方向从同伴现在站的地方朝落脚点（它停在断口跟前 2 米内，不一定正好站在最后那个脚印上）。
    public static bool Start(BotOwner bot, EscortTrail.Hop h)
    {
        var p = bot?.GetPlayer;
        if (!patched || p == null) return false;
        var dir = Flat(h.To - bot.Position);
        if (dir.sqrMagnitude < 0.01f) dir = Flat(h.To - h.From);
        if (dir.sqrMagnitude < 0.01f) return false;
        // 起跳点膝盖高度水平看过去有东西挡着（栏杆、矮墙）= 翻；⚠️ 不能改成连到落脚点的斜线，从高处往下跳时斜线会穿过边沿
        var knee = h.From + Vector3.up * 0.4f;
        var blocked = Physics.Linecast(knee, new Vector3(h.To.x, knee.y, h.To.z), TrailNav.Solid, QueryTriggerInteraction.Ignore);
        var drop = h.Rise <= -DropMin && !blocked;
        if (drop ? !CanDrop(h) : !EnsureVault(p)) return false;
        bot.StopMove();
        var a = new Act
        {
            Bot = bot, Key = p.Pointer, Vault = !drop, Dir = dir.normalized, StartY = bot.Position.y,
            Until = Time.time + (drop ? DropWalk : VaultApproach),
            What = drop ? $"jumped down {-h.Rise:0.0} m where the player did" : $"climbed over where the player did ({h.Rise:+0.0;-0.0} m)"
        };
        acts[a.Key] = a;
        skip.Add(a.Key);
        Face(bot, a.Dir);
        return true;
    }

    /// 能直接跳：往下不超过 DropMax、前后脚印水平不超过 DropReach；断口中间几处往下看，碰到的地面不能比落脚点低 0.5 米以上（那是沟 / 空当），也不能碰不到地。
    static bool CanDrop(EscortTrail.Hop h)
    {
        if (h.Rise < -DropMax || Flat(h.To - h.From).magnitude > DropReach) return false;
        foreach (var t in new[] { 0.3f, 0.5f, 0.7f, 0.9f })
        {
            var mid = Vector3.Lerp(h.From, h.To, t);
            var top = new Vector3(mid.x, h.From.y + 0.5f, mid.z);
            if (!Physics.Raycast(top, Vector3.down, out var hit, h.From.y - h.To.y + 2f, TrailNav.Solid, QueryTriggerInteraction.Ignore)) return false;
            if (hit.point.y < h.To.y - 0.5f) return false;
        }
        return true;
    }

    /// 翻越组件：没有就建一个（同玩家那一套）；建不出来 / 出错返回 false。
    static bool EnsureVault(Player p)
    {
        try
        {
            if (p.VaultingComponent == null) p.InitVaultingComponent(false);
            return Component(p) != null;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: AI teammates: could not give a teammate the game's vaulting; it crosses railings the old way: " + e.GetBaseException().Message);
            return false;
        }
    }

    static VaultingComponent Component(Player p) => (p.VaultingComponent as Il2CppSystem.Object)?.Cast<VaultingComponent>();

    /// 每帧调（EscortFollow.Tick 最前面）：推进每个在做的动作。
    public static void Frame()
    {
        if (acts.Count == 0) return;
        foreach (var a in new List<Act>(acts.Values))
        {
            if (a.Result != State.Running) continue;
            try
            {
                var p = a.Bot?.GetPlayer;
                if (p == null || p.HealthController == null || !p.HealthController.IsAlive) { Finish(a, State.Failed, "it died"); continue; }
                if (a.Vault) DriveVault(a, p);
                else DriveDrop(a, p);
            }
            catch (Exception e) { Finish(a, State.Failed, "the native move failed: " + e.GetBaseException().Message); }
        }
    }

    /// 跳：一直往前走，比起跳点低 0.2 米以上又离了地算掉下去了，之后一落地算成；走了 DropWalk 秒还没掉下去（被坎沿挡住）算没成。
    static void DriveDrop(Act a, Player p)
    {
        var grounded = p.MovementContext.IsGrounded;
        if (!a.Left)
        {
            if (!grounded && a.Bot.Position.y < a.StartY - 0.2f) { a.Left = true; a.Until = Time.time + DropFall; }
            else if (Time.time > a.Until) { Finish(a, State.Failed, "walked to the edge but did not drop"); return; }
        }
        else if (grounded) { Finish(a, State.Done, null); return; }
        else if (Time.time > a.Until) { Finish(a, State.Failed, "still falling after 3 s"); return; }
        Push(a, p, 1f);
    }

    /// 翻：没发动作前面朝障碍慢走、每帧量一次，原生说能翻 / 爬就停下来做；发了以后等看见在翻，翻完（不在翻、脚着地）算成。
    /// 走了 VaultApproach 秒量不出能翻、发了 1 秒还没翻起来、或一直在翻超时，算没成。
    static void DriveVault(Act a, Player p)
    {
        var vc = Component(p);
        if (vc == null) { Finish(a, State.Failed, "no vaulting component"); return; }
        if (a.Started)
        {
            if (vc.IsVaulting())
            {
                a.Seen = true;
                if (Time.time > a.Until + VaultOverrun) Finish(a, State.Failed, $"the vault did not end within {VaultFor + VaultOverrun:0} s");
                return;
            }
            if (a.Seen && p.MovementContext.IsGrounded) Finish(a, State.Done, null);
            else if (Time.time > a.Until || !a.Seen && Time.time > a.Until - VaultFor + 1f) Finish(a, a.Seen ? State.Done : State.Failed, a.Seen ? null : "the vault did not start");
            return;
        }
        Face(a.Bot, a.Dir);
        vc.Tick();
        var s = vc.GetVaultingStrategy();
        if (s != EVaultingStrategy.None)
        {
            p.Move(Vector2.zero);
            vc.DoVaultingByStrategy(s);
            a.Started = true;
            a.Until = Time.time + VaultFor;
            if (s == EVaultingStrategy.Climb) a.What = a.What.Replace("climbed over", "climbed up");
            return;
        }
        if (Time.time > a.Until) { Finish(a, State.Failed, "the game allows no vault or climb here"); return; }
        Push(a, p, VaultSpeed);
    }

    /// 往 Dir 走一帧（速度档对不上先调）。
    static void Push(Act a, Player p, float speed)
    {
        Face(a.Bot, a.Dir);
        if (Mathf.Abs(p.Speed - speed) > 0.01f) p.ChangeSpeed(speed - p.Speed);
        p.Move(new Vector2(0f, 1f));
    }

    static void Face(BotOwner bot, Vector3 dir)
    {
        bot.Steering.LookToDirection(dir);
        bot.GetPlayer.CharacterController.SetSteerDirection(dir);
    }

    /// 收尾：停步、不再跳过贴网格、在脚下重新贴网格（2 米内有网格就贴上去，不传送）。
    static void Finish(Act a, State result, string why)
    {
        a.Result = result;
        if (why != null) a.What = why;
        skip.Remove(a.Key);
        try { a.Bot.GetPlayer?.Move(Vector2.zero); }
        catch { }
        var err = Relink(a.Bot);
        if (err != null) a.What += $" (re-linking it to the AI map failed: {err})";
    }

    /// 停步，把原生 Mover 对齐到脚下 2 米内的网格点（没有就对齐到脚下）；出错返回错误信息。
    static string Relink(BotOwner bot)
    {
        Vector3 at;
        try
        {
            at = bot.Position;
            if (NavMesh.SamplePosition(at, out var h, 2f, NavMesh.AllAreas)) at = h.position;
            bot.StopMove();
        }
        catch (Exception e) { return e.GetBaseException().Message; }
        return TrailNav.Resync(bot, at);
    }

    /// EscortFollow 每拍问一次：Running = 还在做（这一拍别管它）；Done / Failed = 刚做完（问过就忘掉）；None = 没在做。what = 做了什么 / 为什么没成。
    public static State Take(BotOwner bot, out string what)
    {
        what = null;
        IntPtr key;
        try { key = bot?.GetPlayer?.Pointer ?? IntPtr.Zero; }
        catch { return State.None; }
        if (key == IntPtr.Zero || !acts.TryGetValue(key, out var a)) return State.None;
        what = a.What;
        if (a.Result != State.Running) acts.Remove(key);
        return a.Result;
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);
}
