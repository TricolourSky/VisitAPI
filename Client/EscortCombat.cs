using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using HarmonyLib;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Alive：兵活着没

namespace VisitAPI.Client;

/// 同伴边跟边打：EscortFollow 手里的每一只由这里每帧照原生 attackMoving 节点替它瞄准开枪（打谁 = 原生自己挑的 Memory.GoalEnemy），另管挨打找掩体、共享玩家视野。
/// ⚠️ 大脑一直摘着（看见敌人 / 挨打也不交给原生：装回大脑它就停下不跟玩家）；瞄准进度每次只加一帧，必须每帧推（SetTarget → NodeUpdate → 瞄好了 ShootData.Shoot）。
/// ⚠️ 在打时（Engaged）EscortFollow 不冲刺（原生一冲刺就丢瞄准、开不了枪）、不给朝向（瞄准自己转身）、速度最多 0.7 档、断口等打完再过。
static class EscortCombat
{
    /// 掩体：不躲 / 往挑好的掩体点走 / 附近没有，原地蹲下
    public enum CoverPlan { None, Go, Here }

    sealed class Gun
    {
        public BotOwner Bot;
        /// 这个人（Player）的原生指针：开枪钩子靠它认出是它开的枪
        public IntPtr Shooter;
        public string Name;
        /// 这一拍归插件打（EscortFollow 每 0.1 秒说一次，见 Arm）
        public bool Armed;
        /// 原生的几样东西（兵活着时不变）：每帧都要用，存下来免得每次现取一个包装对象
        public BotMemory Mem;
        public AimingManager Aimer;
        public ShootData Trig;
        public BotWeaponManager Weapons;
        public BotEnemiesController Enemies;
        public PlayerBones Bones;
        public BotTalk Talk;
        /// 近于这个距离（米）打身体中心，远了打原生挑的部位（Aiming.DIST_TO_SHOOT_TO_CENTER）
        public float CenterDist;
        /// 在打谁（null = 没在打）、瞄哪、中间隔着什么；HoldUntil = 看不见 / 打不着以后接着瞄到什么时候；SeenAt = 最后一次看得见能打的时刻
        public EnemyInfo Target;
        public string TargetName;
        public Vector3 Point;
        public ELookObstacleType Obstacle;
        public float HoldUntil, SeenAt = -100f, NextReload, NextCheck, NextShout;
        /// 这一帧推的时候出错了：先歇到这个时刻（别每帧抛一次异常）
        public float ErrorUntil;
        /// Firing = 按过扳机还没松；Blocked = 现在枪线上有自己人；Shots = 对这个目标开了几枪（开枪钩子数的）；Held = 因为自己人在枪线上忍住了几回
        public bool Firing, Blocked;
        public int Shots, Held;
        /// 共享视野：最后一次告诉它的是谁、什么时候（同一个人 0.5 秒最多一次）
        public IntPtr ToldPtr;
        public float ToldAt = -100f;
        /// 掩体：怎么躲、哪个点（原生掩体点的 id，-1 = 没有）、在哪、下一次重挑的时刻；这一局走不过去的点
        public CoverPlan Plan;
        public int CoverId = -1;
        public Vector3 CoverAt;
        public float NextPick;
        public readonly HashSet<int> BadCovers = new();
        /// 趴在高处的（StoryPerch）：射程按自己的、Spare 里的兵种不打、不听玩家指的目标（它还不是同伴）
        public bool Perched;
        public float Range = EscortCombat.Range;
        public HashSet<string> Spare;
        /// 带路的同伴（Guide）：只打 Range 米内的；Hostile = 朝它 / 朝玩家开过枪的人（档案 id → 最后一次的时刻），这些不管多远都还手
        public bool Guiding;
        public Dictionary<string, float> Hostile;
        /// 周围安全了换回主武器（BackToMain）：上一次切回去的时刻、切回去后没再打过就又被切走的次数、这一局不再切了
        public float MainAt = -100f;
        public int MainTries;
        public bool MainGaveUp;
    }

    /// 默认开打距离（米）
    const float Range = 120f;
    /// 看不见 / 打不着以后接着瞄多久（不扣扳机）；没子弹了多久试一次换弹；多久查一次手上的目标还在不在
    const float Hold = 1.5f, ReloadEvery = 0.5f, CheckEvery = 0.1f;
    /// 共享视野：准星线 3° 内（近处放宽到离准星线 0.8 米内）、300 米内；同一个人 0.5 秒最多报一次；右键瞄着时 0.2 秒看一次；玩家开枪 0.1 秒最多看一次
    const float ShareCone = 3f, ShareNear = 0.8f, ShareMax = 300f, ShareEvery = 0.5f, AimCheckEvery = 0.2f, ShotCheckEvery = 0.1f;
    /// 掩体：玩家这么近（米）以内的掩体点（太贴着玩家的不要）；玩家离掩体点这么远（米）、或这么多秒没挨打也没看见敌人就不躲了；
    /// 还在挨打时多久（秒）重挑一次；掩体点离敌人至少多远（原生 CanIHideFromPos 的距离平方，25 = 5 米）；最后打中它的人当时站的地方多久（秒）内算数
    const float CoverRadius = 10f, CoverNotOnPlayer = 1.5f, CoverLeave = 12f, CoverCalm = 6f, RepickEvery = 3f, CoverMinSqrToEnemy = 25f, HitWindow = 3f;
    /// 切回主武器后没再打过就又被原生切走这么多次（主武器子弹真打光了）就这一局不再切
    const int MainTriesMax = 3;
    /// 带路的同伴：朝它 / 玩家开过枪的人这么多秒内都算「在打我们」
    const float HostileFor = 20f;

