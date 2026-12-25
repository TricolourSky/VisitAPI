using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Dialogs;
using HarmonyLib;

namespace VisitAPI.Client;

/// 对话走到某节点就刷兵：包里 `spawns\*.json` 写 `on: "talk"` + `talk: { script, node }`（服务端把节点换成那个节点第一句台词的 id，`talk.line`）。
/// 进图先预生成档案（BOSS / 同伴的档案要几十秒）；执行到那一句、任务门开着就放兵（`unlessAlive: true` 的这一局已有活着的同兵种就不刷），每局每条最多一次。
/// 另外替 DialogueEffects / StoryPerch 读台词 id，Clear 时也顺带清 RaidCompanion / StoryPerch。
/// 联机：进别人房间的不刷，执行到的那一句（连同自己这边门开着的条目）报给房主，房主照样走一遍（FromMate）。
static class TalkSpawns
{
    static readonly List<StorySpawns.Entry> entries = new();
    /// 这一局已经执行到过那句的条目（每局每条最多一次）
    static readonly HashSet<StorySpawns.Entry> fired = new();

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(ExecutePatch)); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch {nameof(TalkSpawns)}.{nameof(ExecutePatch)} failed, `on: talk` story spawns will not come: {e.GetBaseException().Message}"); }
    }

    /// 进战局：取对话触发的条目并预生成档案。⚠️ 必须排在 StorySpawns.Begin、EscortRaid.Begin 之后（它们开局会清队列 / 名单）
    public static void Begin(GameWorld world)
    {
        Clear();
        // 趴着的同伴：「叫同伴跟上」那几句也靠这里的台词钩子认
        StoryPerch.Begin(world?.LocationId);
        entries.AddRange(StorySpawns.TalkEntries(world?.LocationId));
        if (entries.Count == 0 || Room.Joined) return;
        var warm = 0;
        foreach (var e in entries)
        {
            if (!StorySpawns.Could(e, world)) continue;
            // 这一局开局就会刷这位同伴（开局就跟着玩家），对话那条不再先生成
            if (e.As != null && StorySpawns.CompanionAtStart(e.As, world)) continue;
            StorySpawns.Warm(world, e.Id);
            warm++;
        }
        Plugin.L.LogInfo($"VisitAPI: {entries.Count} dialogue-triggered story spawn(s) on {world?.LocationId}, {warm} built ahead.");
    }

    public static void Clear()
    {
        entries.Clear();
        fired.Clear();
        RaidCompanion.Clear();
        StoryPerch.Clear();
    }

    /// 本机玩家执行到一句台词：是哪条的那一句、任务门开着、这一局还没刷过 → 放兵
    static void OnLine(string id)
    {
        var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        var me = world?.MainPlayer;
        if (me == null) return;
        foreach (var e in entries)
        {
            if (e.TalkLine != id || fired.Contains(e)) continue;
            if (!StorySpawns.QuestOk(e, world, out var why)) { Plugin.L.LogInfo($"VisitAPI: story spawn {e}: its dialogue line came up but {why}; not spawning."); continue; }
            Come(e, world, me);
        }
    }

    /// 放兵（每局每条最多一次）。me = 说这句话的人：刷在他的情况下、冲着他；同伴跟谁见 StorySpawns.Leader
    static void Come(StorySpawns.Entry e, GameWorld world, Player me)
    {
        fired.Add(e);
        if (e.UnlessAlive && StorySpawns.AliveOf(e.Role, out var who))
        {
            Plugin.L.LogInfo($"VisitAPI: story spawn {e}: this raid already has a living {e.Role} ({who}); not adding another.");
            return;
        }
        // 同伴这一局已经在了（开局就跟着玩家的那条刷过了）就不再刷第二个
        if (e.As != null && RaidCompanion.IsHere(e.As))
        {
            Plugin.L.LogInfo($"VisitAPI: story spawn {e}: companion {e.As} is already with the player this raid; not adding another.");
            return;
        }
        Plugin.L.LogInfo($"VisitAPI: story spawn {e}: its dialogue line came up, spawning.");
        // 写了 at、不冲的不等「被挡住」；冲向玩家的要知道冲谁；没写 at 的按玩家视线挑看不见的点
        StorySpawns.Fire(world, e.Id, me.Position, e.HasAt && !e.Attack ? null : me, null, StorySpawns.Leader(e, world, me));
    }

    /// 客机：把这一句报给房主，带上任务门在自己这边开着的条目（房主那边判不了别人的任务）；谁都不听的句子不报
    static void Report(string id)
    {
        var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        var open = new List<string>();
        foreach (var e in entries)
            if (e.TalkLine == id && StorySpawns.QuestOk(e, world, out _)) open.Add(e.Id);
        if (open.Count > 0 || StoryPerch.Hears(id)) Room.Ask("line", id + "\t" + string.Join(",", open));
    }

    /// 房主：队友执行到了一句台词，open = 任务门在他那边开着的条目
    internal static void FromMate(Player who, string id, string[] open)
    {
        var world = Singleton<GameWorld>.Instance;
        foreach (var e in entries)
            if (e.TalkLine == id && !fired.Contains(e) && Array.IndexOf(open, e.Id) >= 0) Come(e, world, who);
        StoryPerch.OnLine(id, who);
    }

    /// 后缀（不拦、不改）：原生执行完这一句再看。只在有对话触发的条目 / 叫同伴跟上的台词 / 对话效果要听时才读台词 id
    [HarmonyPatch(typeof(ClientDialogController), nameof(ClientDialogController.ExecuteLine))]
    static class ExecutePatch
    {
        static void Postfix(BaseTraderDialogLine line)
        {
            if (entries.Count == 0 && !StoryPerch.Listening && !DialogueEffects.Listening) return;
            try
            {
                var id = line?.Template?.Id.ToString();
                if (id == null) return;
                if (Room.Joined) Report(id);
                else
                {
                    if (entries.Count > 0) OnLine(id);
                    StoryPerch.OnLine(id, null);
                }
                DialogueEffects.OnLine(id);
            }
            catch (Exception e) { Plugin.L.LogWarning("VisitAPI: dialogue-triggered story spawn check failed: " + e.GetBaseException().Message); }
        }
    }
}
