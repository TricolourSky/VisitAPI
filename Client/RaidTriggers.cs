using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using EFT.UI;
using Il2CppInterop.Runtime;
using UnityEngine;
using static VisitAPI.Client.Shared;   // InHours：时段门；IsTutorialMap：新手教程图

namespace VisitAPI.Client;

/// 在战局 / 藏身处里按自定义坐标放下触发体和交互点，由 RaidWatcher 进图时调 Spawn、每拍调各 Tick：
/// 任务触发区（走进去给任务目标打勾）、对话点（原生 RaidDialogEntryPoint，按 F 开对话）、任务动作区、计时区、放置区、藏身处对话点（并进原生菜单）。
/// ⚠️ 任务触发区挂 ExperienceTrigger（_experience = 0），不能换回 QuestTrigger（空壳，任务不打勾），见 MakeQuestTrigger。
/// ⚠️ 触发检测只通知 TriggerWithId（IPhysicsTrigger），同物体上的普通 MonoBehaviour 收不到 OnTriggerEnter。
/// ⚠️ 玩家出生就站在区域里时 Unity 不报「进入区域」，所以放完后要做一次补检（SpawnCheck）。
public static class RaidTriggers
{
    static readonly List<GameObject> Live = new();
    /// 这一局真放进世界的区域（动态地图照它标点，见 DynamicMapsLink）
    internal static readonly List<Zone> Placed = new();

    /// 进图时被任务门挡下的区域。不能丢：门会在局内打开（前一个任务刚完成、下一个任务才下发），丢了这一局就再也不出现。
    /// 时段门不进这里：进图判一次，不在时段的这一局不放（PlaceAtSpawn）。
    static readonly List<Zone> Pending = new();
    static float nextRecheck;
    /// 复查间隔（秒）
    const float RecheckInterval = 2f;

    static string currentLocation;
    static bool spawnChecked;
    /// 玩家拿到控制权了（出生补检做过了，见 SpawnCheck）。剧情提示窗（和新手教程图的队友）等的是这一刻
    internal static bool InControl => spawnChecked;

    static bool zonesLive;
    /// 触发区开始算数了：走进去做任务动作、区域字幕、走到就弹的对话点、出生就站在盒子里的补报都等这一刻。
    /// 普通地图 = 开打 ZonesDelay 秒后；新手教程图 / 藏身处 = 玩家能动了（InControl）
    internal static bool ZonesLive => zonesLive;
    /// 普通地图开打后再等这么久（秒）
    const float ZonesDelay = 2f;

    /// `enter N`（对话点 / 任务动作 / enter 盒子）从起点过了多少秒（还没到起点 = -1）：
    /// 战局 = 开打那一刻（AbstractGame.Status == Started）；新手教程图（起身动画）从出生补检（原生交还控制权）那一刻起；
    /// 藏身处 = 找到藏身处操作者（界面能操作了）那一刻起，还没找到时看出生补检
    internal static float SecondsInControl =>
        hideoutSince >= 0f ? Time.unscaledTime - hideoutSince
        : CountsFromSpawnCheck ? (spawnChecked ? Time.unscaledTime - controlAt : -1f)
        : startedAt >= 0f ? Time.unscaledTime - startedAt : -1f;
    static bool CountsFromSpawnCheck => missionControllerSeen || InHideoutWorld;
    static bool InHideoutWorld => string.Equals(currentLocation, "hideout", StringComparison.OrdinalIgnoreCase);
    /// 日志里说 `enter N` 是从哪一刻数的
    internal static string ClockText =>
        hideoutSince >= 0f ? "in the hideout" : CountsFromSpawnCheck ? "after the player got control" : "after the raid started";
    /// 藏身处找到操作者的时刻（FindHideoutOwner 记）；不在藏身处 / 还没找到 = -1
    static float hideoutSince = -1f;
    /// 战局开打的时刻（NoteStarted 记）；还没开打 = -1
    static float startedAt = -1f;
    /// 找藏身处操作者的下次扫描时刻（限到 1 秒一次，找不到时每帧扫全部资源太贵）
    static float ownerScanAt;
    static float placedAt;
    static Vector3 placedPlayerPos;
    static bool havePlacedPlayerPos;

    /// 补检兜底（秒）：条件都等不到也不能永远耗着（比如玩家在出生点挂机）
    const float SpawnCheckMaxWait = 180f;

    // 出生阶段的测量日志（Verbose 打开时才记）：出生后头 TraceWindow 秒，每 TraceInterval 秒记一条
    static float nextTrace;
    const float TraceInterval = 2f;
    const float TraceWindow = 60f;

    /// 进图 / 进藏身处时调：清上一局、按地图放这一局的区域。
    public static void Spawn(GameWorld world)
    {
        Clear();
        if (Room.Headless) return;   // 专用主机没有玩家：区域在各人自己的电脑上放
        var location = world?.LocationId;
        if (string.IsNullOrEmpty(location)) return;

        currentLocation = location;
        ExpectIntroIfTutorial(location);
        spawnChecked = false;
        zonesLive = false;
        placedAt = Time.unscaledTime;
        havePlacedPlayerPos = false;
        nextTrace = 0f;
        nextRecheck = 0f;

        var zones = ZoneSource.For(location);
        if (zones.Count == 0)
        {
            Plugin.L.LogInfo($"VisitAPI: no custom trigger zones for {location}.");
            return;
        }

        var made = 0;
        var dialogs = 0;
        foreach (var z in zones)
        {
            var placed = PlaceAtSpawn(z, world);
            if (placed == null) continue;
            made++;
            if (placed.Value) dialogs++;
        }
        Plugin.L.LogInfo($"VisitAPI: {made}/{zones.Count} zone(s) placed on {location} "
            + $"({dialogs} dialog point(s), {made - dialogs} quest trigger(s)"
            + (Deferred.Count > 0 ? $", {Deferred.Count} held until the trigger zones go live" : "")
            + (Timed.Count > 0 ? $", {Timed.Count} held until some seconds after the raid starts" : "")
            + (Pending.Count > 0 ? $", {Pending.Count} waiting for a quest gate to open" : "") + ").");
    }

    /// 进图放一个区域。放上了回「是不是对话点」；门没开 / 放失败的回 null
    static bool? PlaceAtSpawn(Zone z, GameWorld world)
    {
        // 时段门进图判一次：不在时段这局就不放，也不进 Pending
        if (!InTimeWindow(z, world))
        {
            Plugin.L.LogInfo($"VisitAPI: zone {z.Id} is outside its hours ({z.HourFrom}h-{z.HourTo}h), not placed this raid.");
            return null;
        }
        // 任务门没过的先记下来，局内每 2 秒复查，门一开就补放（见 Pending）
        if (!QuestGateMet(z, world, logWhy: true)) { Pending.Add(z); return null; }
        var go = Create(z);
        if (go == null) return null;
        if (z.IsDialogPoint) return true;
        // 任务动作：走进 / 到点 / 按 F 由 TriggerQuest 自己判（它的盒子只当量尺），不进下面的 Timed / Deferred
        if (z.HasQuestAction) return false;

        // ⚠️ `enter N秒` 的盒子进图时就建好、先关着，开打 N 秒后才打开并补报（TickTimed）。
        // 局中途才打勾的隐藏「完成即交」任务会停在可交，由 FinishOpened 补交。
        if (z.EnterSeconds > 0) { go.SetActive(false); Timed.Add((go, z)); return false; }

        // ⚠️ 人物出生就在里面的触发区域：先关着，等触发区开始算数（ZonesLive）再开、补报。
        // 开着的话，过场结束、人物被放到起身位置的那一下 Unity 自己会报一次「进入区域」，章节启动器就比原版提前触发；闸门只拦得住补检，拦不住这一下。
        var player = world.MainPlayer;
        if (player != null && Contains(go, player.Transform.position))
        {
            go.SetActive(false);
            Deferred.Add(go);
        }
        return false;
    }

