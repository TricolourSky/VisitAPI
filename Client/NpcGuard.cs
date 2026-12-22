using System;
using System.Collections.Generic;
using EFT;
using EFT.Ballistics;
using EFT.HealthSystem;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace VisitAPI.Client;

/// 战局 NPC 的敌我：条件满足时指定的兵那一组对玩家中立（原生敌我按组算，只能整组中立，这一局都算）；玩家打了这一组的人就不再中立、原生规则照常判（不算被惹的见 Spared）。
/// 做法照 EscortGuard：给每条「对真人」的敌我规则挂前缀，中立的组直接给 Neutral（每条都挂，所以不管顺序）；刚刷出来 RaidNpcs 还没扫到时，按组的第一只当场认一次（FirstLook）。
/// ⚠️ 被惹不能指望原生：前缀把原生「挨打就翻脸」也盖住了，所以自己订受伤事件（add_ApplyDamageEvent），打他的是真人就记被惹、让那一组当场重算。
static class NpcGuard
{
    static readonly HashSet<IntPtr> neutral = new();
    static readonly HashSet<IntPtr> provoked = new();
    /// 挨过玩家打、但写了 forgiving 没记被惹的组（只为每局记一条日志）
    static readonly HashSet<IntPtr> forgiven = new();
    /// 建组那一刻按第一只认过的组（认不出的交给 RaidNpcs 每 0.5 秒扫）
    static readonly HashSet<IntPtr> firstLook = new();
    static readonly Dictionary<IntPtr, (IHealthController health, Il2CppSystem.Action<EBodyPart, float, DamageInfo> onHit)> watched = new();

    public static void Apply(Harmony harmony)
    {
        var prefix = new HarmonyMethod(typeof(NpcGuard), nameof(RulePrefix));
        var n = 0;
        foreach (var m in EscortGuard.RuleMethods(typeof(IHostilityRulePlayer), typeof(PlayerHostilityData)))
        {
            try { harmony.Patch(m, prefix: prefix); n++; }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: raid NPCs: could not patch hostility rule {m.DeclaringType?.Name}: {e.GetBaseException().Message}"); }
        }
        if (n == 0) Plugin.L.LogError("VisitAPI: raid NPCs: no player hostility rule could be patched; designated NPCs will stay hostile.");
        else Plugin.L.LogInfo($"VisitAPI: raid NPCs: {n} player hostility rule(s) patched.");
    }

    public static void Clear()
    {
        foreach (var (_, w) in watched)
        {
            try { w.health.remove_ApplyDamageEvent(w.onHit); }
            catch { }   // 出局时对象可能已经没了，退订不上也无所谓
        }
        watched.Clear();
        neutral.Clear();
        provoked.Clear();
        forgiven.Clear();
        firstLook.Clear();
    }

    // ───────────────────────── 中立 ─────────────────────────

    /// 「对真人」的规则：中立的组 + 活着的真人 → 中立，原规则不跑。
    /// ⚠️ 这个前缀每秒被叫一百多次，先看组（一次查表），是中立的组才去读玩家
    static bool RulePrefix(BotGroupInnerHostilityData __0, PlayerHostilityData __1, ref BotHostilityStatus __result)
    {
        if (neutral.Count == 0 && !RaidNpcs.AnyOpen) return true;
        try
        {
            var g = Group(__0?.OwnedGroup);
            if (g == null) return true;
            var ptr = g.Pointer;
            if (provoked.Contains(ptr) || (!neutral.Contains(ptr) && !FirstLook(g, ptr)) || EscortRaid.IsEscortGroup(ptr)) return true;
            var p = __1?.Player;
            if (p == null || p.IsAI || p.HealthController?.IsAlive != true) return true;
            __result = BotHostilityStatus.Neutral;
            return false;
        }
        catch (Exception e)
        {
            Warn("rule", "raid NPC hostility check failed, using the game's own rule: " + e.GetBaseException().Message);
            return true;
        }
    }

