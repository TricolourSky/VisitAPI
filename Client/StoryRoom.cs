using System;
using System.Collections.Generic;
using System.Text;
using EFT;
using static VisitAPI.Client.Shared;   // WarnOnce：同一句一局只报一次

namespace VisitAPI.Client;

/// 刷兵条目的「给谁」（StorySpawns 的另一半）：单人就是玩家自己；联机（Room）时房间里谁的门开着都算，房主优先。
/// 客机这边只做两件事：把每一条在自己这里的门报给房主（Report）、判场上的事算不算自己的（Mine / Takes）。
static partial class StorySpawns
{
    // ───────────────────────── 给谁 ─────────────────────────

    /// 这一条现在给谁刷：自己的门开着就是自己，不然是第一个门开着的队友；都没开 = null（why = 自己这边的原因）。start = 开局就刷的：队友只看他进图那一刻开没开
    internal static Player Whose(Entry e, GameWorld world, out string why, bool start = false)
    {
        why = null;
        var me = world?.MainPlayer;
        if (!Room.Headless && (!Room.Crowded || Room.Here(me)) && QuestOk(e, world, out why))
        {
            mine.Add(e);
            return me;
        }
        if (Room.First(e.Key, g => start ? g.AtStart : g.Open) is { } mate) { why = null; return mate; }
        why ??= "nobody left in the room is at that step";
        return null;
    }

    /// 房主：开局就刷的先等一等：队友还没报到齐，自己没到这一步的先别放弃；角色一局只来一个，也要等大家都报了再定给谁
    static bool AwaitRoom(Entry e, GameWorld world) =>
        !e.OnEvent && Room.Expecting(world) && (Character(e) || Whose(e, world, out _, true) == null);

    /// 这一条这一局刷不刷：任务门（对话 / 门一开就刷的进图就先生成好，门由 TalkSpawns / GateSpawns 到时再判）、时段、联机时同一个角色来了没有。刷就记下（used）、定下给谁（who）
    static bool Admit(Entry e, ref Player who, GameWorld world, out string why)
    {
        why = null;
        if (e.TalkLine == null && !e.OnOpen)
        {
            var open = Whose(e, world, out why, !e.OnEvent);
            if (open == null) return false;
            who ??= open;
        }
        if (!HoursOk(e, world)) why = $"outside its hours {e.HourFrom}-{e.HourTo}";
        else if (!e.OnEvent && Room.Crowded)
        {
            if (Rival(e, who, world) is { } other) why = $"the same character comes for another player's quest in this room ({other})";
            else if (e.As != null && RaidCompanion.IsHere(e.As)) why = $"companion {e.As} is already in this raid";
        }
        if (why == null) used.Add(e);
        else if (who != null) refused.Add(e);
        return why == null;
    }

    /// 同伴跟谁：房主也在做要这个角色的那一步就跟房主，不然跟叫她的 / 任务到了的那个人（asker）
    internal static Player Leader(Entry e, GameWorld world, Player asker)
    {
        var me = world?.MainPlayer;
        if (!Room.Crowded || asker == null) return me;
        if (Room.Headless || !Room.Here(me)) return asker;
        return Pick(world.LocationId, x => x == e || SameOne(x, e)).Exists(x => QuestOk(x, world, out _)) ? me : asker;
    }

    /// 同伴正跟着的人倒下 / 撤离了：这张图上还有谁在做要 as 这位同伴的步骤（房主优先）；没有 = null
    internal static Player NextFor(string companion, GameWorld world)
    {
        foreach (var e in Pick(world?.LocationId, x => string.Equals(x.As, companion, StringComparison.Ordinal)))
            if (Whose(e, world, out _) is { } p) return p;
        return null;
    }

    /// 带路等的目标（lead.done）在跟着的那个人那里都打勾了没有：队友看他报来的
    internal static bool LeadDone(Entry e, Player who, GameWorld world) =>
        Room.GateOf(who, e.Key, out var g) ? g.Lead : ObjectivesDone(e, e.Lead.Done, world);

    /// `leave`：该不该让这一条刷出来的人离开。有人的 leave 门开了，而且没有别人还在做用得着他们的那一步
    internal static bool ShouldLeave(Entry e, GameWorld world)
    {
        var here = !Room.Headless && (!Room.Crowded || Room.Here(world?.MainPlayer));
        var done = here && QuestOk(e.Leave, world, out _);
        if (!Room.Crowded) return done;
        if (!done && !Room.Any(e.Key, g => g.Leave)) return false;
        return !(here && !done && QuestOk(e, world, out _)) && !Room.Any(e.Key, g => g.Open && !g.Leave);
    }

    // ───────────────────────── 一个角色只来一个 ─────────────────────────

    /// 单独一个有名有姓的角色（同伴 / 趴点 / 带路的那种，只刷一只）
    static bool Character(Entry e) => e.Max == 1 && (e.As != null || e.Perch != null || e.Lead != null);