    static readonly Dictionary<IntPtr, Gun> guns = new();
    static float nextAimCheck, nextShotCheck;

    /// 挂开枪钩子（FirearmController.InitiateShot 后缀）。
    public static void Apply(Harmony harmony)
    {
        try
        {
            var m = AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.InitiateShot));
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(EscortCombat), nameof(ShotPostfix)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: AI teammates: could not hook gunshots; they will not turn to what the player shoots at "
                + "(what the player aims at still counts): " + e.GetBaseException().Message);
        }
    }

    /// 出图 / 进新的一局 / 玩家倒了时由 EscortFollow.Clear 调。⚠️ release = false：战局在收尾、兵正被原生销毁，不能再碰兵。
    public static void Clear(bool release)
    {
        if (release)
            foreach (var g in guns.Values)
                if (g.Target != null && Alive(g.Bot)) Stop(g, "the teammates were let go");
        guns.Clear();
        nextAimCheck = nextShotCheck = 0f;
    }

    // ───────────────────────── EscortFollow 问的 ─────────────────────────

    /// EscortFollow 每拍（0.1 秒）说一次这只归不归插件打：why = null 归（Frame 每帧替它瞄准开枪），否则是不归的原因；刚变成不归就收手、不躲了
    public static void Arm(BotOwner bot, string name, string why)
    {
        if (bot == null) return;
        if (!guns.TryGetValue(bot.Pointer, out var g))
        {
            if (why != null) return;
            g = new Gun { Bot = bot, Name = name };
            guns[bot.Pointer] = g;
        }
        var on = why == null;
        if (g.Armed == on) return;
        g.Armed = on;
        if (on) { Cache(g); return; }
        Stop(g, why);
        LeaveCover(g, why);
    }

    /// 存下原生的几样东西（每次重新归插件打时都取一遍；取不到的话那一帧推时出错，歇 1 秒再来）。
    static void Cache(Gun g)
    {
        try
        {
            var bot = g.Bot;
            var p = bot.GetPlayer;
            g.Shooter = p?.Pointer ?? IntPtr.Zero;
            g.Bones = p?.PlayerBones;
            g.Mem = bot.Memory;
            g.Aimer = bot.AimingManager;
            g.Trig = bot.ShootData;
            g.Weapons = bot.WeaponManager;
            g.Enemies = bot.EnemiesController;
            g.Talk = bot.BotTalk;
            g.CenterDist = bot.Settings.FileSettings.Aiming.DIST_TO_SHOOT_TO_CENTER;
        }
        catch (Exception e) { Warn("cache", $"AI teammate {g.Name}: could not read its aiming / shooting parts: " + Msg(e)); }
    }

    /// 趴在高处的同伴（StoryPerch）：按自己的射程打、spare 里的兵种不打、玩家指的目标不告诉它。
    /// 每次要归插件打之前调（幂等）：EscortFollow 清场会清掉这份记录，再调一次就补回来。
    public static void Perch(BotOwner bot, string name, float range, IEnumerable<string> spare)
    {
        if (bot == null) return;
        if (guns.TryGetValue(bot.Pointer, out var g) && g.Perched) return;   // 每帧都会调，设过就不再建表
        if (g == null) guns[bot.Pointer] = g = new Gun { Bot = bot, Name = name };
        g.Perched = true;
        g.Guiding = false;   // 带路走到终点交过来的：按趴点的规矩（只还手、自己的射程）
        g.Range = range;
        g.Spare = spare == null ? null : new HashSet<string>(spare, StringComparer.OrdinalIgnoreCase);
    }

    /// 带路的同伴（EscortLead.SetLead）：只打 range 米内的；朝它 / 朝玩家开过枪的人（MarkHostile）不管多远都还手。走到终点交给趴点后回到 Perch 的规矩。
    public static void Guide(BotOwner bot, string name, float range)
    {
        if (bot == null) return;
        if (!guns.TryGetValue(bot.Pointer, out var g)) guns[bot.Pointer] = g = new Gun { Bot = bot, Name = name };
        g.Guiding = true;
        g.Range = range;
        g.Hostile ??= new Dictionary<string, float>(StringComparer.Ordinal);
    }

    /// 趴着的同伴起身跟玩家走了（或死了）：收手、整份记录拿掉（之后 EscortFollow 按普通同伴重新建，射程 / 不打谁回到默认）。
    public static void Unperch(BotOwner bot)
    {
        if (bot == null || !guns.TryGetValue(bot.Pointer, out var g)) return;
        if (g.Target != null && Alive(bot)) Stop(g, "she gets up to follow the player");
        guns.Remove(bot.Pointer);
    }

    /// 周围安全（Quiet）了换回主武器（返回 true = 这一拍发了切枪）；切回去后没再打过又被切走连着 3 次，这一局不再切。
    /// ⚠️ 原生打空又有敌人时切副武器（TryReload → TrySwitchToLauncherOrChangeWeapon），要忘掉敌人或 30 秒没见着才自己切回来（Selector.ManualUpdate），太慢，所以由这里切；
    /// 主武器到手上以后由 EscortFollow.TopUp 补弹
    public static bool BackToMain(BotOwner bot)
    {
        if (bot == null || !guns.TryGetValue(bot.Pointer, out var g) || g.MainGaveUp || !Quiet(g)) return false;
        var wm = bot.WeaponManager;
        var sel = wm?.Selector;
        if (sel == null || !sel.IsWeaponReady || wm.Reload == null || wm.Reload.Reloading) return false;
        var main = sel._mainWeapon;
        if (sel.LastEquipmentSlot == main || bot.GetPlayer?.Equipment?.GetSlot(main)?.ContainedItem == null) return false;
        if (g.SeenAt > g.MainAt) g.MainTries = 0;   // 切回去以后又打过：这次被切走是又打空了，不算「没子弹」
        if (g.MainTries >= MainTriesMax)
        {
            g.MainGaveUp = true;
            Plugin.L.LogWarning($"VisitAPI: AI teammate {g.Name}: went back to her main weapon {MainTriesMax} times and it was put away each time "
                + "without a fight (likely out of ammo for it); she keeps her current weapon this raid.");
            return false;
        }
        if (!sel.ChangeToMain()) return false;
        g.MainAt = Time.time;
        g.MainTries++;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name}: all quiet; back to her main weapon.");
        return true;
    }

    /// 周围安全（同离开掩体的标准 Calm）：没在打、6 秒没挨打也没看见能打的敌人。读原生记忆（趴着的那只可能从没归插件打过，没存）。
    static bool Quiet(Gun g)
    {
        if (g.Target != null) return false;
        var mem = g.Bot.Memory;
        return mem != null && Time.time - Mathf.Max(mem.UnderFireTime, g.SeenAt) >= CoverCalm;
    }

    /// 在打（有目标，含看不见后接着瞄的那 Hold 秒）：EscortFollow 这时不冲刺、不定朝向、速度最多 0.7 档、断口等打完、只打针不包扎不换弹。
    public static bool Engaged(BotOwner bot) =>
        bot != null && guns.TryGetValue(bot.Pointer, out var g) && g.Armed && g.Target != null;

    /// 10 秒状态行用：「fighting 谁」「taking cover」「crouched under fire」，什么都没在做是 null。
    public static string Doing(BotOwner bot)
    {
        if (bot == null || !guns.TryGetValue(bot.Pointer, out var g) || !g.Armed) return null;
        var fight = g.Target != null ? "fighting " + g.TargetName : null;
        var cover = g.Plan == CoverPlan.Go ? "taking cover" : g.Plan == CoverPlan.Here ? "crouched under fire" : null;
        return fight == null ? cover : cover == null ? fight : fight + ", " + cover;
    }

    // ───────────────────────── 每帧：瞄准、开枪 ─────────────────────────

    /// 每帧（EscortFollow.Tick 最前面）：玩家右键瞄着就报敌人；每只归插件打的推一次瞄准 / 开枪。
    public static void Frame(Player me)
    {
        if (guns.Count == 0) return;
        if (me != null) AimShare(me);
        foreach (var g in guns.Values)
        {
            if (!g.Armed || Time.time < g.ErrorUntil) continue;
            if (!Alive(g.Bot)) { Forget(g); continue; }
            try { Step(g); }
            catch (Exception e)
            {
                // 出错多半是手上那个目标的信息不对了：歇 1 秒、目标从头挑（不然每帧在同一个坏目标上再抛一次）
                g.ErrorUntil = Time.time + 1f;
                g.Target = null;
                g.Firing = g.Blocked = false;
                Warn("frame", $"AI teammate {g.Name} could not aim or shoot: " + Msg(e));
            }
        }
    }

    /// 推一只：手上的目标没了就收（Gone）；原生挑的目标（GoalEnemy）看得见、打得着、射程内就打它，不然接着打手上那个；都打不着就 Hold 秒内对着最后的位置接着瞄、松开扳机（一挡就丢目标会让瞄准从头来），过了收手
    static void Step(Gun g)
    {
        if (g.Target != null && Time.time >= g.NextCheck && Gone(g)) return;
        var e = g.Mem.GoalEnemy;
        if (!Shootable(g, e)) e = Shootable(g, g.Target) ? g.Target : null;
        if (e != null) { Track(g, e); Aim(g, true); return; }
        if (g.Target == null) return;
        if (Time.time >= g.HoldUntil) { Stop(g, Lost(g, g.Target)); return; }
        if (g.Target.IsVisible) g.Point = AimPoint(g, g.Target);
        Release(g);
        Aim(g, false);
    }

    /// 手上的目标还在不在（0.1 秒查一次）：倒了、或不在它的敌人表里了（原生删了 / 换了一份 / 对账后不是敌人了）就收手。
    /// ⚠️ 必须查敌人表：被原生删掉的那份不再更新（删时 Dispose 是空的），「看得见 / 打得着 / 距离」一直停在删之前，不查会打死人后一直对着尸体开枪、一直算「在打」
    static bool Gone(Gun g)
    {
        g.NextCheck = Time.time + CheckEvery;
        var why = !AliveEnemy(g.Target) ? "it is down" : !Listed(g) ? "no longer on its enemy list" : null;
        if (why == null) return false;
        Stop(g, why);
        return true;
    }

    /// 手上这份敌人信息还在它的敌人表里（按原生对象比，不按人：同一个人删了又加回来是新的一份）。
    static bool Listed(Gun g)
    {
        foreach (var kv in g.Enemies.EnemyInfos)
            if (Same(kv.Value, g.Target)) return true;
        return false;
    }

    static bool Shootable(Gun g, EnemyInfo e) => e != null && e.IsVisible && e.CanShoot && (e.Distance <= g.Range || Hits(g, e)) && !Spared(g, e);

    /// 带路的同伴：这个人 20 秒内朝它 / 朝玩家开过枪（射程外也还手）。没人开过就不读档案 id（每帧都会问）。
    static bool Hits(Gun g, EnemyInfo e)
    {
        if (!g.Guiding || g.Hostile == null || g.Hostile.Count == 0) return false;
        try { return g.Hostile.TryGetValue(e.ProfileId ?? "", out var t) && Time.time - t < HostileFor; }
        catch { return false; }
    }

    /// 趴着的同伴不打的兵种（Spare 名单）。
    static bool Spared(Gun g, EnemyInfo e)
    {
        if (g.Spare == null || g.Spare.Count == 0) return false;
        try { return g.Spare.Contains(e.Person?.Profile?.Info?.Settings?.Role.ToString() ?? ""); }
        catch { return true; }
    }

    /// 打得着的目标：换了人记一条，记下瞄哪、看得见的时刻（掩体那边「多久没看见敌人」也看它）。
    static void Track(Gun g, EnemyInfo e)
    {
        if (!Same(g.Target, e)) Engage(g, e, e.Distance, "");
        g.Point = AimPoint(g, e);
        g.Obstacle = e.GetAimObstacleType();
        g.HoldUntil = Time.time + Hold;
        g.SeenAt = Time.time;
    }

    /// 近处打身体中心，远了打原生挑的部位（同原生 attackMoving）。
    static Vector3 AimPoint(Gun g, EnemyInfo e) => e.Distance < g.CenterDist ? e.GetBodyPartPosition() : e.GetPartToShoot();

    /// 开打 / 换人：记一条（多远、换人时带上对上一个开了几枪），计数从头来
    static void Engage(Gun g, EnemyInfo e, float dist, string how)
    {
        var name = Nick(e);
        Plugin.L.LogInfo(g.Target == null
            ? $"VisitAPI: AI teammate {g.Name} engages {name} at {dist:0} m{how}."
            : $"VisitAPI: AI teammate {g.Name} switches from {g.TargetName} ({Tally(g)}) to {name} at {dist:0} m{how}.");
        g.Target = e;
        g.TargetName = name;
        g.Shots = g.Held = 0;
        g.Blocked = false;
        g.NextCheck = Time.time + CheckEvery;
    }

    /// 瞄准推一帧（原生 SetTarget → NodeUpdate，它自己转身）；没子弹了换弹；fire = 边打边喊（Shout）、瞄好了就扣扳机（Trigger）。
    static void Aim(Gun g, bool fire)
    {
        var aim = g.Aimer.CurrentAiming;
        aim.SetTarget(BotAimTarget.Enemy(g.Point, g.Obstacle));
        g.Aimer.NodeUpdate();
        if (!g.Weapons.HaveBullets) { Reload(g); return; }
        if (!fire) return;
        Shout(g);
        if (aim.IsReady) Trigger(g, aim.RealTargetPoint);
    }

    /// 没子弹了换弹（0.5 秒试一次；这一下换不成、又有敌人时原生自己切副武器）。
    static void Reload(Gun g)
    {
        var r = g.Weapons.Reload;
        if (Time.time < g.NextReload || r == null || Reloading(r)) return;
        g.NextReload = Time.time + ReloadEvery;
        r.TryReload();
    }

    /// 正在换弹；卡住太久（换弹匣 16 秒、一发发压 40 秒）就用原生那条保险解开。⚠️ 原生在 TryReload 里查它，我们一看在换弹就不叫 TryReload，所以得自己查
    internal static bool Reloading(BotReload r)
    {
        if (r.Reloading) r.CheckReloadLongTime();
        return r.Reloading;
    }

    /// 边打边喊（同原生瞄准节点 FindPointToShoot：5～8 秒一句 OnFight，原生 BotTalk 自己排重）。⚠️ 摘了大脑这句没人喊，所以这里补。
    static void Shout(Gun g)
    {
        if (Time.time < g.NextShout) return;
        g.NextShout = Time.time + UnityEngine.Random.Range(5f, 8f);
        g.Talk?.TrySay(EPhraseTrigger.OnFight, true);
    }

    /// 扣扳机：从枪口到瞄的点先碰到的人（原生 GetHittedPlayer，带误伤球）不能打就松开不开（FriendInLine）；否则原生 Shoot（射速、点射、拉栓它自己管）。
    static void Trigger(Gun g, Vector3 at)
    {
        var hit = g.Trig.GetHittedPlayer(g.Bones.WeaponRoot.position, at);
        if (FriendInLine(g, hit))
        {
            if (!g.Blocked) g.Held++;
            g.Blocked = true;
            Release(g);
            return;
        }
        g.Blocked = false;
        g.Trig.Shoot();
        g.Firing = true;
    }

    /// 枪线上先碰到的人不能打：玩家、自己人（队友 / 同伴），或不是它敌人的人（中立、盟友）；碰到自己或敌人就开。
    /// ⚠️ 不用原生 CheckFriendlyFire：它把同阵营、又不是原生目标的人都当自己人（Boss 的同伴和 Scav 同属 Savage，目标一换手上的 Scav 就打不了），也不认玩家（会隔着玩家开枪）
    static bool FriendInLine(Gun g, Player hit)
    {
        if (hit == null || hit.Pointer == g.Shooter) return false;
        if (hit.IsYourPlayer || Room.Crowded && !hit.IsAI || EscortRaid.IsEscortPlayer(hit.Pointer)) return true;
        return !g.Bot.BotsGroup.IsEnemy(hit);
    }

    /// 松开扳机（按过才松）。
    static void Release(Gun g)
    {
        if (!g.Firing) return;
        g.Firing = false;
        g.Trig.EndShoot();
    }

    /// 收手：松扳机、丢掉瞄准目标，记一条（对谁、为什么、开了几枪）。
    static void Stop(Gun g, string why)
    {
        if (g.Target == null) return;
        try
        {
            g.Trig.EndShoot();
            g.Aimer.CurrentAiming.LoseTarget();
        }
        catch (Exception e) { Warn("stop", $"AI teammate {g.Name} could not lower its aim: " + Msg(e)); }
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name} stops fighting {g.TargetName} ({why}); {Tally(g)}.");
        g.Target = null;
        g.Firing = g.Blocked = false;
    }

    /// 死了 / 被原生拆了：只清记号，不碰兵。
    static void Forget(Gun g)
    {
        g.Armed = false;
        g.Guiding = false;
        g.Target = null;
        g.Plan = CoverPlan.None;
        g.CoverId = -1;
    }

    static string Lost(Gun g, EnemyInfo e) =>
        !e.IsVisible ? $"out of sight for {Hold:0.0} s" : e.Distance > g.Range ? $"beyond {g.Range:0} m" : $"no clear shot for {Hold:0.0} s";

    static string Tally(Gun g) =>
        $"{g.Shots} shot(s)" + (g.Held > 0 ? $", held fire {g.Held} time(s) with the player or a teammate in the line" : "");

    // ───────────────────────── 挨打找掩体 ─────────────────────────

    /// 挨打找掩体（EscortFollow 每拍问，allowed = 现在是「跟随」命令）：被打中 / 被压制（Memory.IsUnderFire）→ 玩家 10 米内挡得住的掩体点（Nearest）回 Go，附近没有回 Here（原地蹲下打）；
    /// 玩家离那个点 12 米外、或 6 秒没挨打也没看见敌人 → None（起身接着跟）；还在挨打就每 3 秒重挑一次
    public static CoverPlan Cover(BotOwner bot, Vector3 player, bool allowed, out Vector3 spot)
    {
        spot = default;
        if (bot == null || !guns.TryGetValue(bot.Pointer, out var g) || !g.Armed || g.Mem == null) return CoverPlan.None;
        if (!allowed) { LeaveCover(g, "another order"); return CoverPlan.None; }
        var hit = g.Mem.IsUnderFire;
        if (g.Plan == CoverPlan.None && !hit) return CoverPlan.None;
        if (g.Plan != CoverPlan.None && Calm(g, player, Mathf.Max(g.Mem.UnderFireTime, g.SeenAt))) return CoverPlan.None;
        if (hit && Time.time >= g.NextPick) Pick(g, player);
        spot = g.CoverAt;
        return g.Plan;
    }

    /// EscortFollow 报告：往掩体点走却停下了、离那个点还远（走不过去）——这一局这个点不要了（⚠️ 不然会蹲在卡住的地方、重挑还是挑回这个点），
    /// 先原地蹲下（离玩家 12 米外就不蹲、接着跟），3 秒后再挑别的。
    public static void CoverFailed(BotOwner bot, Vector3 player)
    {
        if (bot == null || !guns.TryGetValue(bot.Pointer, out var g) || g.Plan != CoverPlan.Go) return;
        g.BadCovers.Add(g.CoverId);
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name} could not reach its cover point ({Vector3.Distance(g.Bot.Position, g.CoverAt):0.0} m short); dropping it.");
        if (Far(g, player)) LeaveCover(g, "the cover point is out of reach and the player is far");
        else Crouch(g, "the cover point is out of reach");
    }

    /// 不用躲了：6 秒没挨打也没看见敌人（busyAt = 最后一次挨打 / 看见能打的敌人），或玩家走出掩体点 12 米。
    static bool Calm(Gun g, Vector3 player, float busyAt)
    {
        var why = Time.time - busyAt >= CoverCalm ? $"no fire and no enemy in sight for {CoverCalm:0} s"
            : Flat(player - g.CoverAt).sqrMagnitude > CoverLeave * CoverLeave ? $"the player is over {CoverLeave:0} m away" : null;
        if (why == null) return false;
        LeaveCover(g, why);
        return true;
    }

    static void LeaveCover(Gun g, string why)
    {
        if (g.Plan == CoverPlan.None) return;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name} leaves cover ({why}).");
        g.Plan = CoverPlan.None;
        g.CoverId = -1;
        g.NextPick = 0f;
    }

    /// 挑掩体：知道敌人大概在哪（Threat）就在玩家 10 米内找挡得住的点换过去；找不到就原地蹲下（已蹲着的不挪；正往一个点走、又不知道敌人在哪的接着走）。
    /// ⚠️ 离玩家 12 米外不蹲（而是接着往玩家那边走）：一蹲下「玩家 12 米外就起身」马上又成立，会蹲起来回切
    static void Pick(Gun g, Vector3 player)
    {
        g.NextPick = Time.time + RepickEvery;
        var threat = Threat(g);
        var gp = threat.HasValue ? Search(g, player, threat.Value) : null;
        if (gp != null) { GoTo(g, gp, player); return; }
        if (g.Plan == CoverPlan.Here || g.Plan == CoverPlan.Go && !threat.HasValue) return;
        if (Far(g, player)) { LeaveCover(g, "no cover near the player; catching up instead"); return; }
        Crouch(g, threat.HasValue ? $"no cover within {CoverRadius:0} m of the player" : "no idea where the shots come from");
    }

    static void GoTo(Gun g, GroupPoint gp, Vector3 player)
    {
        if (g.Plan == CoverPlan.Go && gp.Id == g.CoverId) return;
        g.Plan = CoverPlan.Go;
        g.CoverId = gp.Id;
        g.CoverAt = gp.Position;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name} is under fire; taking cover {Vector3.Distance(gp.Position, player):0.0} m from the player "
            + $"at ({gp.Position.x:0.#}, {gp.Position.y:0.#}, {gp.Position.z:0.#}), {Vector3.Distance(gp.Position, g.Bot.Position):0} m from it.");
    }

    static void Crouch(Gun g, string why)
    {
        g.Plan = CoverPlan.Here;
        g.CoverId = -1;
        g.CoverAt = g.Bot.Position;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name} is under fire; {why}, crouching where it is.");
    }

    /// 离玩家 12 米外（不在原地蹲）。
    static bool Far(Gun g, Vector3 player) => Flat(player - g.Bot.Position).sqrMagnitude > CoverLeave * CoverLeave;

    /// 打它的人大概在哪：3 秒内被打中过就用打中它的人当时站的地方（原生 LastHitPos，最准；原生只在伤害够大时记）；
    /// 不然用它现在的目标（看得见用现在的位置，看不见用最后看见的位置）；都没有 = null。
    static Vector3? Threat(Gun g)
    {
        var mem = g.Mem;
        if (Time.time - mem.LastTimeHit < HitWindow) return mem.LastHitPos;
        var e = mem.GoalEnemy;
        if (e != null) return e.IsVisible ? e.CurrPosition : e.EnemyLastPosition;
        return null;
    }

    static GroupPoint Search(Gun g, Vector3 player, Vector3 threat)
    {
        try { return Nearest(g, player, threat); }
        catch (Exception e) { Warn("cover", "AI teammates could not search the game's cover points; they crouch where they are: " + Msg(e)); return null; }
    }

    /// 玩家 10 米内（太贴着的不要）、没暴露（IsSpotted）、没被占（IsFreeById）、别的同伴没挑、这一局没走不过去过的原生掩体点里，墙挡得住 threat 那边（PointsSearchHelper.CanIHideFromPos）的离玩家最近那个。
    /// ⚠️ 按玩家所在的格和四周一圈取（GetVoxelesExtended，10×5×10 米一格），别用兵自己脚下找的 BotCoversData
    static GroupPoint Nearest(Gun g, Vector3 player, Vector3 threat)
    {
        var covers = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance?.BotsController?.CoversData : null;
        if (covers == null) return null;
        var i = covers.GetIndexes(player);
        GroupPoint best = null;
        var bestD = CoverRadius * CoverRadius;
        foreach (var v in covers.GetVoxelesExtended(i.x, i.y, i.z, 1, true))
        {
            if (v?.Points == null) continue;
            foreach (var gp in v.Points)
            {
                if (gp == null) continue;
                var d = (gp.Position - player).sqrMagnitude;
                if (d >= bestD || d < CoverNotOnPlayer * CoverNotOnPlayer || gp.IsSpotted || !gp.IsFreeById(g.Bot.Id) || Taken(g, gp.Id)) continue;
                if (!PointsSearchHelper.CanIHideFromPos(gp.Position, gp.WallDirection, CoverMinSqrToEnemy, true, true, threat)) continue;
                best = gp;
                bestD = d;
            }
        }
        return best;
    }

    /// 别的同伴已经挑了这个点，或这一局走不过去。
    static bool Taken(Gun self, int id)
    {
        if (self.BadCovers.Contains(id)) return true;
        foreach (var o in guns.Values)
            if (o != self && o.Armed && o.Plan == CoverPlan.Go && o.CoverId == id) return true;
        return false;
    }

    // ───────────────────────── 共享视野 ─────────────────────────

    /// 开枪钩子（InitiateShot 后缀：它有自己的机器码，兵开枪也走这里）：同伴开的枪记数；玩家开的 → Share（0.1 秒最多一次）；别的兵开的 → MarkHostile；没有同伴直接返回
    static void ShotPostfix(Player.FirearmController __instance, Vector3 shotPosition, Vector3 shotDirection)
    {
        if (guns.Count == 0) return;
        try
        {
            var p = __instance?._player;
            if (p == null) return;
            foreach (var g in guns.Values)
            {
                if (g.Shooter != p.Pointer) continue;
                if (g.Target != null) g.Shots++;
                return;
            }
            if (Room.Crowded ? p.Pointer != EscortRaid.Owner?.Pointer : !p.IsYourPlayer) { MarkHostile(p); return; }
            if (Time.time < nextShotCheck) return;
            nextShotCheck = Time.time + ShotCheckEvery;
            Share(shotPosition, shotDirection, "shot at");
        }
        catch (Exception e) { Warn("shot", "AI teammates could not follow a gunshot: " + Msg(e)); }
    }

    /// 别的兵开的一枪：它原生挑的目标（Memory.GoalEnemy）是带路的同伴或玩家，就把开枪的人记进该同伴的 Hostile（射程外也还手）；自己人开的不算，没有带路的同伴直接返回。
    /// ⚠️ 照「开枪的兵自己打的是谁」判，不要按子弹线延长去判擦过谁（打别人时延长线会扫过同伴 / 玩家，隔着墙也算，会误记）
    static void MarkHostile(Player shooter)
    {
        if (!AnyGuide() || EscortRaid.IsEscortPlayer(shooter.Pointer)) return;
        string goal;
        try { goal = shooter.AIData?.BotOwner?.Memory?.GoalEnemy?.ProfileId; }
        catch { return; }
        if (goal == null) return;
        var me = EscortRaid.Owner;
        foreach (var g in guns.Values)
        {
            if (!g.Guiding || g.Hostile == null || !Alive(g.Bot)) continue;
            var at = goal == g.Bot.Profile?.Id ? "her" : me != null && goal == me.ProfileId ? "the player" : null;
            if (at == null) continue;
            var id = shooter.ProfileId;
            if (!g.Hostile.ContainsKey(id))
                Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name}: {shooter.Profile?.Info?.Nickname ?? "?"} shot at {at} from {Vector3.Distance(shooter.Position, g.Bot.Position):0} m; she shoots back at any range.");
            g.Hostile[id] = Time.time;
        }
    }

    /// 有活着的带路同伴（没有就别让每一枪都多跑一遍）。
    static bool AnyGuide()
    {
        foreach (var g in guns.Values)
            if (g.Guiding && Alive(g.Bot)) return true;
        return false;
    }

    /// 玩家右键举枪瞄着：0.2 秒看一次准星指着谁（只是看着不算）。
    static void AimShare(Player me)
    {
        if (Time.time < nextAimCheck) return;
        nextAimCheck = Time.time + AimCheckEvery;
        try
        {
            var hands = me.HandsController;
            if (hands != null && hands.IsAiming) Share(me.CameraPosition.position, me.LookDirection, "is aiming at");
        }
        catch (Exception e) { Warn("aim-share", "AI teammates could not tell what the player is aiming at: " + Msg(e)); }
    }

    /// 共享视野：玩家准星指着的人（Pointed）告诉每只归插件打的同伴（Tell）；一只都没有就不找。原生没有「盟友开枪 / 瞄准 → 告诉兵」的路，所以插件补。
    static void Share(Vector3 from, Vector3 dir, string what)
    {
        if (!AnyArmed()) return;
        var target = Pointed(from, dir);
        if (target == null) return;
        var id = target.ProfileId;
        foreach (var g in guns.Values)
        {
            if (!g.Armed || g.Perched || g.Mem == null || !Alive(g.Bot)) continue;
            try { Tell(g, target, id, what); }
            catch (Exception e) { Warn("tell", $"AI teammate {g.Name} could not be told about the player's target: " + Msg(e)); }
        }
    }

    static bool AnyArmed()
    {
        foreach (var g in guns.Values)
            if (g.Armed && !g.Perched) return true;
        return false;
    }

    /// 准星指着的人：准星线 3° 内（近处放宽到 0.8 米内）、300 米内、中间没有墙 / 地形挡着（Linecast(HighPolyWithTerrainMask)，比精确射线稳），挑离准星线最近的；玩家自己、自己人不算
    static Player Pointed(Vector3 from, Vector3 dir)
    {
        var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
        if (alive == null) return null;
        Player best = null;
        var bestAng = float.MaxValue;
        foreach (var p in alive)
        {
            if (p == null || p.IsYourPlayer || Room.Crowded && !p.IsAI || EscortRaid.IsEscortPlayer(p.Pointer)) continue;
            var chest = p.Position + Vector3.up * 1.3f;
            var to = chest - from;
            var d = to.magnitude;
            if (d < 0.5f || d > ShareMax) continue;
            var ang = Vector3.Angle(dir, to);
            if (ang >= bestAng || ang > Mathf.Max(ShareCone, Mathf.Atan2(ShareNear, d) * Mathf.Rad2Deg)) continue;
            if (Physics.Linecast(from, chest, LayersMaskController.HighPolyWithTerrainMask)) continue;
            best = p;
            bestAng = ang;
        }
        return best;
    }

    /// 告诉同伴（同一个人 0.5 秒最多一次，只报它认得的敌人，对玩家中立的等 EscortGuard 对账）：原生 BotsGroup.ReportAboutEnemy + 自己记「刚看见、在这」，手上没在打看得见的人才 Turn 过去瞄；原生每几秒重挑目标，所以玩家还指着就接着报。
    /// ⚠️ 正打着的不改目标：BotMemory.GoalEnemy 的 set 会 LoseTarget，把瞄准清零
    static void Tell(Gun g, Player target, string id, string what)
    {
        var ei = EnemyOf(g, id);
        if (ei == null) return;
        if (g.ToldPtr == ei.Pointer && Time.time - g.ToldAt < ShareEvery) return;
        g.ToldPtr = ei.Pointer;
        g.ToldAt = Time.time;
        var bot = g.Bot;
        bot.BotsGroup.ReportAboutEnemy(ei.Person, EEnemyPartVisibleType.Visible, bot);
        ei.PersonalLastSeenTime = Time.time;
        ei.PersonalLastPos = target.Position;
        var was = g.Mem.GoalEnemy;
        if (!Shootable(g, g.Target)) g.Mem.GoalEnemy = ei;
        var d = Vector3.Distance(bot.Position, target.Position);
        if (Turn(g, ei, target, d) || Same(was, ei)) return;
        Plugin.L.LogInfo($"VisitAPI: AI teammate {g.Name}: the player {what} {Nick(ei)} ({d:0} m from it); "
            + (d > g.Range ? $"noted (beyond {g.Range:0} m)." : $"noted, keeps shooting {g.TargetName}."));
    }

    /// 射程内、手上没在打看得见的人 → 对着玩家指的人的胸口瞄 Hold 秒（玩家还指着就续）、不扣扳机，它自己看见了照常打；手上正打着看得见的人就不动瞄准（换瞄点会让瞄准从头来）
    static bool Turn(Gun g, EnemyInfo ei, Player target, float d)
    {
        if (d > g.Range && !Hits(g, ei)) return false;
        if (Shootable(g, g.Target)) return Same(g.Target, ei);
        if (!Same(g.Target, ei)) Engage(g, ei, d, " (the player's target)");
        g.Point = target.Position + Vector3.up * 1.3f;
        g.Obstacle = default;
        g.HoldUntil = Time.time + Hold;
        return true;
    }

    /// 它记着的这个人的敌人信息（按档案 id 认）；不是它的敌人 = null。
    static EnemyInfo EnemyOf(Gun g, string profileId)
    {
        foreach (var kv in g.Enemies.EnemyInfos)
            if (kv.Value != null && kv.Value.ProfileId == profileId) return kv.Value;
        return null;
    }

    // ───────────────────────── 小工具 ─────────────────────────

    static bool Same(EnemyInfo a, EnemyInfo b) => a != null && b != null && a.Pointer == b.Pointer;

    static string Nick(EnemyInfo e)
    {
        try { return e.Nickname ?? "?"; }
        catch { return "?"; }
    }

    static bool AliveEnemy(EnemyInfo e)
    {
        try { return e.Person?.HealthController?.IsAlive == true; }
        catch { return false; }
    }

    static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);

    static string Msg(Exception e) => e.GetBaseException().Message.Split('\n')[0];

    static void Warn(string key, string message) => Shared.WarnOnce("EscortCombat." + key, message);
}
