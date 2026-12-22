using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace VisitAPI.Client;

/// 一个自定义坐标的触发盒子，对应内容包 `zones\*.json` 里的一条。
public sealed class Zone
{
    public string Id;
    public string Type;
    public List<string> Locations = new();
    public float X, Y, Z;
    public float SizeX, SizeY, SizeZ;
    /// `rotation`：四元数 x/y/z/w，没写 = 不转，w 没写算 1。存成数字：这里在后台线程读，不能碰 Unity 的类型。
    public float RotX, RotY, RotZ, RotW = 1f;
    /// `hours.from` / `hours.to`：时段（游戏内钟点），可以写小数（21.5 = 21:30）；null = 不限。
    public float? HourFrom, HourTo;
    /// 对话点专用：`trader` 跟哪个商人说话、`label` 交互提示上写什么、`node` 跳到哪个对话节点。
    /// Trader 有值就是对话点，没有就是任务触发区（也可能是任务动作、计时区、放置区）。
    public string Trader;
    public string Label;
    public string Node;
    /// `hideoutArea`：藏身处对话点所在的区域（`IntelligenceCenter` 这种写法），此时 locations 固定是 "hideout"。
    public string HideoutArea;

    /// `requiresQuest.id` / `.status`：这个任务必须处于某个状态，触发体才放得下去。null = 无条件。
    public string RequiresQuestId;
    public List<string> RequiresQuestStatus = new();
    /// `requiresQuest.condition`：状态过了之后，这条任务的这个目标还得已经做完。null = 不看。
    public string RequiresConditionId;
    /// `type: "stay"` / `stay`：计时规则，要在盒子里连续待够秒数才算到，见 StayZones。null = 普通区域。
    public StayRule Stay;
    /// `enter`：开打（藏身处 = 进来）以后再过多少秒，可以是小数，见 RaidTriggers.SecondsInControl。
    public float EnterSeconds;
    /// 写了 `enter` 这一项（`enter 0` = 一开打就做；没写则编译器不输出）。普通任务盒子只看 EnterSeconds > 0。
    public bool HasEnter;
    /// `once`：只触发一次的对话点，记在哪个档案变量里；null = 不限次数。见 TriggerOnce。
    public string OnceVar;
    /// `onceQuests`：这个点的对话里能推进的任务步骤（任务 id → 还能推进的状态），编译器算好的。
    public readonly List<(string Quest, List<string> Statuses)> OnceQuests = new();
    /// `auto`：对话点走到就自动弹，不出按 F 提示。见 TriggerAuto。
    public bool Auto;
    /// `anywhere`：剧本没写坐标（只有 `enter N` 的线能省坐标），position 是 (0,0,0) 占位、不看人在哪。
    public bool Anywhere;
    /// `quest.action`：触发点的任务动作 accept / finish / fail；null = 不是任务动作。见 TriggerQuest。
    public string QuestAction;
    /// `quest.id`：任务动作针对的任务。
    public string QuestId;
    /// `quest.var`：写这个档案变量让任务自己完成 / 失败（finish 写变量型、fail）；null = 不写变量。
    public string QuestVar;
    /// `quest.handIn`：finish 交任务型，只在任务可交时替玩家交，不硬交。
    public bool QuestHandIn;
    /// `subtitles`：走进 / 按「使用」时放的字幕和语音。null = 没有。见 ZoneVoice。
    internal ZoneVoice.Rule Voice;

    public bool IsDialogPoint => !string.IsNullOrEmpty(Trader);
    public bool IsHideout => !string.IsNullOrEmpty(HideoutArea);
    public bool HasQuestGate => !string.IsNullOrEmpty(RequiresQuestId);
    public bool IsStay => Stay != null;
    public bool HasQuestAction => !string.IsNullOrEmpty(QuestAction) && !string.IsNullOrEmpty(QuestId);
    /// 到点就做、不看人在哪：对话点 / 任务动作写了 `enter N`（含 `enter 0`），或者没写坐标。
    /// 对话点不出按 F、替玩家按（TriggerAuto）；任务动作到点就做（TriggerQuest）。
    /// 普通任务区的 `enter N`（盖整张图的大盒子）不算这个，走 RaidTriggers.TickTimed。
    public bool EnterTimed => (IsDialogPoint || HasQuestAction) && (HasEnter || Anywhere);

    public bool AppliesTo(string location) =>
        Locations.Count == 0 ||
        Locations.Any(l => string.Equals(l, location, StringComparison.OrdinalIgnoreCase));

