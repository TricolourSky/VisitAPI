using System;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace VisitAPI.Client;

/// 同伴的敌我：同伴组对真人一律盟友、同伴之间盟友；对玩家有敌意的 AI 组与同伴互为敌人（同一阵营不互打）；对玩家中立的剧情 NPC 与同伴互为中立。这一局没有同伴就直接放行。
/// ⚠️ 原生按 BotHostilityService 的规则逐条判（对真人 30 条、对 AI 21 条），第一条给出结果的说了算 → 前缀只挂两张表的第一条（CheckDeadTargetHostilityRule：对象死没死），我们在它这里给出结果，后面的就不再问；死了的对象照原生（盖掉会对着尸体打）。
/// ⚠️ 别给每条规则都挂：原生每帧把所有组 × 所有人重判一遍，28 个人时一帧要绕进来七八千次、2 毫秒多。
/// ⚠️ 不能挂 BotHostilityService.EvaluateHostility：它回 16 字节结构体，IL2CPP 上 Harmony 挂这种方法风险大。兜底：AddEnemyAction 对同伴组 + 真人拦下，Reconcile 每 5 秒对账让对不上的组重算。
static class EscortGuard
{
    /// 对账时让别的组重算，日志最多这么久记一次
    const float LogEvery = 30f;
    static float nextLog;
    static bool orderChecked;

