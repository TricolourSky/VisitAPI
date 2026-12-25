using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// 剧情包里刷兵条目写 `on: "open"`：门（任务状态 / done / undone / 时段）开着就放兵，一局一次，放兵走 StorySpawns.Fire；哪个门、什么兵、刷在哪全由剧情包写。
/// 进图时门这一局还有可能开的，先把兵的档案生成好（有的兵档案大，等门开了再生成要一分多钟）。
static class GateSpawns
{
    static readonly List<StorySpawns.Entry> entries = new();
    /// 这一局已经放过的条目 → 放的时刻、重刷过几次
    static readonly Dictionary<StorySpawns.Entry, (float at, int retries)> fired = new();
    /// 放过以后在场上见到过活人的条目：没写 remaining 的这种不再重刷（「一局一次」—— 玩家打光了、门还开着，不能一直补）
    static readonly HashSet<StorySpawns.Entry> seen = new();
    static float next;
    /// 放过以后过了 RetryAfter 秒，场上一只都没有、门还开着 → 再刷一次（写了 remaining 的只刷还差的），最多 MaxRetries 次
    const float RetryAfter = 90f;
    const int MaxRetries = 3;

    /// 进战局：取这张图的 open 条目并预生成档案。⚠️ 必须排在 StorySpawns.Begin 之后（它开局会清刷兵队列）。进别人房间的不管（归房主）
    public static void Begin(GameWorld world)
    {
        Clear();
        if (Room.Joined) return;
        entries.AddRange(StorySpawns.OpenEntries(world?.LocationId));
        if (entries.Count == 0) return;
        var warm = 0;
        foreach (var e in entries)
        {
            if (!StorySpawns.Could(e, world)) continue;
            StorySpawns.Warm(world, e.Id);
            warm++;
        }
        Plugin.L.LogInfo($"VisitAPI: {entries.Count} gate-triggered story spawn(s) on {world?.LocationId}, {warm} built ahead.");
    }

    public static void Clear()
    {
        entries.Clear();
        fired.Clear();
        seen.Clear();
        next = 0f;
    }

    /// 每 0.5 秒看一次门，开着就放兵。联机：房间里谁的门开着都算（Whose），房主自己倒下了队友的照算
    public static void Tick(GameWorld world)
    {
        if (entries.Count == 0 || Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.5f;
        var alive = world?.MainPlayer?.HealthController?.IsAlive == true;
        if (!alive && !Room.Crowded || !RaidTriggers.ZonesLive && !Room.Headless) return;   // 专用主机没有触发区，不等
        foreach (var e in entries)
        {
            var retry = fired.TryGetValue(e, out var f);
            if (retry && !RetryDue(e, f)) continue;
            var me = StorySpawns.Whose(e, world, out _);
            if (me == null || !StorySpawns.HoursOk(e, world)) continue;
            fired[e] = (Time.unscaledTime, retry ? f.retries + 1 : 0);
            Plugin.L.LogInfo(retry ? $"VisitAPI: story spawn {e}: none of them is on the map {RetryAfter:0} s after spawning and its gate is still open; spawning again ({f.retries + 1}/{MaxRetries})."
                : $"VisitAPI: story spawn {e}: its gate is open, spawning.");
            // 冲向玩家的要知道冲谁；写死了位置、不冲的照写的点放；别的按玩家这时的位置和视线挑点
            StorySpawns.Fire(world, e.Id, me.Position, e.HasAt && !e.Attack ? null : me, null, me);
        }
    }

    /// 放过的这条该不该再刷：场上没有、没有还在做的活、过了 RetryAfter 秒、没超次数，且一只都没见到过（生成失败 / 没取到点）或写了 remaining（再刷还差的）
    static bool RetryDue(StorySpawns.Entry e, (float at, int retries) f)
    {
        if (StorySpawns.AliveFrom(e.Id) > 0) { seen.Add(e); return false; }
        if (seen.Contains(e) && e.Remaining == null) return false;
        // 活做完以后兵还要原生激活一会儿才上场：做完不到 20 秒的不算「一只都没有」
        return Time.unscaledTime - f.at >= RetryAfter && f.retries < MaxRetries && !StorySpawns.Pending(e) && StorySpawns.SinceFinished(e) >= 20f;
    }
}
