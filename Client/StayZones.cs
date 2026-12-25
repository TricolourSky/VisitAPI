using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EFT.Interactive;
using EFT.UI;
using UnityEngine;

namespace VisitAPI.Client;

/// 计时区（zones 里 `type: "stay"`，又叫「看门狗」）：玩家在盒子里连续待够 `stay.seconds` 秒，才对这个区域的触发器手动
/// TriggerEnter，让 VisitPlace 目标照原生的路打勾；计时中途可按 `stay.events` 到点刷兵（每局每条一次，清零后不重复）。
/// 出了盒子计时清零并提示；只在 `stay.quest` 处于 `stay.statuses` 时计时；倒计时显示在原生屏幕上方的绿色框（撤离倒计时那个）。
/// ⚠️ 盒子本身不能交给原生触发检测（RaidTriggers 放的时候就把碰撞盒关了），不然一走进来就打勾。
/// 联机：各人计各人的时；到点刷兵由房主刷，同一个区域的同一个事件一局只刷一次（谁先到点算谁的）。
static class StayZones
{
    sealed class Stay
    {
        public Zone Zone;
        public GameObject Go;
        public TriggerWithId Trigger;
        public float Since = -1f;
        public bool Done;
        public readonly HashSet<int> Fired = new();
    }

    /// 框架自带的文案键（服务端补了各语言）：没写 caption 时框上的字、出范围的提示。
    const string DefaultCaptionKey = "visitapi/stay/caption";
    const string LeftKey = "visitapi/stay/left";

    static readonly List<Stay> stays = new();
    /// 联机：这一局已经刷过的事件（区域 id + 第几个），和替队友的区域摆的量尺（区域 id → 盒子）
    static readonly HashSet<string> called = new(StringComparer.Ordinal);
    static readonly Dictionary<string, GameObject> marks = new(StringComparer.Ordinal);
    static Stay boxOwner;
    static BattleUIPanelExtraction box;
    static string boxText;

    /// RaidTriggers 放计时区时登记。
    public static void Add(Zone z, GameObject go, TriggerWithId trigger) =>
        stays.Add(new Stay { Zone = z, Go = go, Trigger = trigger });

    /// 出局 / 重放触发体时调。⚠️ 补的导航网格一起拆，不拆会带到下一局别的图。
    public static void Clear()
    {
        if (boxOwner != null) HideBox(boxOwner);
        stays.Clear();
        called.Clear();
        foreach (var go in marks.Values) if (go != null) UnityEngine.Object.Destroy(go);
        marks.Clear();
        ZoneNavPatch.Clear();
    }

    /// RaidWatcher 在战局里每 0.25 秒调；每个计时区各自 try/catch，出错就停掉这一个。
    public static void Tick(GameWorld world)
    {
        if (stays.Count == 0) return;
        var player = world?.MainPlayer;
        foreach (var s in stays)
        {
            if (s.Done) continue;
            try { Step(s, world, player); }
            catch (Exception e)
            {
                s.Done = true;
                HideBox(s);
                Plugin.L.LogWarning($"VisitAPI: stay timer {s.Zone.Id} failed and stopped: {e.GetBaseException().Message}");
            }
        }
    }

    static void Step(Stay s, GameWorld world, Player player)
    {
        var rule = s.Zone.Stay;
        if (s.Go == null || s.Trigger == null) { s.Done = true; return; }
        if (!Alive(player) || !QuestIn(world, rule)) { s.Since = -1f; HideBox(s); return; }
        if (!RaidTriggers.Contains(s.Go, player.Transform.position)) { Leave(s); return; }
        if (s.Since < 0f)
        {
            s.Since = Time.time;
            Plugin.L.LogInfo($"VisitAPI: stay timer {s.Zone.Id} started ({rule.Seconds:0} s).");
            // 区域里没有兵的导航网格就先补上（刷兵时算终点要用到），再提前生成兵；兵在房主那边，客机只要告诉他
            if (Room.Joined) Room.Ask("zone", "start\t" + s.Zone.Id);
            else
            {
                ZoneNavPatch.Ensure(s.Go, s.Zone.Id);
                WarmEvents(s.Zone, s.Fired, world);
            }
        }
        var t = Time.time - s.Since;
        FireEvents(s, world, player, t);
        if (t >= rule.Seconds) { Finish(s, player); return; }
        ShowBox(s, $"{Caption(rule)} {Clock(Mathf.CeilToInt(rule.Seconds - t))}");
    }

    static void Leave(Stay s)
    {
        if (s.Since >= 0f)
        {
            Notice(Text(LeftKey, "离开了警戒范围，计时重新开始"));
            Plugin.L.LogInfo($"VisitAPI: stay timer {s.Zone.Id}: player left after {Time.time - s.Since:0} s, timer reset.");
        }
        s.Since = -1f;
        HideBox(s);
    }

    /// 计时一开始就让还没触发的事件先生成兵的档案（档案大，等到点再生成会晚到）；每局每条只生成一次。
    static void WarmEvents(Zone z, HashSet<int> fired, GameWorld world)
    {
        var events = z.Stay.Events;
        for (var i = 0; i < events.Count; i++)
            if (fired?.Contains(i) != true) StorySpawns.Warm(world, events[i].Spawn);
    }