    /// 给第一条敌我规则（对真人、对 AI 各一个方法）和 AddEnemyAction 挂前缀。
    public static void Apply(Harmony harmony)
    {
        var humans = PatchFirstRule(harmony, typeof(PlayerHostilityData), new HarmonyMethod(typeof(EscortGuard), nameof(PlayerRulePrefix)));
        var bots = PatchFirstRule(harmony, typeof(BotHostilityData), new HarmonyMethod(typeof(EscortGuard), nameof(BotRulePrefix)));
        try
        {
            harmony.Patch(AccessTools.Method(typeof(BotGroupHostility), nameof(BotGroupHostility.AddEnemyAction)),
                prefix: new HarmonyMethod(typeof(EscortGuard), nameof(AddEnemyPrefix)));
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not guard BotGroupHostility.AddEnemyAction: " + e.GetBaseException().Message); }
        if (humans && bots) Plugin.L.LogInfo("VisitAPI: AI teammates: the game's first hostility rule is hooked (players and AI).");
        if (!humans) Plugin.L.LogError("VisitAPI: the player hostility rule could not be patched; AI teammates may shoot the player.");
    }

    /// 给第一条规则里判这类对象的那个方法挂前缀。NpcGuard 也用。
    internal static bool PatchFirstRule(Harmony harmony, Type target, HarmonyMethod prefix)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(CheckDeadTargetHostilityRule), nameof(CheckDeadTargetHostilityRule.EvaluateHostility),
                new[] { typeof(BotGroupInnerHostilityData), target }), prefix: prefix);
            return true;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: could not patch the game's first hostility rule ({target.Name}): {e.GetBaseException().Message}");
            return false;
        }
    }

    /// 它真的还是第一条吗：游戏更新以后换了顺序，前面那条会抢着判，日志里报出来（开一次游戏看一次）。NpcGuard 也用。
    internal static void CheckOrder(BotsGroup g)
    {
        var rules = g?.BotGroupHostility?._botHostilityService;
        if (orderChecked || rules == null) return;
        orderChecked = true;
        string Name(object rule) => ((Il2CppObjectBase)rule).Cast<Il2CppSystem.Object>().GetIl2CppType().Name;
        string player = Name(rules.hostilityRulePlayer[0]), bot = Name(rules.hostilityRuleBot[0]);
        if (player != nameof(CheckDeadTargetHostilityRule) || bot != nameof(CheckDeadTargetHostilityRule))
            Plugin.L.LogError($"VisitAPI: the game's first hostility rule changed (players: {player}, AI: {bot}); it may decide about AI teammates and raid NPCs before VisitAPI does.");
    }

    // ───────────────────────── 补丁 ─────────────────────────

    /// 对真人的规则：同伴组 + 活着的真人 → 盟友，原规则不跑。
    static bool PlayerRulePrefix(BotGroupInnerHostilityData __0, PlayerHostilityData __1, ref BotHostilityStatus __result)
    {
        if (!EscortRaid.Active) return true;
        try
        {
            var p = __1?.Player;
            if (p == null || p.IsAI || !Alive(p) || !IsEscortGroup(__0?.OwnedGroup)) return true;
            __result = BotHostilityStatus.Ally;
            return false;
        }
        catch (Exception e)
        {
            Warn("player-rule", "AI teammate hostility check (player) failed, using the game's own rule: " + e.GetBaseException().Message);
            return true;
        }
    }

    /// 对 AI 的规则：一边是同伴、另一边（不同阵营）对玩家有敌意 → 敌人；另一边是对玩家中立的剧情 NPC → 中立；别的照原生。
    static bool BotRulePrefix(BotGroupInnerHostilityData __0, BotHostilityData __1, ref BotHostilityStatus __result)
    {
        if (!EscortRaid.Active) return true;
        try
        {
            var target = __1?.Player;
            var ours = EscortRaid.IsEscortGroup(Ptr(__0?.OwnedGroup));
            var theirs = EscortRaid.IsEscortPlayer(Ptr(target));
            if (target == null || !Alive(target) || !ours && !theirs) return true;
            // 队友和战局同伴各是各的组，兵种数据可能让两组互打 → 自己人之间一律盟友
            if (ours && theirs) { __result = BotHostilityStatus.Ally; return false; }
            var other = ours ? GroupOf(target) : AsGroup(__0.OwnedGroup);
            // 对玩家中立的剧情 NPC：同伴不能按兵种数据（ENEMY_BOT_TYPES）去打它，两个方向都给中立
            if (other != null && NpcGuard.IsNeutral(other.Pointer)) { __result = BotHostilityStatus.Neutral; return false; }
            var otherRole = ours ? target.Profile?.Info?.Settings?.Role : __0.InitialBotRole;
            var owner = EscortRaid.Owner;
            if (owner == null || other == null || EscortRaid.SameFaction(otherRole) || !other.IsEnemy(owner)) return true;
            __result = BotHostilityStatus.Enemy;
            return false;
        }
        catch (Exception e)
        {
            Warn("bot-rule", "AI teammate hostility check (AI) failed, using the game's own rule: " + e.GetBaseException().Message);
            return true;
        }
    }

    /// 不经过规则直接加敌人的路：同伴组 + 真人 → 不加。
    static bool AddEnemyPrefix(BotGroupHostility __instance, IPlayer __0)
    {
        if (!EscortRaid.Active) return true;
        try { return !(__0 != null && !__0.IsAI && IsEscortGroup(__instance?.OwnedGroup)); }
        catch { return true; }
    }

    // ───────────────────────── 认人 ─────────────────────────

    static IntPtr Ptr(object o) => (o as Il2CppObjectBase)?.Pointer ?? IntPtr.Zero;

    static bool Alive(IPlayer p) => p?.HealthController?.IsAlive == true;

    static BotsGroup AsGroup(IBotsGroup g) => (g as Il2CppObjectBase)?.TryCast<BotsGroup>();

    static BotsGroup GroupOf(IPlayer p) => p?.AIData?.BotOwner?.BotsGroup;

    /// 是不是同伴组：建组那一刻（激活回调之前）按组的第一只的档案 id 认，之后按组指针认。
    static bool IsEscortGroup(object group)
    {
        if (EscortRaid.IsEscortGroup(Ptr(group))) return true;
        var g = group as BotsGroup ?? AsGroup(group as IBotsGroup);
        return EscortRaid.IsEscortProfile(g?._initialBot?.Profile?.Id);
    }

    // ───────────────────────── 对账 ─────────────────────────

    /// 同伴刚激活：这组对所有人的敌我当场重算一遍。
    public static void Refresh(BotOwner bot) => Recalculate(bot?.BotsGroup);

    static void Recalculate(BotsGroup g)
    {
        try
        {
            g?.BotGroupHostility?.UpdateHostilityStatusForAllPlayers();
            CheckOrder(g);
        }
        catch (Exception e) { Warn("refresh", "could not re-evaluate a group's hostility: " + e.GetBaseException().Message); }
    }

    /// 每 5 秒对一次账（EscortRaid 调）：对玩家有敌意的组（同阵营除外）与同伴还没互为敌人的，让对应那一边重算；玩家惹毛中立组也靠这里跟上。
    /// 队友和战局同伴各是各的组，每组各对一次（死了的、被拆掉的不算）。
    public static void Reconcile(Player owner, List<BotOwner> escorts)
    {
        var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (owner == null || world?.AllAlivePlayersList == null) return;
        try
        {
            var redoMine = false;
            var others = new Dictionary<IntPtr, BotsGroup>();
            foreach (var mine in OnePerGroup(escorts))
            {
                var (redo, theirs) = Mismatches(world, owner, mine);
                if (redo) { Recalculate(mine.BotsGroup); redoMine = true; }
                foreach (var g in theirs) others[g.Pointer] = g;
            }
            foreach (var g in others.Values) Recalculate(g);
            if ((redoMine || others.Count > 0) && UnityEngine.Time.unscaledTime >= nextLog)
            {
                nextLog = UnityEngine.Time.unscaledTime + LogEvery;
                Plugin.L.LogInfo($"VisitAPI: AI teammates: re-checked hostility (teammates' side: {redoMine}, other group(s): {others.Count}).");
            }
        }
        catch (Exception e) { Warn("reconcile", "AI teammate hostility re-check failed: " + e.GetBaseException().Message); }
    }

    /// 名单里每组挑一只活着、还没被原生拆掉的（离开地图的、死了的都跳过；⚠️ 拆掉的对象再读会抛，读出错也当不在了）
    static List<BotOwner> OnePerGroup(List<BotOwner> escorts)
    {
        var picked = new List<BotOwner>();
        var seen = new HashSet<IntPtr>();
        foreach (var b in escorts)
        {
            try
            {
                if (b == null || b.IsDead || b.BotState == EBotState.Disposed || b.GetPlayer == null) continue;
                var g = b.BotsGroup;
                if (g != null && seen.Add(g.Pointer)) picked.Add(b);
            }
            catch { }
        }
        return picked;
    }

    /// 对不上的：队友这边要不要重算、哪些别的组要重算
    static (bool redoMine, List<BotsGroup> others) Mismatches(GameWorld world, Player owner, BotOwner mine)
    {
        var redoMine = false;
        var others = new List<BotsGroup>();
        var seen = new HashSet<IntPtr>();
        foreach (var p in world.AllAlivePlayersList)
        {
            if (p == null || !p.IsAI || EscortRaid.IsEscortPlayer(p.Pointer)) continue;
            var g = p.AIData?.BotOwner?.BotsGroup;
            if (g != null && NpcGuard.IsNeutral(g.Pointer))
            {
                // 中立的剧情 NPC：和同伴之间还互为敌人的，两边都重算（规则前缀会改给中立）
                if (mine.BotsGroup.IsEnemy(p)) redoMine = true;
                if (seen.Add(g.Pointer) && g.IsEnemy(mine.GetPlayer)) others.Add(g);
                continue;
            }
            if (g == null || EscortRaid.SameFaction(p.Profile?.Info?.Settings?.Role) || !g.IsEnemy(owner)) continue;
            if (!mine.BotsGroup.IsEnemy(p)) redoMine = true;
            if (seen.Add(g.Pointer) && !g.IsEnemy(mine.GetPlayer)) others.Add(g);
        }
        return (redoMine, others);
    }

    /// 同伴这组的敌我名单填上了没有（原生建组后过一会儿才填，刚到时盟友 / 敌人表都是空的）；EscortRaid 等填上再记 Describe。
    public static bool Filled(List<BotOwner> escorts)
    {
        try
        {
            var h = escorts.FirstOrDefault(b => b != null && !b.IsDead)?.BotsGroup?.BotGroupHostility;
            return h != null && h.Allies.Count + h.Enemies.Count > 0;
        }
        catch { return false; }
    }

    /// 日志用：同伴这组现在把玩家当什么、各有几个盟友 / 中立 / 敌人。
    public static string Describe(List<BotOwner> escorts, Player player)
    {
        try
        {
            var g = escorts.FirstOrDefault(b => b != null && !b.IsDead)?.BotsGroup;
            if (g == null || player == null) return "no live teammate to describe.";
            var h = g.BotGroupHostility;
            return $"their group sees the player as ally: {g.IsAlly(player)}, enemy: {g.IsEnemy(player)}; " +
                   $"allies {h?.Allies?.Count}, neutrals {h?.Neutrals?.Count}, enemies {h?.Enemies?.Count}.";
        }
        catch (Exception e) { return "could not read their group's view of the player: " + e.GetBaseException().Message; }
    }

    static void Warn(string key, string message) => Shared.WarnOnce("EscortGuard." + key, message);
}
