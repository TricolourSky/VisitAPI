using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Quests;
using EFT.UI;
using Il2CppInterop.Runtime;
using UnityEngine;
using static VisitAPI.Client.Shared;   // Str：读包 JSON

namespace VisitAPI.Client;

/// 剧情提示小窗：战局界面右侧那个原生教程提示窗（Player.TriggerTutorialHint → TutorialHintView）。数据是包里 `hints\` 的条目（GET /visitapi/hints），标题 / 正文是文案键，没写译文的语言服务端补英文、再补中文。
/// 五种 kind：raid 走进盒子就弹、enter 带着任务进图能动了 delay 秒后弹（这两种每局最多一次）；quest 任务处在 quest.status 里的状态、done 那个目标打勾了、talk 对话走到过那个节点（`reached` 变量），这三种每个存档只弹一次，菜单 / 藏身处里满足的等下一局能动了再弹。
/// 写了 `once` 的弹过就记进档案变量；对话框开着、战局界面被盖住时先等着，回到正常画面再弹。
public static class StoryHints
{
    sealed class Hint
    {
        /// Id 提示 id；Kind 五种之一；Title / Text 标题 / 正文（文案键）；OnceVar `once` 档案变量 id；
        public string Id, Kind, Title, Text, OnceVar;
        /// `delay`：enter 型进图能动之后过几秒弹（秒）。
        public float Delay;
        /// 地图 / 盒子 / 任务门（`requiresQuest`）/ 时段，和触发区域同一个格式（locations / position / size / hours 等）。
        public Zone Where;
        /// quest / done：看哪条任务（`quest.id`，或 done 用的 `conditionQuest`）；done 要它的哪个目标（`condition`）打勾。
        public string Quest, Condition;
        /// quest：`quest.status`，任务要处在其中任一状态。
        public readonly List<string> Statuses = new();
        /// talk：`reached`，对话走到那个节点时写成 1 的档案变量。
        public string Reached;
    }

    /// 显示多久（秒）。窗底有计时条，到点自己收。
    const float ShowSeconds = 30f;
    /// 任务 / 目标多久看一次（秒）。要过一遍档案里全部任务，不用每 0.25 秒都看。
    const float QuestCheckInterval = 1f;

    static readonly ServerTable<List<Hint>> table = new("/visitapi/hints", "no story hints", Parse, () => new List<Hint>());
    /// 本局还没弹过的。
    static readonly List<Hint> Live = new();
    static float controlAt = -1f;
    static float nextQuestCheck;
    static bool heldLogged;