    public override string ToString() =>
        $"{Id} [{(IsDialogPoint ? (Auto ? "auto dialog -> " : "dialog -> ") + Node : HasQuestAction ? $"{QuestAction} {QuestId}" : Type)}]"
        + (EnterTimed ? $" enter {EnterSeconds:0.#}s{(Anywhere ? ", anywhere" : "")}" : "")
        + $" @({X:0.##}, {Y:0.##}, {Z:0.##}) box {SizeX:0.##}x{SizeY:0.##}x{SizeZ:0.##}"
        + (HourFrom.HasValue ? $" {HourFrom}h-{HourTo}h" : "")
        + $" on {(Locations.Count == 0 ? "(any)" : string.Join("/", Locations))}";
}

/// 计时区的规则（zones 里的 `stay`）：连续待够 Seconds 秒才打勾；只在 Quest 处于 Statuses 时计时；Events 在计时到 At 秒时各触发一次（每局一次）。
public sealed class StayRule
{
    /// `stay.seconds`：要连续待够的秒数，默认 120，最少 1。
    public float Seconds = 120f;
    /// `stay.quest`：只在这个任务处于下面的状态时才计时。
    public string Quest;
    /// `stay.statuses`：任务状态号，默认 2 = 进行中。
    public readonly List<int> Statuses = new();
    /// `stay.caption`：绿色倒计时框上的字（文案键）；没写 / 文案表里没有就用框架自带的「警戒中」。
    public string Caption;
    /// `stay.events`：到点的事件，目前只有刷兵（spawns 里 `on: "event"` 的条目）。
    public readonly List<StayEvent> Events = new();
}

public sealed class StayEvent
{
    /// `at`：计时到第几秒触发。
    public float At;
    /// `spawn`：触发哪条刷兵条目。
    public string Spawn;
}

/// 从服务端取自定义坐标的触发区域（`GET /visitapi/zones`）。
/// ⚠️ 必须走 SPT 的 RequestHandler，不能自己拿 HttpClient 直连：SPT 的响应是压缩过的、还要带会话头；响应外面包一层 `{"data": …}`。
/// 取到了就记下、进程内不再取（区域数据服务端启动时就定了）；请求失败的不记，隔一会儿再取（见 ServerTable）。
public static class ZoneSource
{
    static readonly ServerTable<List<Zone>> table = new("/visitapi/zones", "no custom triggers", Parse, () => new List<Zone>());