    /// 刚建的组：按第一只认一次，门开着就当场锁中立
    static bool FirstLook(BotsGroup g, IntPtr ptr)
    {
        if (!RaidNpcs.AnyOpen || !firstLook.Add(ptr)) return false;
        var initial = g._initialBot;
        // AI 队友 / 同伴建组那一刻还没按组登记，按档案认：它们归 EscortGuard（盟友），不降成中立
        if (EscortRaid.IsEscortProfile(initial?.Profile?.Id) || !RaidNpcs.OpenFor(initial)) return false;
        neutral.Add(ptr);
        Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(initial)}: neutral to the player from the moment it spawned.");
        return true;
    }

    /// RaidNpcs 扫到门开着的 NPC：他这一组锁中立（这一局都算），让这组当场重算
    public static void Latch(BotsGroup g, BotOwner who)
    {
        if (g == null) return;
        var ptr = g.Pointer;
        // 队友 / 同伴按组登记之前（可能对话关了才登记）也按档案认出来，不记成中立
        if (provoked.Contains(ptr) || EscortRaid.IsEscortGroup(ptr) || EscortRaid.IsEscortProfile(who?.Profile?.Id) || !neutral.Add(ptr)) return;
        Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(who)}: neutral to the player for the rest of this raid.");
        Recalculate(g);
    }

    /// 这一组现在是不是对玩家中立的剧情 NPC（锁了中立、没被惹）。AI 队友判敌我时也看它：队友别去打中立的 NPC
    internal static bool IsNeutral(IntPtr group) => group != IntPtr.Zero && neutral.Contains(group) && !provoked.Contains(group);

    public static bool IsProvoked(BotOwner bot)
    {
        var g = bot?.BotsGroup;
        return g != null && provoked.Contains(g.Pointer);
    }

    static void Recalculate(BotsGroup g)
    {
        try { g?.BotGroupHostility?.UpdateHostilityStatusForAllPlayers(); }
        catch (Exception e) { Warn("recalc", "could not re-evaluate a raid NPC group's hostility: " + e.GetBaseException().Message); }
    }

    static BotsGroup Group(object g) => g as BotsGroup ?? (g as Il2CppObjectBase)?.TryCast<BotsGroup>();

    // ───────────────────────── 被惹 ─────────────────────────

    /// 中立的组里每个人都订受伤事件（打了跟班也算惹了这一组）
    public static void WatchGroups(GameWorld world)
    {
        if (neutral.Count == 0) return;
        foreach (var p in world.AllAlivePlayersList)
        {
            if (p == null || !p.IsAI) continue;
            var g = p.AIData?.BotOwner?.BotsGroup;
            if (g != null && neutral.Contains(g.Pointer)) Watch(p);
        }
    }

    /// 订这个兵的受伤事件（每人一次）。回调各自记着是谁挨打：受伤事件本身不带挨打的人
    public static void Watch(Player p)
    {
        if (p == null || watched.ContainsKey(p.Pointer)) return;
        try
        {
            var health = p.HealthController;
            if (health == null) return;
            var victim = p;
            var onHit = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<EBodyPart, float, DamageInfo>>(
                new Action<EBodyPart, float, DamageInfo>((_, _, info) => OnHit(victim, info)));
            health.add_ApplyDamageEvent(onHit);
            watched[p.Pointer] = (health, onHit);
        }
        catch (Exception e) { Warn("watch", "could not watch a raid NPC for attacks; shooting it may not make it hostile: " + e.GetBaseException().Message); }
    }

    /// ⚠️ 这是游戏的受伤事件，在这里抛异常会打断游戏自己的伤害流程 —— 整个包在 try 里
    static void OnHit(Player victim, DamageInfo info)
    {
        try
        {
            var by = info?.Player;
            if (by == null || by.IsAI) return;
            var bot = victim?.AIData?.BotOwner;
            var g = bot?.BotsGroup;
            if (g == null || Spared(g, victim, bot) || !provoked.Add(g.Pointer)) return;
            var was = neutral.Remove(g.Pointer);
            Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(victim.AIData?.BotOwner)} was attacked by the player; "
                + $"{(was ? "no longer neutral" : "will not turn neutral")} for the rest of this raid.");
            Recalculate(g);
        }
        catch (Exception e) { Warn("hit", "raid NPC attack check failed: " + e.GetBaseException().Message); }
    }

    /// 挨了玩家打也不记被惹的组：AI 队友 / 同伴（敌我归 EscortGuard）；npcs 条目写了 `forgiving: true` 的那一组（照样中立、能聊）
    static bool Spared(BotsGroup g, Player victim, BotOwner bot)
    {
        if (EscortRaid.IsEscortGroup(g.Pointer) || EscortRaid.IsEscortProfile(victim.ProfileId)) return true;
        if (!RaidNpcs.Forgives(g, bot)) return false;
        if (forgiven.Add(g.Pointer)) Plugin.L.LogInfo($"VisitAPI: raid NPC {RaidNpcs.Name(bot)} was attacked by the player; its group is forgiving, so it is not provoked.");
        return true;
    }

    static void Warn(string key, string message) => Shared.WarnOnce("NpcGuard." + key, message);
}