    /// 启动时在后台先取一次，省得第一次进战局时卡在等网络（和 ZoneSource 一样）。
    public static void Prefetch() => Task.Run(() =>
    {
        try { Plugin.L.LogInfo($"VisitAPI: {All().Count} story hint(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: story hint prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 全部提示：取到了就记下、不再取；请求失败这次当没有、隔一会儿再取（见 ServerTable）
    static List<Hint> All() => table.Get();

    /// 读服务端回的全部提示：一条坏了只跳过这一条，整个读不动读到多少算多少
    static List<Hint> Parse(string json)
    {
        var list = new List<Hint>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) { Plugin.L.LogWarning("VisitAPI: /visitapi/hints did not return an array; ignoring."); return list; }
            foreach (var e in root.EnumerateArray())
            {
                // 一条坏了只跳过这一条，后面照读（同 ZoneSource）
                try { var h = Read(e); if (h != null) list.Add(h); }
                catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: story hint {ZoneSource.IdOf(e)} could not be read, skipped: {ex.GetBaseException().Message}"); }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: /visitapi/hints could not be parsed: " + e.GetBaseException().Message); }
        return list;
    }

    /// 读一条提示：`id` / `kind` / `title` / `text` / `once` / `delay` / `condition` / `conditionQuest` / `reached` / `quest: { id, status[] }`；
    /// 地图 / 盒子 / 任务门 / 时段这几格和触发区域格式一样，借 ZoneSource.Read 读。
    static Hint Read(JsonElement e)
    {
        var where = ZoneSource.Read(e);
        if (where == null) return null;
        var h = new Hint
        {
            Id = where.Id,
            Kind = Str(e, "kind") ?? "",
            Title = Str(e, "title"),
            Text = Str(e, "text"),
            OnceVar = Str(e, "once"),
            Delay = e.TryGetProperty("delay", out var d) && d.ValueKind == JsonValueKind.Number ? (float)d.GetDouble() : 0f,
            Condition = Str(e, "condition"),
            Quest = Str(e, "conditionQuest"),
            Reached = Str(e, "reached"),
            Where = where
        };
        if (e.TryGetProperty("quest", out var q) && q.ValueKind == JsonValueKind.Object)
        {
            h.Quest = Str(q, "id");
            if (q.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Array)
                foreach (var s in st.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String) h.Statuses.Add(s.GetString());
        }
        return h;
    }

    // ───────────────────────── 战局里 ─────────────────────────

    /// 进战局（RaidWatcher 调）：挑出这一局要盯的。藏身处没有这个窗（战局界面不在），什么都不挑。
    public static void Begin(GameWorld world)
    {
        Clear();
        var location = world?.LocationId;
        if (string.IsNullOrEmpty(location) || location.Equals("hideout", StringComparison.OrdinalIgnoreCase)) return;
        var player = world.MainPlayer;
        int areas = 0, entries = 0, quests = 0;
        foreach (var h in All())
        {
            if (!Wanted(h, location, player)) continue;
            if (h.Kind == "raid") areas++;
            else if (h.Kind == "enter") entries++;
            else quests++;
            Live.Add(h);
        }
        if (Live.Count > 0)
            Plugin.L.LogInfo($"VisitAPI: {Live.Count} story hint(s) to watch on {location} ({areas} by area, {entries} on entry, {quests} by quest / objective / dialogue).");
    }

    /// raid / enter 只看这张图；quest / done / talk 哪张图都行，弹过的（档案里记着）就不盯了；
    /// done 进图时任务已经结束（交了 / 失败）也不盯：没弹过的只给还在做的任务补弹
    static bool Wanted(Hint h, string location, Player player) => h.Kind switch
    {
        "raid" or "enter" => h.Where.AppliesTo(location),
        "quest" => !string.IsNullOrEmpty(h.Quest) && !Seen(h, player),
        "done" => !string.IsNullOrEmpty(h.Quest) && !Seen(h, player) && !Finished(player, h.Quest),
        "talk" => !string.IsNullOrEmpty(h.Reached) && !Seen(h, player),
        _ => false
    };

    /// 档案里这条任务已经结束（交了、失败、过期）；没有这条 / 读不到当没结束
    static bool Finished(Player player, string quest)
    {
        try
        {
            var list = player?.Profile?.QuestsData;
            if (list == null) return false;
            foreach (var q in list)
                if (q != null && string.Equals(q.Id, quest, StringComparison.OrdinalIgnoreCase))
                    return q.Status is EQuestStatus.Success or EQuestStatus.Fail or EQuestStatus.FailRestartable or EQuestStatus.MarkedAsFailed or EQuestStatus.Expired;
            return false;
        }
        catch { return false; }
    }

    /// 每 0.25 秒（RaidWatcher 调）。⚠️ 玩家拿到控制权之前什么都不弹：出生动画里就弹，等能看清时已经快收起来了。
    /// 先看「到没到」（便宜），到了再看任务门（要读档案），最后看战局界面是不是正显示着。
    public static void Tick(GameWorld world)
    {
        if ((Live.Count == 0 && Sent.Count == 0) || !RaidTriggers.InControl) return;
        if (controlAt < 0f) controlAt = Time.unscaledTime;
        var player = world?.MainPlayer;
        if (player == null) return;
        Confirm(player);
        if (Live.Count == 0) return;
        var pos = player.Transform.position;
        var quests = QuestSnapshot(world);
        var hud = -1;   // -1 = 还没看，0 = 被盖住，1 = 正显示着
        // 按文件里写的顺序往后走：同时到点的几条照这个顺序送进原生排队（倒着走的话后写的先弹）
        for (var i = 0; i < Live.Count; i++)
        {
            var h = Live[i];
            if (!Due(h, pos, quests, world) || !RaidTriggers.GatesOpen(h.Where, world)) continue;
            if (hud < 0) hud = HudShowing() ? 1 : 0;
            if (hud == 0) { LogHeld(h); continue; }
            Live.RemoveAt(i--);
            if (!Seen(h, player)) Show(h, player);
        }
    }

    /// 这条提示到点了没有（按 kind 判）。
    static bool Due(Hint h, Vector3 p, Dictionary<string, QuestStatusData> quests, GameWorld world)
    {
        switch (h.Kind)
        {
            case "enter": return Time.unscaledTime - controlAt >= h.Delay;
            case "raid": return RaidTriggers.InsideBox(h.Where, p);
            case "quest": return quests != null && quests.TryGetValue(h.Quest, out var q) && HasStatus(q, h.Statuses);
            case "done": return quests != null && quests.TryGetValue(h.Quest, out var d) && RaidTriggers.ConditionDone(d, world, h.Condition);
            // 局内对话：一进那个节点变量就写上了，这时对话框还开着，Tick 里的 HudShowing 会让它等对话框关了再弹
            case "talk": return VarAtLeastOne(world?.MainPlayer, h.Reached);
            default: return false;
        }
    }

    static bool HasStatus(QuestStatusData q, List<string> statuses)
    {
        var now = q.Status.ToString();
        foreach (var s in statuses)
            if (string.Equals(s, now, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// 任务 id → 档案里那条任务的状态数据。每 QuestCheckInterval 秒过一遍档案（只在还有任务 / 目标提示要盯时），
    /// 其余时候回 null（任务 / 目标那两种这一轮就不判）。读的是本局档案：战局里打勾 / 变状态是当场写进去的。
    static Dictionary<string, QuestStatusData> QuestSnapshot(GameWorld world)
    {
        if (Time.unscaledTime < nextQuestCheck || !WatchingQuests()) return null;
        nextQuestCheck = Time.unscaledTime + QuestCheckInterval;
        var map = new Dictionary<string, QuestStatusData>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = world?.MainPlayer?.Profile?.QuestsData;
            if (list == null) return map;
            foreach (var q in list)
                if (q != null && !string.IsNullOrEmpty(q.Id)) map[q.Id] = q;
        }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: could not read quests for story hints: " + e.GetBaseException().Message); }
        return map;
    }

    static bool WatchingQuests()
    {
        foreach (var h in Live)
            if (h.Kind == "quest" || h.Kind == "done") return true;
        return false;
    }

    /// 战局界面正显示着、没开着对话框。⚠️ 对话框、物品栏这些盖在上面时战局界面会被关掉，那时弹的话提示窗起不了「到点收起」的计时，所以先等着。
    /// 读不到界面就当显示着：宁可照常弹，也别让提示永远等下去。
    static bool HudShowing()
    {
        try
        {
            var ui = MonoBehaviourSingleton<CommonUI>.Instance;
            if (ui == null) return true;
            var battle = ui.EftBattleUIScreen;
            if (battle != null && !battle.gameObject.activeInHierarchy) return false;
            var dialog = ui.TraderDialogScreen;
            return dialog == null || !dialog.gameObject.activeInHierarchy;
        }
        catch { return true; }
    }

    /// 每局只记一次：有提示到点了但在等画面（排查「怎么没弹」用）。
    static void LogHeld(Hint h)
    {
        if (heldLogged) return;
        heldLogged = true;
        Plugin.L.LogInfo($"VisitAPI: story hint {h.Id} is due but waits until the battle HUD is back (dialogue / inventory open).");
    }

    /// 弹一条提示（标题行 + 正文行），走原生排队。
    static void Show(Hint h, Player player)
    {
        try
        {
            var lines = new List<TutorialHintLine> { Line(h.Title, ETutorialHintLineStyle.Title) };
            if (!string.IsNullOrEmpty(h.Text)) lines.Add(Line(h.Text, ETutorialHintLineStyle.Text));
            var data = new TutorialHintData(lines.ToArray());
            data.Key = "visitapi_hint_" + h.Id;
            data.Lifetime = ShowSeconds;
            data.IgnoreQueue = false;   // 同时来几条走原生排队，一条一条弹
            player.TriggerTutorialHint(data);
            // ⚠️ 「弹过了」要等确认它真上了屏幕再记（Confirm）：被顶掉、一眼都没看到的不算弹过
            Sent.Add(new Pending { Hint = h, Data = data, CheckAt = Time.unscaledTime + ConfirmAfter, Left = Resends });
            Plugin.L.LogInfo($"VisitAPI: story hint {h.Id} shown ({h.Kind}).");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: story hint {h.Id} could not be shown: {e.GetBaseException().Message}");
        }
    }

    // ───────────────────────── 弹出去以后确认它真上了屏幕 ─────────────────────────

    /// 弹出去、还没确认上了屏幕的提示。
    sealed class Pending
    {
        public Hint Hint;
        public TutorialHintData Data;
        public float CheckAt;
        public int Left;
    }

    static readonly List<Pending> Sent = new();
    /// 弹出去几秒后看一眼。原生被顶掉的那种 1.5 秒内就收完了，30 秒的寿命还远没到。
    const float ConfirmAfter = 2f;
    /// 被顶掉以后最多再弹几次。
    const int Resends = 2;

    /// 弹出去 ConfirmAfter 秒后看一眼：提示窗正显示着它、或者它在原生排队里 = 好了；都不是 = 被顶掉了（同一刻任务完成、下一条任务开始时会这样），等战局界面显示着再弹，最多 Resends 次。
    /// ⚠️ 确认上了屏幕（或读不到提示窗、没法确认）才记「弹过了」；一直被顶掉的不记，下一局还会弹。
    static void Confirm(Player player)
    {
        for (var i = 0; i < Sent.Count; i++)
        {
            var s = Sent[i];
            if (Time.unscaledTime < s.CheckAt) continue;
            if (OnScreen(s.Data.Key) != false) { MarkSeen(s.Hint, player); Sent.RemoveAt(i--); continue; }
            if (s.Left <= 0)
            {
                Sent.RemoveAt(i--);
                Plugin.L.LogWarning($"VisitAPI: story hint {s.Hint.Id} was pushed off the screen {Resends + 1} times, giving up (not remembered as shown).");
                continue;
            }
            if (!HudShowing()) continue;
            s.Left--;
            s.CheckAt = Time.unscaledTime + ConfirmAfter;
            try { player.TriggerTutorialHint(s.Data); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: story hint {s.Hint.Id} could not be shown again: {e.GetBaseException().Message}"); }
            Plugin.L.LogInfo($"VisitAPI: story hint {s.Hint.Id} never made it onto the screen (something closed the hint window), shown again.");
        }
    }

    /// 这个键的提示是不是正显示着（不在收起来的路上）、或者在原生排队里。true / false；读不到提示窗 = null。
    static bool? OnScreen(string key)
    {
        try
        {
            var found = false;
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<TutorialHintView>()))
            {
                var v = o.TryCast<TutorialHintView>();
                if (v == null) continue;
                found = true;
                if (v.IsHintActive && !v._isHiding && v.ActiveDataKey == key) return true;
                var queue = v._hintsQueue;
                if (queue != null)
                    for (var i = 0; i < queue.Count; i++)
                        if (queue[i]?.Key == key) return true;
            }
            return found ? false : null;
        }
        catch { return null; }
    }

    /// ⚠️ 每行都要 new 一个 KeyCombination：原生序列化出来的数据这格从不为空，手工 new 的是空的，
    /// 建到第二行就空引用、提示窗变成一条空的细黑条。
    static TutorialHintLine Line(string text, ETutorialHintLineStyle style)
    {
        var line = new TutorialHintLine();
        line.Text = text;
        line.Style = style;
        line.KeyCombination = new EFT.UI.Tutorial.KeyCombination();
        return line;
    }

    // ───────────────────────── 只弹一次：记在档案变量里 ─────────────────────────

    /// 档案变量 ≥ 1 = 这个存档弹过了（变量 id 由编译器按提示 id 算好）。
    static bool Seen(Hint h, Player player) => VarAtLeastOne(player, h.OnceVar);

    /// 本局档案里这个变量 ≥ 1（局内对话控制器读写的也是这一份）。读不到当 0。
    static bool VarAtLeastOne(Player player, string variable)
    {
        if (string.IsNullOrEmpty(variable)) return false;
        try
        {
            MongoID id = variable;   // ⚠️ 必须用字符串隐式转换（见 EscortParty.SetLocal）
            return player?.Profile?.ProfileVariables?.GetVariableValue(id) >= 1;
        }
        catch { return false; }
    }

    /// 本局档案 + 菜单档案都记一笔（做法同 EscortRaid 清订单）：撤离时客户端的变量整个覆盖服务端的，
    /// 本局那份负责存档；菜单那份保证结算之前开的下一局也认得出来。
    static void MarkSeen(Hint h, Player player)
    {
        if (string.IsNullOrEmpty(h.OnceVar)) return;
        MongoID id = h.OnceVar;
        foreach (var store in new[] { player.Profile?.ProfileVariables, Shared.MenuVariables() })
        {
            try { store?.SetVariableValue(id, 1); }
            catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: could not remember story hint {h.Id} as shown: {e.GetBaseException().Message}"); }
        }
    }

    /// 出局（RaidWatcher 调）和每次进图开头。
    public static void Clear()
    {
        Live.Clear();
        Sent.Clear();
        controlAt = -1f;
        nextQuestCheck = 0f;
        heldLogged = false;
    }
}