    /// 两条刷的是同一个角色（同伴名字一样，或都是角色而且兵种一样）
    static bool SameOne(Entry a, Entry b) =>
        a.As != null && string.Equals(a.As, b.As, StringComparison.Ordinal)
        || Character(a) && Character(b) && string.Equals(a.Role, b.Role, StringComparison.OrdinalIgnoreCase);

    /// 联机：几个人的步骤不一样时，同一个角色会被好几条同时要。已经来过的那条、不然表里最前面（剧情最早、最离不开她）的那条算数，返回它；该刷 e 回 null。
    /// 同一个人两条都开着的不拦（剧情本来就要两个）
    static Entry Rival(Entry e, Player who, GameWorld world)
    {
        if (!Room.Crowded || !Character(e)) return null;
        var earlier = true;
        foreach (var x in Pick(world?.LocationId, x => !x.OnEvent && x.Keep == null))
        {
            if (x == e) { earlier = false; continue; }
            if (!SameOne(x, e) || OpenAtStart(x, who, world)) continue;
            if (used.Contains(x) || earlier && HoursOk(x, world) && Whose(x, world, out _, true) != null) return x;
        }
        return null;
    }

    static bool OpenAtStart(Entry e, Player who, GameWorld world) =>
        Room.GateOf(who, e.Key, out var g) ? g.AtStart : QuestOk(e, world, out _);

    // ───────────────────────── 算不算我的 ─────────────────────────

    /// 本机玩家在不在做这一步：门现在开着，或这一局开过（和她说完话任务就往下走了，同一局后面的事照样算他的）。单人不看，都算
    internal static bool Mine(Entry e, GameWorld world)
    {
        if (!Room.Crowded && !Room.Joined) return true;
        if (Room.Headless) return false;
        if (QuestOk(e, world, out _)) mine.Add(e);
        return mine.Contains(e);
    }

    /// 这个兵种死了要不要算给本机玩家：byCompanion = 同伴打死的（看 creditKills），不然是 creditPlayer 的兵。单人都算
    internal static bool Takes(string role, bool byCompanion, GameWorld world)
    {
        if (!Room.Crowded && !Room.Joined) return true;
        bool Same(string r) => string.Equals(r, role, StringComparison.OrdinalIgnoreCase);
        return Pick(world?.LocationId, e => byCompanion ? e.CreditKills.Exists(Same) : e.CreditPlayer && Same(e.Role)).Exists(e => Mine(e, world));
    }

    /// 按两边通用的名字找条目（联机消息里带的）；没有 = null
    internal static Entry ByKey(string key, GameWorld world) => Pick(world?.LocationId, e => e.Key == key) is { Count: > 0 } found ? found[0] : null;

    /// 客机：房主说这个兵是哪条刷出来的（RaidNpcs 按 `spawn 条目id` 认人要用）
    internal static void Learn(string profileId, string entryId) => entryOf[profileId] = entryId;

    // ───────────────────────── 报门、补刷 ─────────────────────────

    /// 客机：这张图上每一条在我这里怎么样，一行一条：名字、记号（o 开着 s 进图时就开着 c 这一局还可能开 l 该离开了 d 带路等的目标打勾了）、还差几只
    internal static string Report(GameWorld world)
    {
        var first = atStart == null;
        atStart ??= new HashSet<Entry>();
        var sb = new StringBuilder();
        foreach (var e in Pick(world?.LocationId, _ => true))
        {
            var open = QuestOk(e, world, out _);
            if (open) mine.Add(e);
            if (open && first) atStart.Add(e);
            sb.Append(e.Key).Append('\t');
            if (open) sb.Append('o');
            if (atStart.Contains(e)) sb.Append('s');
            if (Could(e, world)) sb.Append('c');
            if (!string.IsNullOrEmpty(e.Leave?.Quest) && QuestOk(e.Leave, world, out _)) sb.Append('l');
            if (e.Lead != null && ObjectivesDone(e, e.Lead.Done, world)) sb.Append('d');
            sb.Append('\t').Append(e.Remaining == null ? -1 : LeftOf(e)).Append('\n');
        }
        return sb.ToString();
    }

    /// 房主：队友报了门。他进图时就开着、还没刷过的开局条目补排进队列；这一局还可能开的先把档案生成好；BOSS 保底也算上他
    internal static void MateReported(GameWorld world)
    {
        foreach (var e in Pick(world?.LocationId, _ => true))
        {
            if (e.Keep != null) { if (Room.Any(e.Key, g => g.Could)) StoryKeep.Join(e); continue; }
            if (!e.OnEvent)
            {
                if (used.Contains(e) || refused.Contains(e) || Pending(e) || !Room.Any(e.Key, g => g.AtStart)) continue;
                Plugin.L.LogInfo($"VisitAPI: story spawn {e}: open for another player in the room, queued.");
                jobs.Add(NewJob(e, true));
                continue;
            }
            if (e.TalkLine == null && !e.OnOpen || !Room.Any(e.Key, g => g.Could)) continue;
            if (e.TalkLine != null && e.As != null && CompanionAtStart(e.As, world)) continue;
            Warm(world, e.Id);
        }
    }
}
