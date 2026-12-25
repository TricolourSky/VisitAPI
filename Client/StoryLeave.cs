using System;
using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// 剧情包里刷兵条目写 `leave: { quest, statuses?, done?, undone? }`：门开着，就让这条刷出来、还活着的人原生「离开地图」。
/// 哪个门、谁走全由剧情包写。联机：有人的门开了、而且房间里没有别人还用得着他们才走（StorySpawns.ShouldLeave）。
static class StoryLeave
{
    static readonly List<StorySpawns.Entry> entries = new();
    /// 已经让离开过的人（离开出错的也算，免得每 0.5 秒重试刷屏）
    static readonly HashSet<IntPtr> taken = new();
    static float next;

    /// 进战局时取这张图上带 leave 的条目
    public static void Begin(GameWorld world)
    {
        Clear();
        if (!Room.Joined) entries.AddRange(StorySpawns.LeaveEntries(world?.LocationId));
    }

    public static void Clear()
    {
        entries.Clear();
        taken.Clear();
        next = 0f;
    }

    /// 每 0.5 秒看一次门，开着就让对应的人离开
    public static void Tick(GameWorld world)
    {
        if (entries.Count == 0 || Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.5f;
        foreach (var e in entries)
        {
            if (!StorySpawns.ShouldLeave(e, world)) continue;
            var who = Leaving(world, e.Id);
            if (who.Count == 0) continue;
            foreach (var bot in who) TakeOff(e, bot);
        }
    }

    /// 这条刷出来、还活着的人（先收齐再动：离开地图会改场上的人表）
    static List<BotOwner> Leaving(GameWorld world, string entryId)
    {
        var list = new List<BotOwner>();
        var alive = world?.AllAlivePlayersList;
        if (alive == null) return list;
        foreach (var p in alive)
        {
            var bot = p != null && p.IsAI ? p.AIData?.BotOwner : null;
            if (bot?.Profile != null && StorySpawns.EntryOf(bot.Profile.Id) == entryId && !bot.IsDead && taken.Add(bot.Pointer)) list.Add(bot);
        }
        return list;
    }

    /// 从对话 / 跟随 / 蹲守里拿出来，再原生离开地图
    static void TakeOff(StorySpawns.Entry e, BotOwner bot)
    {
        var name = bot.Profile?.Info?.Nickname ?? "?";
        try
        {
            // 每一处管着它的都先收干净（大脑装回去、名单拿掉），再离开地图
            NpcTalk.End(bot, "it is leaving the map");
            StoryPerch.Forget(bot);
            EscortFollow.Forget(bot);
            StoryRush.Forget(bot);
            StoryWalk.Forget(bot);
            RaidCompanion.Forget(bot);
            bot.LeaveData?.RemoveFromMap();
            Plugin.L.LogInfo($"VisitAPI: story spawn {e.Id}: {name} left the map (its 'leave' gate opened).");
        }
        catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: story spawn {e.Id}: {name} could not leave the map: {ex.GetBaseException().Message}"); }
    }
}