    /// `enter N秒` 的区域：进图时已建好、关着（PlaceAtSpawn），从 SecondsInControl 数到点才打开。
    /// ⚠️ 盒子可能盖住整张图，打开时人已经在里面，Unity 不会报「进入区域」，所以当场补报一次（同出生补检）。
    /// RaidWatcher 的 TickRaid 每 0.25 秒调；开头顺带记开打那一刻、看人走进普通任务盒子。
    public static void TickTimed(GameWorld world)
    {
        NoteStarted();
        if (world?.MainPlayer == null) return;
        WatchPlainBoxes(world.MainPlayer);
        // 补交单独兜住：它抛错不能让下面到点的 `enter N` 盒子这一拍不开
        try { FinishOpened(world); }
        catch (Exception e) { Shared.WarnOnce("finish-opened", "handing in finish-on-arrival quests failed: " + e.GetBaseException().Message); }
        var since = SecondsInControl;
        if (since < 0f) return;
        for (var i = Timed.Count - 1; i >= 0; i--)
        {
            var (go, z) = Timed[i];
            if (since < z.EnterSeconds) continue;
            Timed.RemoveAt(i);
            if (go == null) continue;
            go.SetActive(true);
            var fired = FireIfInside(go, world.MainPlayer);
            if (fired) AwaitFinish.Add((z.Id, Time.unscaledTime + FinishWait));
            Plugin.L.LogInfo($"VisitAPI: zone {z.Id} opened {z.EnterSeconds:0.#}s {ClockText}"
                + (fired ? ", player is inside, fired it." : "."));
        }
    }

    /// 第一次看到原生战局开打（AbstractGame.Status == Started）就记下来；藏身处不用
    static void NoteStarted()
    {
        if (startedAt >= 0f || InHideoutWorld || currentLocation == null) return;
        try { if (!Singleton<AbstractGame>.Instantiated || Singleton<AbstractGame>.Instance.Status != GameStatus.Started) return; }
        catch { return; }
        startedAt = Time.unscaledTime;
        Plugin.L.LogInfo($"VisitAPI: the raid started {startedAt - placedAt:0.0}s after the zones were placed; `enter N` counts from here"
            + (missionControllerSeen ? " except on the tutorial map, which waits for the get-up animation." : "."));
    }

    /// 人走进普通任务盒子（MakeQuestTrigger 放的；不含对话点 / 计时区 / placeitem / `enter N` 盒子）那一刻也要补交
    /// （「走进来章节开始」的启动器局中途打勾同样停在可交）。每 0.25 秒看一次，第一次在里面就登记 AwaitFinish 交给 FinishOpened。
    /// 关着的盒子不算，原生也不认那种「走进去」。
    static void WatchPlainBoxes(Player player)
    {
        if (Plain.Count == 0 || SecondsInControl < 0f) return;
        var pos = player.Transform.position;
        foreach (var (go, box, z) in Plain)
        {
            if (go == null || box == null || !go.activeSelf || !box.enabled || WalkedIn.Contains(z.Id) || !Contains(go, box, pos)) continue;
            WalkedIn.Add(z.Id);
            AwaitFinish.Add((z.Id, Time.unscaledTime + FinishWait));
            if (Plugin.Verbose.Value) Plugin.L.LogInfo($"VisitAPI: player is inside zone {z.Id}, watching for a finish-on-arrival quest to hand in.");
        }
    }

    /// ⚠️ 原生只在开局那一刻替「隐藏 + 完成即交」的任务（章节启动器）交；局中途才打勾的停在「可交」，要等撤离服务端才交，章节就开不了。
    /// `enter N秒` 的盒子和人局中途走进的普通盒子正是这种情况，所以盒子打开 / 人走进去后 FinishWait 秒内，被它打勾、
    /// 停在可交的「完成即交」任务由这里调原生 FinishQuest 交一次。每个任务一局只交一次
    static void FinishOpened(GameWorld world)
    {
        if (AwaitFinish.Count == 0) return;
        var qc = world.MainPlayer.QuestController;
        var client = qc?.TryCast<EFT.Quests.QuestControllerClient>();
        var quests = world.MainPlayer.Profile?.QuestsData;
        for (var i = AwaitFinish.Count - 1; i >= 0; i--)
        {
            var (zone, until) = AwaitFinish[i];
            if (Time.unscaledTime > until) { AwaitFinish.RemoveAt(i); continue; }
            if (client == null || quests == null) continue;
            foreach (var data in quests)
            {
                var q = data == null || HandedIn.Contains(data.Id) ? null : qc.Quests?.GetConditional(data.Id);
                if (q?.Template == null || !q.Template.InstantComplete || q.QuestStatus != EFT.Quests.EQuestStatus.AvailableForFinish || !TargetsZone(q, zone)) continue;
                HandedIn.Add(data.Id);
                try { client.FinishQuest(q, false); Plugin.L.LogInfo($"VisitAPI: zone {zone}: quest {data.Id} stopped at hand-in mid-raid, handed it in."); }
                catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: zone {zone}: handing in quest {data.Id} failed: {e.GetBaseException().Message}"); }
            }
        }
    }

    /// 这条任务有没有一个「到达某处」目标指着这个盒子
    static bool TargetsZone(EFT.Quests.Quest q, string zone)
    {
        foreach (var kv in q.ProgressCheckers)
            if (kv.Key?.TryCast<EFT.Quests.ConditionVisitPlace>()?.target == zone) return true;
        return false;
    }

    /// 进图时人物已经在里面、要等触发区开始算数才打开的区域（见 PlaceAtSpawn）
    static readonly List<GameObject> Deferred = new();

    /// `enter N秒` 的区域：进图就建好、关着，开打 N 秒后才打开，见 TickTimed
    static readonly List<(GameObject Go, Zone Zone)> Timed = new();
    /// 刚打开的 `enter N秒` 盒子 / 人刚走进的普通盒子：等着交被它打勾、停在可交的「完成即交」任务（盒子 id → 等到几时），见 FinishOpened
    static readonly List<(string Zone, float Until)> AwaitFinish = new();
    /// 普通任务盒子（MakeQuestTrigger 放的，不含 `enter N`），见 WatchPlainBoxes
    static readonly List<(GameObject Go, BoxCollider Box, Zone Zone)> Plain = new();
    /// 这一局人已经走进过的普通盒子（只登记一次补交）
    static readonly HashSet<string> WalkedIn = new();
    /// 这一局插件已经替它交过的任务（只交一次）
    static readonly HashSet<string> HandedIn = new();
    /// 补交等待窗口（秒）
    const float FinishWait = 5f;
    /// 玩家拿到控制权（出生补检）的时刻；新手教程图（和还没找到操作者的藏身处）的 `enter N秒` 从这里起数
    static float controlAt;

    /// 点在不在盒子里（按碰撞盒尺寸算，盒子关着也能算 —— 计时区就是关着的；盒子转了也对）
    internal static bool Contains(GameObject go, Vector3 point) => Contains(go, go.GetComponent<BoxCollider>(), point);

    static bool Contains(GameObject go, BoxCollider box, Vector3 point)
    {
        if (box == null) return false;
        var local = go.transform.InverseTransformPoint(point) - box.center;
        var half = box.size * 0.5f;
        return Mathf.Abs(local.x) <= half.x && Mathf.Abs(local.y) <= half.y && Mathf.Abs(local.z) <= half.z;
    }

    /// 区域的旋转（摆盒子用）；全 0 的坏数据当不转
    internal static Quaternion RotationOf(Zone z)
    {
        if (z.RotX * z.RotX + z.RotY * z.RotY + z.RotZ * z.RotZ + z.RotW * z.RotW < 1e-6f) return Quaternion.identity;
        return new Quaternion(z.RotX, z.RotY, z.RotZ, z.RotW);
    }

    /// 点在不在区域的盒子里，不用先放物体（剧情提示用）：中心 = 坐标、边长 = size，有旋转就转回盒子自己的方向再比
    internal static bool InsideBox(Zone z, Vector3 p)
    {
        var d = new Vector3(p.x - z.X, p.y - z.Y, p.z - z.Z);
        if (z.RotX != 0f || z.RotY != 0f || z.RotZ != 0f) d = Quaternion.Inverse(RotationOf(z)) * d;
        return Math.Abs(d.x) <= z.SizeX * 0.5f && Math.Abs(d.y) <= z.SizeY * 0.5f && Math.Abs(d.z) <= z.SizeZ * 0.5f;
    }