    /// 启动时在后台先取一次，省得第一次进战局时卡在等网络。
    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} trigger zone(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: zone prefetch failed: " + e.GetBaseException().Message); }
    });

    /// 全部区域；还没取到时是空的
    public static List<Zone> All() => table.Get();

    public static List<Zone> For(string location) =>
        All().Where(z => z.AppliesTo(location)).ToList();

    /// 读服务端回的全部区域：一条坏了只跳过这一条，整个读不动读到多少算多少
    static List<Zone> Parse(string json)
    {
        var list = new List<Zone>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // SPT 把结果包在 {"data": …} 里；直接返回数组的情况也兜一下
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array)
            {
                Plugin.L.LogWarning("VisitAPI: /visitapi/zones did not return an array; ignoring.");
                return list;
            }
            foreach (var e in root.EnumerateArray())
            {
                // 一条坏了只跳过这一条：不然出错那条后面的区域（包括别的包的）全丢
                try { var z = Read(e); if (z != null) list.Add(z); }
                catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: zone {IdOf(e)} could not be read, skipped: {ex.GetBaseException().Message}"); }
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: /visitapi/zones could not be parsed: " + e.GetBaseException().Message);
        }
        return list;
    }

    /// 读一条区域 JSON（id 必填）。剧情提示（StoryHints）的地图 / 盒子 / 任务门 / 时段也是这个格式，借这里读。
    internal static Zone Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var id = Str(e, "id");
        if (string.IsNullOrEmpty(id)) return null;

        var z = new Zone
        {
            Id = id,
            Type = Str(e, "type") ?? "visit",
            Trader = Str(e, "trader"),
            Label = Str(e, "label"),
            Node = Str(e, "node"),
            HideoutArea = Str(e, "hideoutArea")
        };

        if (e.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
            foreach (var l in locs.EnumerateArray())
                if (l.ValueKind == JsonValueKind.String) z.Locations.Add(l.GetString());

        ReadPlace(e, z);

        if (e.TryGetProperty("hours", out var h) && h.ValueKind == JsonValueKind.Object)
        {
            z.HourFrom = NumOrNull(h, "from");
            z.HourTo = NumOrNull(h, "to");
        }

        if (e.TryGetProperty("requiresQuest", out var rq) && rq.ValueKind == JsonValueKind.Object)
        {
            z.RequiresQuestId = Str(rq, "id");
            z.RequiresConditionId = Str(rq, "condition");
            if (rq.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Array)
                foreach (var s in st.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String) z.RequiresQuestStatus.Add(s.GetString());
        }
        z.Stay = ReadStay(e, z.Type);
        ReadFlags(e, z);
        ReadOnce(e, z);
        z.Voice = ZoneVoice.Read(e);
        return z;
    }

    /// `position` / `size`（各 x/y/z，米）/ `rotation`（x/y/z/w，w 没写算 1；没写 = 不转）。
    static void ReadPlace(JsonElement e, Zone z)
    {
        (z.X, z.Y, z.Z) = Vec(e, "position");
        (z.SizeX, z.SizeY, z.SizeZ) = Vec(e, "size");
        if (!e.TryGetProperty("rotation", out var r) || r.ValueKind != JsonValueKind.Object) return;
        (z.RotX, z.RotY, z.RotZ) = Vec(e, "rotation");
        z.RotW = NumOrNull(r, "w") ?? 1f;
    }

    /// 读 `enter` / `auto` / `anywhere` / `quest: { action, id, var?, handIn? }`。
    /// ⚠️ `quest` 只认带 `action` 的：剧情提示（StoryHints）借这里读，它的 `quest` 是「任务门」、没有 action，不能当成任务动作。
    static void ReadFlags(JsonElement e, Zone z)
    {
        // `enter 0`（进图就做）要和「没写 enter」分开，所以记下有没有这一项；秒数留小数
        z.HasEnter = e.TryGetProperty("enter", out var enter) && enter.ValueKind == JsonValueKind.Number;
        z.EnterSeconds = z.HasEnter ? Math.Max(0f, (float)enter.GetDouble()) : 0f;
        z.Auto = e.TryGetProperty("auto", out var auto) && auto.ValueKind == JsonValueKind.True;
        z.Anywhere = e.TryGetProperty("anywhere", out var any) && any.ValueKind == JsonValueKind.True;
        if (!e.TryGetProperty("quest", out var q) || q.ValueKind != JsonValueKind.Object) return;
        var action = Str(q, "action");
        if (string.IsNullOrEmpty(action)) return;
        z.QuestAction = action.ToLowerInvariant();
        z.QuestId = Str(q, "id");
        z.QuestVar = Str(q, "var");
        z.QuestHandIn = q.TryGetProperty("handIn", out var h) && h.ValueKind == JsonValueKind.True;
    }

    /// 读 `once`（字符串 = 档案变量 id；写 `true` 不认）+ `onceQuests: [{ id, status: [...] }]`。
    static void ReadOnce(JsonElement e, Zone z)
    {
        z.OnceVar = Str(e, "once");
        if (z.OnceVar == null || !e.TryGetProperty("onceQuests", out var qs) || qs.ValueKind != JsonValueKind.Array) return;
        foreach (var q in qs.EnumerateArray())
        {
            var id = q.ValueKind == JsonValueKind.Object ? Str(q, "id") : null;
            if (string.IsNullOrEmpty(id)) continue;
            var statuses = new List<string>();
            if (q.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Array)
                foreach (var s in st.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String) statuses.Add(s.GetString());
            z.OnceQuests.Add((id, statuses));
        }
    }

    /// `stay` 对象 → 计时规则。没写 `stay` 但 type 是 "stay" 的也算计时区，全用默认值。
    static StayRule ReadStay(JsonElement e, string type)
    {
        var has = e.TryGetProperty("stay", out var st) && st.ValueKind == JsonValueKind.Object;
        if (!has) return string.Equals(type, "stay", StringComparison.OrdinalIgnoreCase) ? WithDefaultStatus(new StayRule()) : null;
        var rule = new StayRule
        {
            Seconds = Math.Max(1f, st.TryGetProperty("seconds", out var sec) && sec.ValueKind == JsonValueKind.Number ? (float)sec.GetDouble() : 120f),
            Quest = Str(st, "quest"),
            Caption = Str(st, "caption")
        };
        if (st.TryGetProperty("statuses", out var ss) && ss.ValueKind == JsonValueKind.Array)
            foreach (var s in ss.EnumerateArray())
                if (s.ValueKind == JsonValueKind.Number) rule.Statuses.Add((int)Math.Round(s.GetDouble()));
        if (st.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
            foreach (var ev in evs.EnumerateArray())
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                var spawn = Str(ev, "spawn");
                if (!string.IsNullOrEmpty(spawn)) rule.Events.Add(new StayEvent { At = Num(ev, "at"), Spawn = spawn });
            }
        return WithDefaultStatus(rule);
    }

    static StayRule WithDefaultStatus(StayRule rule)
    {
        if (rule.Statuses.Count == 0) rule.Statuses.Add(2);
        return rule;
    }

    static (float, float, float) Vec(JsonElement o, string key)
    {
        if (!o.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Object) return (0, 0, 0);
        return (Num(v, "x"), Num(v, "y"), Num(v, "z"));
    }

    static float Num(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : 0f;

    /// ⚠️ 数字一律按 double 读：`GetInt32` 遇到 21.5 / 6.0 / 2e1 都会抛。没写回 null。
    static float? NumOrNull(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : null;

    /// 日志里点名坏掉的那一条
    internal static string IdOf(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "(no id)";

    static string Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