    static void FireEvents(Stay s, GameWorld world, Player player, float t)
    {
        var events = s.Zone.Stay.Events;
        for (var i = 0; i < events.Count; i++)
        {
            if (t < events[i].At || !s.Fired.Add(i)) continue;
            if (Room.Joined) { Room.Ask("zone", $"event\t{s.Zone.Id}\t{i}"); continue; }
            Call(s.Zone, i, world, player, s.Go);
        }
    }

    /// 到点刷兵：冲着 player。联机时别人先到点刷过了就不再刷
    static void Call(Zone z, int i, GameWorld world, Player player, GameObject area)
    {
        if (!called.Add(z.Id + "#" + i) && Room.Crowded) return;
        var ev = z.Stay.Events[i];
        Plugin.L.LogInfo($"VisitAPI: stay timer {z.Id} reached {ev.At:0} s, calling spawn '{ev.Spawn}'.");
        StorySpawns.Fire(world, ev.Spawn, area.transform.position, player, area);
    }

    /// 房主：队友的计时区开始计时（start：补路、先生成兵）/ 到了第几个事件（event）。区域自己这边多半没放（门是各人的），照区域表摆一个量尺
    internal static void FromMate(Player who, string[] f)
    {
        var world = Singleton<GameWorld>.Instance;
        var z = f.Length < 2 ? null : ZoneSource.For(world?.LocationId ?? "").Find(x => x.IsStay && x.Id == f[1]);
        if (z == null) return;
        if (!marks.TryGetValue(z.Id, out var area) || area == null) marks[z.Id] = area = RaidTriggers.Measure(z);
        if (f[0] == "start")
        {
            ZoneNavPatch.Ensure(area, z.Id);
            WarmEvents(z, null, world);
        }
        else if (f.Length > 2 && int.TryParse(f[2], out var i) && i >= 0 && i < z.Stay.Events.Count) Call(z, i, world, who, area);
    }

    static void Finish(Stay s, Player player)
    {
        s.Done = true;
        HideBox(s);
        s.Trigger.TriggerEnter(player);
        Plugin.L.LogInfo($"VisitAPI: stay timer {s.Zone.Id} done, zone trigger fired.");
        // 计时区带的字幕 / 语音在计时满那一刻播（ZoneVoice 那头只认这一下）
        try { ZoneVoice.Fire(s.Zone, "stay done"); }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: stay timer {s.Zone.Id}: zone voice failed: {e.GetBaseException().Message}"); }
    }

    static bool Alive(Player player)
    {
        try { return player != null && player.HealthController?.IsAlive == true; }
        catch { return false; }
    }

    /// 任务门：没写任务就一直计；写了就要在指定状态里（读法同 StorySpawns.QuestOk）。
    static bool QuestIn(GameWorld world, StayRule rule)
    {
        if (string.IsNullOrEmpty(rule.Quest)) return true;
        var quests = world?.MainPlayer?.Profile?.QuestsData;
        if (quests == null) return false;
        foreach (var q in quests)
            if (q != null && q.Id == rule.Quest) return rule.Statuses.Contains((int)q.Status);
        return false;
    }

    // ───────────────────────── 倒计时框 / 提示 ─────────────────────────

    /// 显示 / 更新绿色倒计时框：第一次走原生 Show（带淡入），之后只改字。
    static void ShowBox(Stay s, string text)
    {
        try
        {
            var current = MonoBehaviourSingleton<GameUI>.Instance?.BattleUiPanelExtraction;
            if (current == null) return;
            if (boxOwner != s || box == null || box.Pointer != current.Pointer || !current.gameObject.activeSelf)
            {
                current.Show(text);
                box = current;
                boxOwner = s;
                boxText = text;
                return;
            }
            if (text == boxText || current._extractionLabel == null) return;
            current._extractionLabel.text = text;
            boxText = text;
        }
        catch (Exception e) { WarnOnce("box", "could not show the stay countdown box: " + e.GetBaseException().Message); }
    }

    static void HideBox(Stay s)
    {
        if (boxOwner != s) return;
        boxOwner = null;
        boxText = null;
        try { if (box != null && box.gameObject.activeSelf) box.Close(); }
        catch (Exception e) { WarnOnce("box-hide", "could not hide the stay countdown box: " + e.GetBaseException().Message); }
    }

    static void Notice(string text)
    {
        try { NotificationManager.DisplayMessageNotification(text); }
        catch (Exception e) { WarnOnce("notice", "could not show the stay timer notice: " + e.GetBaseException().Message); }
    }

    static string Caption(StayRule rule) => Text(rule.Caption, Text(DefaultCaptionKey, "警戒中"));

    static string Clock(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";

    /// 文案键翻成当前语言；文案表里没有（Localized 原样还回键）就用 fallback。
    static string Text(string key, string fallback)
    {
        if (string.IsNullOrEmpty(key)) return fallback;
        try
        {
            var s = key.Localized();
            return string.IsNullOrEmpty(s) || s == key ? fallback : s;
        }
        catch { return fallback; }
    }

    static void WarnOnce(string what, string message) => Shared.WarnOnce("StayZones." + what, message);
}