    /// 时段门 + 任务门都过了吗（剧情提示的 `if 任务=状态` 也用这一套）。logWhy 只在进图那一次传 true：复查每 2 秒判一遍，记日志会刷屏
    internal static bool GatesOpen(Zone z, GameWorld world, bool logWhy = false) =>
        InTimeWindow(z, world) && QuestGateMet(z, world, logWhy);

    /// 局内复查：把 Pending 里任务门已经开了的区域补放进世界。RaidWatcher 的 TickRaid 每 0.25 秒调，这里自己按 RecheckInterval 限流。
    /// 只看任务门（进 Pending 的都已过进图那次时段判断）。普通任务盒子补放后照进图那套走（PlaceLate）；其余照旧放下就完
    public static void Recheck(GameWorld world)
    {
        if (Pending.Count == 0 || Time.unscaledTime < nextRecheck) return;
        nextRecheck = Time.unscaledTime + RecheckInterval;

        // 倒着走：边判边从列表里摘
        for (var i = Pending.Count - 1; i >= 0; i--)
        {
            var z = Pending[i];
            if (!QuestGateMet(z, world, logWhy: false)) continue;
            Pending.RemoveAt(i);
            var go = Create(z);
            if (go == null) continue;
            Plugin.L.LogInfo($"VisitAPI: gate opened for zone {z.Id}, placed it mid-raid.");
            if (IsPlainBox(z)) PlaceLate(z, go, world);
        }
    }

    /// 照区域的位置、朝向、大小摆一个只当量尺的盒子（碰撞关着、什么都不挂；谁摆谁拆）。联机时房主替队友的计时区摆
    internal static GameObject Measure(Zone z)
    {
        var go = new GameObject();
        go.hideFlags = HideFlags.HideAndDontSave;
        go.transform.position = new Vector3(z.X, z.Y, z.Z);
        go.transform.rotation = RotationOf(z);
        var box = go.AddComponent<BoxCollider>();
        box.isTrigger = true;
        box.enabled = false;
        box.size = new Vector3(z.SizeX > 0 ? z.SizeX : 1f, z.SizeY > 0 ? z.SizeY : 1f, z.SizeZ > 0 ? z.SizeZ : 1f);
        return go;
    }

    /// 普通任务盒子（走 MakeQuestTrigger 的那种：不是对话点 / 任务动作 / 计时区 / 放置区）
    static bool IsPlainBox(Zone z) =>
        !z.IsDialogPoint && !z.HasQuestAction && !z.IsStay && !string.Equals(z.Type, "placeitem", StringComparison.OrdinalIgnoreCase);

    /// 局中途补放的普通任务盒子照 PlaceAtSpawn 那套：`enter N` 先关着、到点由 TickTimed 打开并补报；
    /// 人已经在盒子里的，触发区还没算数就先关着等 OpenZones，已经算数就当场补报一次（Unity 不报）并登记补交
    static void PlaceLate(Zone z, GameObject go, GameWorld world)
    {
        if (z.EnterSeconds > 0) { go.SetActive(false); Timed.Add((go, z)); return; }
        var player = world?.MainPlayer;
        if (player == null || !Contains(go, player.Transform.position)) return;
        if (!zonesLive) { go.SetActive(false); Deferred.Add(go); return; }
        if (!FireIfInside(go, player)) return;
        WalkedIn.Add(z.Id);
        AwaitFinish.Add((z.Id, Time.unscaledTime + FinishWait));
        Plugin.L.LogInfo($"VisitAPI: zone {z.Id}: the player is already inside, fired it.");
    }

    /// 建区域的物体、按种类挂组件、放进世界；放不下回 null
    static GameObject Create(Zone z)
    {
        GameObject go = null;
        try
        {
            go = new GameObject();
            go.hideFlags = HideFlags.HideAndDontSave;
            go.transform.position = new Vector3(z.X, z.Y, z.Z);
            // 盒子照区域的 rotation 摆；对话点 / 按 F 的点是挪到准星前的小方块，不转（转了抬高的 1.7 米会歪）
            if (!z.IsDialogPoint && !IsPressPoint(z)) go.transform.rotation = RotationOf(z);
            // ⚠️ 先 SetActive(false) 再挂组件：禁用状态下 Awake 不会跑，等字段填好再启用。
            // RaidDialogEntryPoint 的 Awake 依赖那些字段，顺序反了会出事。
            go.SetActive(false);

            var box = go.AddComponent<BoxCollider>();
            box.size = new Vector3(
                z.SizeX > 0 ? z.SizeX : 1f,
                z.SizeY > 0 ? z.SizeY : 1f,
                z.SizeZ > 0 ? z.SizeZ : 1f);

            if (!Make(go, box, z)) { UnityEngine.Object.Destroy(go); return null; }

            go.SetActive(true);
            Live.Add(go);
            Placed.Add(z);
            ZoneVoice.Placed(z, go);   // 带字幕的区域登记走进播 /「使用」点（没有 subtitles 的直接返回）
            if (Plugin.Verbose.Value) Plugin.L.LogInfo("VisitAPI: placed " + z);
            return go;
        }
        catch (Exception e)
        {
            if (go != null) UnityEngine.Object.Destroy(go);
            Plugin.L.LogWarning($"VisitAPI: zone {z.Id} could not be placed: {e.GetBaseException().Message}");
            return null;
        }
    }

    /// 按区域的种类挂组件。藏身处的任务动作和对话点同一套：并进区域菜单 / `auto` 走到就做 / `enter N` 到点就做
    static bool Make(GameObject go, BoxCollider box, Zone z)
    {
        if (z.IsHideout && (z.IsDialogPoint || z.HasQuestAction)) return MakeHideoutDialogPoint(go, box, z);
        if (z.IsDialogPoint) return MakeDialogPoint(go, box, z);
        if (z.HasQuestAction) return MakeQuestActionPoint(go, box, z);
        if (z.IsStay) return MakeStayZone(go, box, z);
        return string.Equals(z.Type, "placeitem", StringComparison.OrdinalIgnoreCase)
            ? MakePlaceItemTrigger(go, box, z)
            : MakeQuestTrigger(go, box, z);
    }

    /// 对话点碰撞体边长（米）。⚠️ 故意做得很小，理由见 AddEntryPoint
    const float DialogColliderSize = 0.5f;
    /// 对话点默认提示语的文案键，服务端 LocaleInjector 自带各语言的文字（对话 / Talk / 話す / Поговорить）
    const string DefaultTalkKey = "visitapi/dialog/talk";
    /// 碰撞体相对坐标点抬高多少（米）：坐标记的是脚底，抬到眼睛高度才自然落在准星上
    const float DialogColliderHeight = 1.7f;

    /// 对话点：原生 RaidDialogEntryPoint，走近按 F 开对话
    static bool MakeDialogPoint(GameObject go, BoxCollider box, Zone z) => AddEntryPoint(go, box, z, z.Trader, press: false);

    /// 战局里没写 `auto`、也不是 `enter N` / 没坐标的任务动作区，要对着按 F 才做：和对话点同一个原生入口、同一套「走近 + 面朝」，
    /// 提示字 = 区域 label（没写用「对话」）；按下去由 TriggerQuest 的 PressPatch 截住、不开对话，做任务动作。
    /// 截 F 的补丁没挂上就退回「走进去就做」（不能让 F 开出一段对话）。
    static bool MakePressPoint(GameObject go, BoxCollider box, Zone z) => AddEntryPoint(go, box, z, QuestTrader(z), press: true);

    /// 战局里要按 F 的任务动作区（见 MakePressPoint）
    static bool IsPressPoint(Zone z) => z.HasQuestAction && !z.IsHideout && !z.Auto && !z.EnterTimed && TriggerQuest.PressPatched;

    /// 按 F 点挂哪个商人：这条任务的商人（原生出「按 F」不读商人，给个真商人只是和对话点一致）；拿不到给空
    static string QuestTrader(Zone z)
    {
        try
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            return world?.MainPlayer?.QuestController?.Quests?.GetConditional(z.QuestId)?.Template?.TraderId ?? "";
        }
        catch { return ""; }
    }

    /// 给 go 挂原生 RaidDialogEntryPoint 并登记成对话点（press = 按 F 的任务动作点）
    static bool AddEntryPoint(GameObject go, BoxCollider box, Zone z, string trader, bool press)
    {
        // ⚠️ 层必须是 22（Interactive），碰撞体 isTrigger = false（要被瞄到，不是走进去）；层不对屏幕上什么提示都不出
        box.isTrigger = false;
        go.layer = LayerMask.NameToLayer("Interactive");

        // ⚠️ 不能用区域尺寸当碰撞体：区域尺寸（如 6 米）是给「走进去触发」用的；对话点是瞄准按 F，
        // 盒子一大人就站在它内部，而 Unity 射线从碰撞体内部出发打不中它，屏幕上什么都不出。
        // 碰撞体做成小目标，能从多远交互交给 _interactionDistance 管。
        box.size = new Vector3(DialogColliderSize, DialogColliderSize, DialogColliderSize);
        box.center = new Vector3(0f, DialogColliderHeight, 0f);

        var ep = go.AddComponent(Il2CppType.Of<RaidDialogEntryPoint>())?.TryCast<RaidDialogEntryPoint>();
        if (ep == null)
        {
            Plugin.L.LogWarning($"VisitAPI: zone {z.Id}: could not add RaidDialogEntryPoint, skipped.");
            return false;
        }

        // TraderId / EntryPoint 是只读 getter，要设底下的字段
        ep._traderId = trader;
        ep._pointId = z.Id;
        ep._entryPoint = EFT.Dialogs.EDialogEntryPoint.InRaid;
        ep._isEnabled = true;
        ep._alwaysAvailable = true;
        // ⚠️ 没写提示语的用框架自带的「对话 / Talk」。不设的话原生默认键 dialog/entrypoint/common/actionname
        // 在文案表里没有，会原样显示成那串英文
        ep._actionNameLocaleKey = string.IsNullOrEmpty(z.Label) ? DefaultTalkKey : z.Label;

        // 区域尺寸在这里的用途是「能从多远按 F」，不是碰撞体大小
        var reach = Mathf.Max(1f, Mathf.Max(z.SizeX, z.SizeZ) * 0.5f);
        ep._interactionDistance = reach;
        ep._interactionDistanceSqr = reach * reach;
        // 走到就弹（`auto`）/ 到点就弹（`enter N`）的点不出按 F 提示：碰撞体关掉，准星永远对不上它；开对话由 TriggerAuto 替玩家按
        if (z.Auto || z.EnterTimed) box.enabled = false;
        DialogPoints.Add(new DialogPoint { Go = go, Box = box, Zone = z, Home = go.transform.position, Reach = reach, Ep = ep, Press = press });
        return true;
    }


    // ───────────── 藏身处对话点：并进区域的交互菜单 ─────────────

    /// 藏身处对话点：玩家在点附近、正对着区域（原生菜单已显示）时，往 HideoutPlayerOwner.AvailableInteractionState 里加一项，
    /// 点了就 MainMenuShowOperation.ShowTraderDialogScreen 开对话。
    /// ⚠️ 不用原生 HideoutDialogEntryPoint：藏身处加载时原生给所有入口跑 Init，按 _dialogueOwner 枚举反查商人，
    /// 自定义商人没有枚举值，_traderId 被清空、入口被禁用；而且原生入口「可用」要商人发来的对话邀请，不看任务状态。
    sealed class HideoutPoint
    {
        public Zone Zone;
        public Vector3 Position;
        public float Reach;
        /// 地点写的是区域名（Security / RestSpace / IntelligenceCenter…）就按区域判，见 Near
        public EAreaType? Area;
        public bool Shown;
        public int NativeSeenFrame = -1;
        public bool GateLogged;
        public bool Announced;
    }

    static readonly List<HideoutPoint> HideoutPoints = new();
    static HideoutPlayerOwner hideoutOwner;

    static bool MakeHideoutDialogPoint(GameObject go, BoxCollider box, Zone z)
    {
        box.enabled = false;   // 只当坐标记号，不参与任何射线
        HideoutPoints.Add(new HideoutPoint
        {
            Zone = z,
            Position = go.transform.position,
            Reach = Mathf.Max(1f, Mathf.Max(z.SizeX, z.SizeZ) * 0.5f),
            Area = Enum.TryParse<EAreaType>(z.HideoutArea, true, out var area) ? area : null
        });
        return true;
    }

    /// 这个点现在该不该并进菜单：地点写的是区域名时按区域判（屏幕上的原生菜单是这块区域的就并，坐标不看，
    /// 区域名写法的点坐标常是 (0, 0, 0)，按坐标永远出不来）；不是区域名才按坐标判。
    static bool Near(HideoutPoint p, Vector3 pos, EAreaType? menuArea) =>
        p.Area.HasValue ? menuArea == p.Area : Vector3.Distance(pos, p.Position) <= p.Reach;

    /// 屏幕上的原生菜单属于哪块区域（先后照 HideoutPlayerOwner.InteractionsChangedHandler）：
    /// 准星对着的物件 → 放物品的区 → 撤离点 → 人站进的那块区域。准星对着区域的碰撞体（HideoutInteractionTrigger）就是那块区域；
    /// 对着别的物件、放物品区、撤离点时菜单是别人的，给 null。
    static EAreaType? MenuArea(Player player)
    {
        try
        {
            var looked = player.InteractableObject;
            if (looked != null) return looked.TryCast<EFT.Hideout.HideoutInteractionTrigger>()?.Area?.Data?.Template?.Type;
            if (player.PlaceItemZone != null || player.ExfiltrationPoint != null) return null;
            return hideoutOwner?.HideoutArea?.Data?.Template?.Type;
        }
        catch { return null; }
    }

    /// 每帧：在点附近且门开着 → 把我们的选项并进原生菜单；否则撤掉。
    /// 先看人在不在点跟前、再判门（门要扫档案的任务表，不能每帧对每个点都判）；撤选项用不着判门
    static void TickHideout(GameWorld world)
    {
        // 只在藏身处找操作者（战局里没有，别每帧扫）；一个点都没放（门全关着）也要找：藏身处的 `enter N` 从找到那一刻起数
        if (world?.MainPlayer == null || !InHideoutWorld) return;
        if (hideoutOwner == null && !FindHideoutOwner()) return;
        if (HideoutPoints.Count == 0) return;

        var pos = world.MainPlayer.Transform.position;
        var menuArea = MenuArea(world.MainPlayer);
        foreach (var p in HideoutPoints)
        {
            // 任务动作这次进藏身处已经做过了：菜单里不再出（下次进藏身处再看门）
            if (TriggerQuest.IsDone(p.Zone)) { MenuHide(p); continue; }
            var near = Near(p, pos, menuArea);
            // 自动的点（`auto` 走到就做 / `enter N` 进藏身处 N 秒后在哪都做）：不往菜单里加选项，到了直接做（TriggerAuto）
            if (p.Zone.Auto || p.Zone.EnterTimed) { TickHideoutAuto(p, near, world); continue; }
            if (near && HideoutOpen(p, world)) MenuShow(p); else MenuHide(p);
        }
    }

    /// 藏身处点的门：任务门开着，而且不是「只触发一次、用过了、对话里也没有能推进的步骤了」（TriggerOnce）。关着时第一次记一句原因
    static bool HideoutOpen(HideoutPoint p, GameWorld world)
    {
        var why = p.Zone.HasQuestGate && !GatesOpen(p.Zone, world) ? "quest not in the required state"
            : TriggerOnce.Hidden(p.Zone, world) ? "it is once-only and was used, its dialogue has no quest step left" : null;
        if (why == null) { p.GateLogged = false; return true; }
        if (!p.GateLogged) { Plugin.L.LogInfo($"VisitAPI: hideout dialog point {p.Zone.Id}: {why}, option withheld."); p.GateLogged = true; }
        return false;
    }

    /// 找藏身处的操作者（并选项的原生菜单在它身上）。找到那一刻 = 藏身处界面能操作了，藏身处的 `enter N` 从这里起数（见 SecondsInControl）。
    /// 找不到时最多 1 秒扫一次
    static bool FindHideoutOwner()
    {
        if (Time.unscaledTime < ownerScanAt) return false;
        ownerScanAt = Time.unscaledTime + 1f;
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<HideoutPlayerOwner>()))
        {
            var po = o.TryCast<HideoutPlayerOwner>();
            if (po != null && po.gameObject.activeInHierarchy) { hideoutOwner = po; break; }
        }
        if (hideoutOwner == null) return false;
        hideoutSince = Time.unscaledTime;
        return true;
    }

    /// 藏身处自动的点：到点（`enter N`）/ 走到（`auto`）就直接做「点菜单」那一下（开对话 / 做任务动作），一次进藏身处只做一次。到了才判门
    static void TickHideoutAuto(HideoutPoint p, bool near, GameWorld world)
    {
        var due = p.Zone.EnterTimed ? TriggerAuto.EnterReady(p.Zone) : near;
        if (!TriggerAuto.HideoutDue(p.Zone, due) || !HideoutOpen(p, world)) return;
        TriggerAuto.MarkHideout(p.Zone);
        Fire(p);
    }

    static string MenuLabel(Zone z)
    {
        var key = string.IsNullOrEmpty(z.Label) ? DefaultTalkKey : z.Label;
        try { return key.Localized(); } catch { return key; }
    }

    static bool HasAction(AvailableInteractionState state, string name)
    {
        var list = state?.Actions;
        if (list == null) return false;
        for (var i = 0; i < list.Count; i++) if (list[i] != null && list[i].Name == name) return true;
        return false;
    }

    /// 并进原生菜单。原生菜单没显示（玩家没对着区域）就什么都不做。
    static void MenuShow(HideoutPoint p)
    {
        var state = hideoutOwner.AvailableInteractionState;
        var current = state.Value;
        var name = MenuLabel(p.Zone);
        if (current?.Actions == null || current.Actions.Count == 0) { p.NativeSeenFrame = -1; p.Shown = false; return; }
        if (HasAction(current, name)) { p.Shown = true; return; }
        // ⚠️ 原生菜单刚出现那一帧别碰：等一帧，免得和原生自己的赋值打架
        if (p.NativeSeenFrame < 0) { p.NativeSeenFrame = Time.frameCount; return; }
        if (Time.frameCount <= p.NativeSeenFrame) return;

        var merged = new AvailableInteractionState();
        for (var i = 0; i < current.Actions.Count; i++) merged.Actions.Add(current.Actions[i]);
        var point = p;
        var action = new InteractionAction
        {
            Name = name,
            Action = DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(new Action(() => Fire(point)))
        };
        merged.Actions.Add(action);
        merged.DefaultSelected();
        state.Value = merged;
        p.Shown = true;
        if (!p.Announced) { Plugin.L.LogInfo($"VisitAPI: hideout dialog point {p.Zone.Id}: '{name}' added to the area menu."); p.Announced = true; }
    }

    static void MenuHide(HideoutPoint p)
    {
        p.NativeSeenFrame = -1;
        if (!p.Shown || hideoutOwner == null) { p.Shown = false; return; }
        p.Shown = false;
        var state = hideoutOwner.AvailableInteractionState;
        var current = state.Value;
        var name = MenuLabel(p.Zone);
        if (!HasAction(current, name)) return;
        var rest = new AvailableInteractionState();
        for (var i = 0; i < current.Actions.Count; i++)
            if (current.Actions[i] != null && current.Actions[i].Name != name) rest.Actions.Add(current.Actions[i]);
        if (rest.Actions.Count == 0) { state.Value = null; return; }
        rest.DefaultSelected();
        state.Value = rest;
    }

    /// 玩家选了我们的选项：开对话，第一屏从这个点的节点开始（DialogStartPatches.Expect）。
    /// 任务动作的点不开对话，只做原生的接 / 交 / 写变量
    static void Fire(HideoutPoint p)
    {
        if (p.Zone.HasQuestAction) { MenuHide(p); TriggerQuest.Act(p.Zone, "hideout"); return; }
        try
        {
            MenuHide(p);
            DialogStartPatches.Expect(p.Zone.Id);
            if (!TarkovApplication.Exist(out var app) || app?._menuOperation == null)
            {
                Plugin.L.LogWarning($"VisitAPI: hideout dialog point {p.Zone.Id}: no menu operation, cannot open the dialogue.");
                return;
            }
            // ⚠️ 用 MongoID 的字符串隐式转换；new MongoID(string) 的重载含 BitPacking 类型，要多引一个程序集
            MongoID traderId = p.Zone.Trader;
            app._menuOperation.ShowTraderDialogScreen(traderId, new Il2CppSystem.Nullable<MongoID>(), null);
            TriggerOnce.Opened(p.Zone);   // 只触发一次的点：对话框关掉时判要不要记
            Plugin.L.LogInfo($"VisitAPI: hideout dialog point {p.Zone.Id}: dialogue opened.");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"VisitAPI: hideout dialog point {p.Zone.Id}: opening the dialogue failed: {e.GetBaseException().Message}");
        }
    }

    /// 进了藏身处、找到操作者后再等这么久（秒）才替聊天邀请「回复」开对话（界面刚能操作的那一下别抢）
    const float InviteSettle = 1f;

    /// 聊天邀请「回复」进藏身处（InviteHideout）：这次进藏身处放好了这个点、门开着、藏身处已经能操作了 → true。
    /// 坐标点给出坐标（要把人带到跟前）；按区域名写的、坐标全 0 的给 null（不传送，人在哪就在哪开）
    internal static bool HideoutPointReady(string zoneId, GameWorld world, out Vector3? position)
    {
        position = null;
        if (hideoutSince < 0f || Time.unscaledTime - hideoutSince < InviteSettle) return false;
        var p = OpenPoint(zoneId, world);
        if (p == null) return false;
        if (!p.Area.HasValue && p.Position != Vector3.zero) position = p.Position;
        return true;
    }

    /// 替聊天邀请「回复」做「点菜单」那一下（开这个点的对话，同玩家自己点）。这次进藏身处没有这个点（或门都关着）回 false
    internal static bool FireHideoutZone(string zoneId, GameWorld world)
    {
        var p = OpenPoint(zoneId, world);
        if (p == null) return false;
        Fire(p);
        return true;
    }

    /// 这个 id 的点里第一个任务门开着的（同一个 id 可以有几个盒子，各有各的门）；都关着 / 没有回 null
    static HideoutPoint OpenPoint(string zoneId, GameWorld world)
    {
        foreach (var p in HideoutPoints)
            if (p.Zone.Id == zoneId && (!p.Zone.HasQuestGate || GatesOpen(p.Zone, world))) return p;
        return null;
    }

    // ───────────── 对话点：走近 + 面朝 ─────────────

    /// 局内的对话点。判定是镜头离坐标 ≤ Reach 米、水平方向大致朝着它（Facing），不管上下瞄哪儿；
    /// 满足时 TickDialogPoints 把交互碰撞体挪到准星正前方（原生交互射线一定打得到，弹原生「按 F」、开原生对话），否则放回原处。
    /// ⚠️ 不能只靠瞄那个小方块：坐标常是站在那儿的镜头位置，再往上加 1.7 米方块就悬在头顶三米多、互动没了；挪到准星前脚底 / 镜头坐标都能用。
    sealed class DialogPoint
    {
        public GameObject Go;
        public BoxCollider Box;
        public Zone Zone;
        /// .dlg 里写的那个坐标
        public Vector3 Home;
        /// 镜头离坐标点多近算「到了」：区域半径（`r3` → 3 米）
        public float Reach;
        /// 现在是不是贴在准星前面
        public bool Offered;
        /// 「玩家走到附近了」只记一次
        public bool Approached;
        /// 门关上（任务状态变了）只记一次
        public bool GateClosedLogged;
        /// 原生对话入口（走到就弹的点要替玩家按它那一下，见 TriggerAuto）
        public RaidDialogEntryPoint Ep;
        /// 不是对话点，是按 F 做任务动作的点（见 MakePressPoint）
        public bool Press;
    }

    static readonly List<DialogPoint> DialogPoints = new();
    /// 朝向容差半径：容差 = atan(1.2 / 水平距离)
    const float LookRadius = 1.2f;
    /// 挪到准星前多远（米）：比交互距离近得多，又不至于贴脸穿进镜头
    const float HoldDistance = 0.6f;

    /// 这个 id 是不是本局我们放的对话点（DialogStartPatches 用来分辨原生的对话点）
    public static bool IsDialogPoint(string pointId) => DialogPointZone(pointId) != null;

    /// 这个原生入口是不是我们按 F 的任务动作点（按指针认）；是就回它的区域（TriggerQuest 截 F 用）
    internal static Zone PressZone(RaidDialogEntryPoint ep)
    {
        if (ep == null) return null;
        foreach (var p in DialogPoints) if (p.Press && p.Ep != null && p.Ep.Pointer == ep.Pointer) return p.Zone;
        return null;
    }

    /// 按 F 要开的是我们的对话点（按指针认），而它门关着 / 只触发一次用过了 → true，不开对话（TriggerQuest 的 PressPatch 截住）。
    /// 收回去的小方块还在原处（PutBack），直接瞄着它也按得到 F；出不出提示照旧，只拦开对话这一下
    internal static bool DialogWithheld(RaidDialogEntryPoint ep, bool quiet = false)
    {
        if (ep == null) return false;
        foreach (var p in DialogPoints)
        {
            if (p.Press || p.Ep == null || p.Ep.Pointer != ep.Pointer) continue;
            GameWorld world = null;
            try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
            if (!Closed(p, world)) return false;
            if (!quiet) Plugin.L.LogInfo($"VisitAPI: dialog point {p.Zone.Id}: F pressed but its quest gate is closed or it was used once, dialogue not opened.");
            return true;
        }
        return false;
    }

    /// RaidWatcher 每帧调（碰撞体要跟着准星走），也跑藏身处的 TickHideout。没有对话点时几乎零开销。
    /// 先看到没到点 / 走没走近（便宜），到了再判门（门要扫档案的任务表）
    public static void TickDialogPoints()
    {
        GameWorld world = null;
        try { world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; } catch { }
        TickHideout(world);

        if (DialogPoints.Count == 0) return;
        var cam = Camera.main;
        if (cam == null) return;
        var camPos = cam.transform.position;
        var forward = cam.transform.forward;

        foreach (var p in DialogPoints)
        {
            if (p.Go == null || p.Box == null) continue;
            var d = Vector3.Distance(camPos, p.Home);
            if (!p.Zone.EnterTimed) NoteApproach(p, world, d);
            // 自动弹的点（`auto` 走到就弹 / `enter N` 到点就弹）：不贴准星，替玩家按那一下（TriggerAuto）
            if (TickAutoPoint(p, world, camPos, forward, d)) continue;
            // 按 F 的任务动作点这一局做过了：收起来不再出（一局一次）
            if (p.Press && TriggerQuest.IsDone(p.Zone)) { PutBack(p); continue; }
            if (d <= p.Reach && Facing(camPos, forward, p.Home) && !Withdrawn(p, world)) Offer(p, camPos, forward, d);
            else PutBack(p);
        }
    }

    /// 「玩家走到附近了」只记一次日志（门开着才算）。门只在走到三倍半径以内时才判
    static void NoteApproach(DialogPoint p, GameWorld world, float d)
    {
        if (p.Approached || d > p.Reach * 3f || Closed(p, world)) return;
        p.Approached = true;
        Plugin.L.LogInfo($"VisitAPI: player approaching {(p.Press ? "quest point" : "dialog point")} {p.Zone.Id} ({d:0.0} m).");
    }

    /// 走近并面朝：把交互碰撞体贴到准星正前方（原生交互射线一定打得到它，出的是原生「按 F」）
    static void Offer(DialogPoint p, Vector3 camPos, Vector3 forward, float d)
    {
        p.Go.transform.position = camPos + forward * HoldDistance;
        p.Box.center = Vector3.zero;
        if (!p.Offered) Plugin.L.LogInfo($"VisitAPI: {(p.Press ? "quest point" : "dialog point")} {p.Zone.Id} in reach ({d:0.0} m), interaction offered.");
        p.Offered = true;
    }

    /// 碰撞体放回坐标点上方（抬到眼睛高）
    static void PutBack(DialogPoint p)
    {
        if (!p.Offered) return;
        p.Go.transform.position = p.Home;
        p.Box.center = new Vector3(0f, DialogColliderHeight, 0f);
        p.Offered = false;
    }

    /// 自动弹的点归 TriggerAuto 管（回 true = 这个点不走「贴准星」）：`enter N` 开打 N 秒后弹，不看距离和朝向；`auto` 走进半径就弹。到点 / 走到了才判门
    static bool TickAutoPoint(DialogPoint p, GameWorld world, Vector3 camPos, Vector3 forward, float d)
    {
        bool due;
        if (p.Zone.EnterTimed) due = TriggerAuto.EnterDue(p.Zone);
        else if (p.Zone.Auto) due = TriggerAuto.RaidDue(p.Zone, d, p.Reach);
        else return false;
        if (due && !Withdrawn(p, world)) OpenAuto(p, world?.MainPlayer, camPos, forward, d);
        return true;
    }

    /// 走到就弹的点：入口先挪到准星前（和按 F 那一刻一样），再替玩家按那一下。没写坐标的点入口在 (0,0,0)，挪过来照样按得到
    static void OpenAuto(DialogPoint p, Player player, Vector3 camPos, Vector3 forward, float distance)
    {
        p.Go.transform.position = camPos + forward * HoldDistance;
        TriggerAuto.OpenRaid(p.Zone, p.Ep, player, distance);
    }

    /// 门每帧都要再看：任务推进后这个点就不该再能按 F（再开一次对话会在要求旧状态的那一步没有任何可选项）。
    /// 门关了、或者只触发一次的点用过了（TriggerOnce），就把碰撞体放回原处、不再贴到准星前。
    static bool Withdrawn(DialogPoint p, GameWorld world)
    {
        if (!Closed(p, world)) { p.GateClosedLogged = false; return false; }
        PutBack(p);
        if (!p.GateClosedLogged) { Plugin.L.LogInfo($"VisitAPI: {(p.Press ? "quest point" : "dialog point")} {p.Zone.Id}: quest left the required state or it was used once, interaction withdrawn."); p.GateClosedLogged = true; }
        return true;
    }

    /// 门关了，或者只触发一次的点用过了
    static bool Closed(DialogPoint p, GameWorld world) =>
        (p.Zone.HasQuestGate && !GatesOpen(p.Zone, world)) || TriggerOnce.Hidden(p.Zone, world);

    /// 这一局我们放的对话点里 id 是这个的那个区域（DialogStartPatches 用来告诉 TriggerOnce 是哪个点开的对话）
    internal static Zone DialogPointZone(string pointId)
    {
        foreach (var p in DialogPoints) if (!p.Press && p.Zone.Id == pointId) return p.Zone;
        return null;
    }

    /// 只看水平朝向：容差 atan(半径 / 水平距离)，夹在 8°–40°；站在点上算通过。
    /// radius 默认 1.2（对话点）；「使用」点用 zones 里写的 interact.radius（见 ZoneVoice）
    internal static bool Facing(Vector3 camPos, Vector3 forward, Vector3 point, float radius = LookRadius)
    {
        var flat = point - camPos;
        flat.y = 0f;
        if (flat.sqrMagnitude < 0.04f) return true;
        forward.y = 0f;
        var limit = Mathf.Clamp(Mathf.Atan2(radius, Mathf.Max(flat.magnitude, 0.5f)) * Mathf.Rad2Deg, 8f, 40f);
        return Vector3.Angle(forward, flat) <= limit;
    }

    /// 任务触发区：走进去给任务目标（到达某处这类条件）打勾，层 13（Triggers）。
    /// ⚠️ 必须用 ExperienceTrigger 并把 _experience 设成 0，不能用 QuestTrigger：QuestTrigger 是空壳（不重写 TriggerEnter），
    /// 调它任务条件纹丝不动；ExperienceTrigger 一调完成条件立刻 0 → 1，_experience = 0 就不发经验。
    static bool MakeQuestTrigger(GameObject go, BoxCollider box, Zone z)
    {
        if (AddQuestTrigger(go, box, z) == null) return false;
        // 人局中途走进来时补交「完成即交」的任务（`enter N` 盒子由 TickTimed 打开时自己登记，不进这里）
        if (z.EnterSeconds <= 0) Plain.Add((go, box, z));
        return true;
    }

    /// 战局里的任务动作区（`-> accept / finish / fail 任务`）：盒子只当「人在不在里面」的量尺，碰撞关掉、不挂触发器，
    /// 不报「进入区域」、不给任何目标打勾。`auto` 走进去就做、`enter N` / 没坐标的到点就做，都由 TriggerQuest 判；两样都没写的要对着按 F（MakePressPoint）。
    static bool MakeQuestActionPoint(GameObject go, BoxCollider box, Zone z)
    {
        if (IsPressPoint(z)) return MakePressPoint(go, box, z);
        if (!z.Auto && !z.EnterTimed) Shared.WarnOnce("press-fallback-" + z.Id, $"zone {z.Id}: the F-press patch is not in place, this quest action runs when the player walks in.");
        box.isTrigger = true;
        box.enabled = false;
        TriggerQuest.Register(z, go);
        return true;
    }

    /// ⚠️ 挂的是 ExperienceTrigger（_experience = 0），理由见 MakeQuestTrigger
    static ExperienceTrigger AddQuestTrigger(GameObject go, BoxCollider box, Zone z)
    {
        box.isTrigger = true;
        go.layer = LayerMask.NameToLayer("Triggers");

        var trigger = go.AddComponent(Il2CppType.Of<ExperienceTrigger>())?.TryCast<ExperienceTrigger>();
        if (trigger == null)
        {
            Plugin.L.LogWarning($"VisitAPI: zone {z.Id}: ExperienceTrigger did not come back, skipped.");
            return null;
        }
        trigger._experience = 0;   // 不发经验，只上报进度
        trigger.SetId(z.Id);
        return trigger;
    }

    /// 计时区（`type: "stay"`）：触发器和普通任务区一样，但碰撞盒关掉，走进去不算数；要在里面连续待够秒数，由 StayZones 手动 TriggerEnter。
    /// 出生补检也跳过关着的盒子。
    static bool MakeStayZone(GameObject go, BoxCollider box, Zone z)
    {
        var trigger = AddQuestTrigger(go, box, z);
        if (trigger == null) return false;
        box.enabled = false;
        StayZones.Add(z, go, trigger);
        return true;
    }

    /// 放置区（`placeitem`）：原生 PlaceItemTrigger，任务目标 LeaveItemAtLocation 按区域 id 认；玩家站在里面、身上有那件物品时交互菜单出原生的「放置」。
    /// ⚠️ 不能放成 ExperienceTrigger（走进去什么都不会发生）。PlaceItemTrigger 除了 Id 还有 _triggerId，原生用哪个对目标看不出来，两个都设成区域 id。
    static bool MakePlaceItemTrigger(GameObject go, BoxCollider box, Zone z)
    {
        box.isTrigger = true;
        go.layer = LayerMask.NameToLayer("Triggers");

        var trigger = go.AddComponent(Il2CppType.Of<PlaceItemTrigger>())?.TryCast<PlaceItemTrigger>();
        if (trigger == null)
        {
            Plugin.L.LogWarning($"VisitAPI: zone {z.Id}: PlaceItemTrigger did not come back, skipped.");
            return false;
        }
        trigger.SetId(z.Id);
        trigger._triggerId = z.Id;
        return true;
    }

    /// 任务门：`.dlg` 里 `if 任务=状态`（`done 目标`）那一条，任务不在指定状态就不放这个触发体，否则玩家能在故事没走到时撞见后面的对话。
    /// 读不到档案时放行：宁可多放一个触发体，也别因读取失败让整条剧情卡死。
    static bool QuestGateMet(Zone z, GameWorld world, bool logWhy)
    {
        if (!z.HasQuestGate) return true;
        if (Room.Headless) return false;   // ⚠️ 专用主机没有自己的任务，不能当成「读不到就放行」：谁的门开着只听队友报来的
        try
        {
            var quests = world?.MainPlayer?.Profile?.QuestsData;
            if (quests == null)
            {
                // 档案读不到（主菜单里 world = null 等场合也会走到这儿）：放行并喊一声，静默放行会让剧情顺序悄悄失效。
                if (logWhy)
                    Plugin.L.LogWarning($"VisitAPI: zone {z.Id} has a quest gate but the profile is not readable; placing it anyway.");
                return true;
            }

            foreach (var q in quests)
            {
                if (q == null || q.Id != z.RequiresQuestId) continue;
                var status = q.Status.ToString();
                // ⚠️ 不能用 LINQ 的 Any：会被 EFT 的 PlayerSideExtension.Any 扩展方法盖掉
                var ok = z.RequiresQuestStatus.Count == 0;
                foreach (var s in z.RequiresQuestStatus)
                    if (string.Equals(s, status, StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
                ok = ok && ConditionDone(q, world, z.RequiresConditionId);
                if (!ok && logWhy && Plugin.Verbose.Value)
                    Plugin.L.LogInfo($"VisitAPI: zone {z.Id} waiting, quest {z.RequiresQuestId} is {status}, "
                        + $"needs {string.Join("/", z.RequiresQuestStatus)}.");
                return ok;
            }

            // 档案里根本没有这条任务 = 它还没进入玩家的流程，当然不满足
            if (logWhy && Plugin.Verbose.Value)
                Plugin.L.LogInfo($"VisitAPI: zone {z.Id} waiting, quest {z.RequiresQuestId} is not on this profile yet.");
            return false;
        }
        catch (Exception e)
        {
            if (logWhy)
                Plugin.L.LogWarning($"VisitAPI: could not check the quest gate for zone {z.Id}, placing it anyway: "
                    + e.GetBaseException().Message);
            return true;
        }
    }

    /// `.dlg` 的 `done 条件id`：这个目标打勾了没有（剧情提示「某个目标打勾就弹」也用）。
    /// ⚠️ 要用 Quest.IsConditionDone（和任务页同一个判断），不能只读 QuestStatusData.CompletedConditions：
    /// 1.3 把服务端数据和本局新完成的（_localChanges）分开存，CompletedConditions 里不含本局的那份，同一局里刚做完的目标会判成没完成。
    internal static bool ConditionDone(EFT.Quests.QuestStatusData q, GameWorld world, string conditionId)
    {
        if (string.IsNullOrEmpty(conditionId)) return true;
        MongoID id = conditionId;
        if (q.CompletedConditions?.Contains(id) == true) return true;
        var quest = q.Quest ?? world?.MainPlayer?.QuestController?.Quests?.GetConditional(q.Id);
        if (quest == null) return false;
        foreach (var kv in quest.ProgressCheckers)
            if (kv.Key != null && kv.Key.id == id) return quest.IsConditionDone(kv.Key);
        return false;
    }

    /// 这个区域的时段门 `hours: { from, to }`（判法见 Shared.InHours）
    static bool InTimeWindow(Zone z, GameWorld world) => InHours(z.HourFrom, z.HourTo, world);

    /// 出生补检，每局各做一次（等 MainPlayer 就位；这张图一个盒子都没有也要判，提示窗要用），分两个时刻：
    /// 玩家能动了（InControl）= 走开 10 米且进图满 20 秒（配置项）/ 新手教程图等起身信号 / 最多 180 秒；
    /// 触发区开始算数（ZonesLive）= 普通地图开打 2 秒后，新手教程图和藏身处跟着「能动了」；这一刻给出生就站在盒子里的手动补报一次（Unity 不发 OnTriggerEnter）。
    public static void SpawnCheck(GameWorld world)
    {
        var player = world?.MainPlayer;
        if (player == null) return;
        if (!spawnChecked) CheckControl(player);
        if (!zonesLive && ZonesDue()) OpenZones(player);
    }

    /// 玩家能动了没有（判据见 ReadyForSpawnCheck）
    static void CheckControl(Player player)
    {
        if (!havePlacedPlayerPos) { placedPlayerPos = player.Transform.position; havePlacedPlayerPos = true; }
        Trace(player);
        if (!ReadyForSpawnCheck(player)) return;
        spawnChecked = true;
        controlAt = Time.unscaledTime;
        Plugin.L.LogInfo($"VisitAPI: spawn check fired at "
            + $"{Time.unscaledTime - placedAt:0.0}s, {Vector3.Distance(player.Transform.position, placedPlayerPos):0.0}m from spawn.");
    }

    /// 触发区该开始算数了吗：普通地图开打 ZonesDelay 秒后；玩家能动了也算（新手教程图 / 藏身处就等这个；开打信号读不到时也不会永远不开）
    static bool ZonesDue() =>
        spawnChecked || (!CountsFromSpawnCheck && startedAt >= 0f && Time.unscaledTime - startedAt >= ZonesDelay);

    /// 触发区开始算数：进图时关着的盒子打开（见 PlaceAtSpawn），人在哪个盒子里就手动补报一次
    static void OpenZones(Player player)
    {
        zonesLive = true;
        foreach (var held in Deferred) if (held != null) held.SetActive(true);
        if (Deferred.Count > 0 && Plugin.Verbose.Value) Plugin.L.LogInfo($"VisitAPI: {Deferred.Count} held zone(s) enabled.");
        Deferred.Clear();
        var hits = 0;
        foreach (var go in Live) if (FireIfInside(go, player)) hits++;
        var when = spawnChecked ? "the player got control" : $"{ZonesDelay:0}s after the raid started";
        Plugin.L.LogInfo($"VisitAPI: trigger zones live ({when})" + (hits > 0 ? $"; the player was inside {hits} zone(s), fired them manually." : "."));
    }

    /// 人在这个盒子里就手动报一次「进入区域」。
    /// ⚠️ Unity 只在跨进边界那一下报，人本来就在盒子里它不报，所以要手动 TriggerEnter。
    /// 关着的盒子（计时区、藏身处对话点）不归它管；对话点没有 TriggerWithId，也不管
    static bool FireIfInside(GameObject go, Player player)
    {
        // 还关着的（`enter N秒` 没到点的）不归补检管，到点由 TickTimed 打开再补
        if (go == null || !go.activeSelf) return false;
        var box = go.GetComponent<BoxCollider>();
        if (box == null || !box.enabled) return false;
        var local = go.transform.InverseTransformPoint(player.Transform.position) - box.center;
        var half = box.size * 0.5f;
        if (Mathf.Abs(local.x) > half.x || Mathf.Abs(local.y) > half.y || Mathf.Abs(local.z) > half.z) return false;

        var trigger = go.GetComponent(Il2CppType.Of<TriggerWithId>())?.TryCast<TriggerWithId>();
        if (trigger == null) return false;
        try { trigger.TriggerEnter(player); return true; }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: entering zone {trigger.Id} by hand failed: {e.GetBaseException().Message}"); return false; }
    }

    /// 出生头 TraceWindow 秒每 TraceInterval 秒记一条「过了多久 / 离出生点多远」，只在 Verbose 打开时记（用来实测补检的两个阈值）
    static void Trace(Player player)
    {
        if (!Plugin.Verbose.Value) return;
        var elapsed = Time.unscaledTime - placedAt;
        if (elapsed > TraceWindow || Time.unscaledTime < nextTrace) return;
        nextTrace = Time.unscaledTime + TraceInterval;
        Plugin.L.LogInfo($"VisitAPI[trace] {elapsed:0.0}s  "
            + $"{Vector3.Distance(player.Transform.position, placedPlayerPos):0.0}m from spawn");
    }

    // 原生「交还控制权」信号（StartMissionPatches 设）：新手教程开局有起身动画，原生章节提示在 StartMissionController 那一刻弹，有这个信号就不用猜
    static bool missionControllerSeen;
    static bool playerReady;
    /// 有开场动画但这么久（秒）都没等到信号，就退回按时间 / 距离判（防止某些局不发这个信号）
    const float MissionSignalTimeout = 90f;

    /// 这一局有起身动画（新手教程）就按地图判断。
    /// ⚠️ 不要钩开场控制器的 Init：那个控制器管着整个新手教程，钩多了撤离会卡死（见 StartMissionPatches）。
    static void ExpectIntroIfTutorial(string location)
    {
        if (!IsTutorialMap(location)) return;
        missionControllerSeen = true;
        if (Plugin.Verbose.Value) Plugin.L.LogInfo("VisitAPI: tutorial map; holding spawn-inside zones until the get-up animation finishes.");
    }

    /// 原生交还控制权（起身动画播完 / 弹章节提示）。补检在下一次 Tick 立刻做。
    public static void OnPlayerReady(string why)
    {
        if (playerReady) return;
        playerReady = true;
        Plugin.L.LogInfo($"VisitAPI: player is in control ({why}); spawn check may fire now.");
    }

    /// 出局时调。⚠️ 不能放进 Clear()：Spawn() 开头会调 Clear()，而起身动画的信号可能比它早到。
    public static void ResetMissionSignals() { missionControllerSeen = false; playerReady = false; }

    /// 出生补检算「玩家能动了」：走开够远 + 过了够久两个都满足（阈值是配置项）；有起身动画的图等原生信号。
    /// 游戏里读不到「过场结束」信号，起身动画本身就会移动好几米，所以不能只看距离。
    static bool ReadyForSpawnCheck(Player player)
    {
        var elapsed = Time.unscaledTime - placedAt;
        if (elapsed >= SpawnCheckMaxWait) return true;
        if (playerReady) return true;
        // ⚠️ 有开场动画的局只认原生信号：跳过过场时人物瞬移到起身位置，距离条件一下就满足，章节提示会在起身动画里弹出来
        if (missionControllerSeen && elapsed < MissionSignalTimeout) return false;
        if (elapsed < Plugin.SpawnCheckDelay.Value) return false;
        return Vector3.Distance(player.Transform.position, placedPlayerPos)
               >= Plugin.SpawnCheckDistance.Value;
    }

    public static void Clear()
    {
        foreach (var go in Live) if (go != null) UnityEngine.Object.Destroy(go);
        Live.Clear();
        Placed.Clear();
        Pending.Clear();
        Deferred.Clear();
        Timed.Clear();
        AwaitFinish.Clear();
        HandedIn.Clear();
        Plain.Clear();
        WalkedIn.Clear();
        DialogPoints.Clear();
        HideoutPoints.Clear();
        TriggerAuto.Clear();
        TriggerQuest.Clear();   // 这一局（这次进藏身处）的任务动作区和「做过了」
        TriggerOnce.Clear();   // 上一局开着对话的只触发一次的点：换局就作废，别让之后别的对话屏一关按它去记
        StayZones.Clear();
        ZoneVoice.Clear();   // 拆「使用」点、收字幕、释放这一局的声音
        hideoutOwner = null;
        hideoutSince = -1f;
        ownerScanAt = 0f;
        startedAt = -1f;
        currentLocation = null;
        spawnChecked = false;
        zonesLive = false;
        havePlacedPlayerPos = false;
    }
}
