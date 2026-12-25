using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using EFT;
using EFT.Quests;
using HarmonyLib;
using UnityEngine;

namespace VisitAPI.Client;

/// 装了 Dynamic Maps（动态地图）就把剧情任务标到它的地图上，没装什么都不做（RaidWatcher 推）。
/// 标的是内容包里进行中 / 可交的任务：这会儿露着、没做完的目标标它的区域，要靠对话完成的标能聊的人和对话点。
/// 章节里的任务（原版剧情的也算）名字写章节名；没有章节的任务照旧写任务名。
/// 它自己标不出内容包的任务：它用 FindObjectsOfType 找触发区，我们放的带 DontSave 标记找不到，对话类目标更没有触发区。所以它每画一次任务点，我们跟着画一次；点变了就叫它重画。
/// ⚠️ 它没有对外的接口，全靠反射；它换版本改了名字就对不上，那时只记一条警告，别的功能不受影响。
/// ⚠️ 任务 / 目标 / 章节这些类重载了 ==，空判断写 is null。
static class DynamicMapsLink
{
    const string MapsGuid = "com.mpstark.dynamicmaps";
    /// 多久看一次点变没变（秒）
    const float Every = 0.5f;
    /// 对话点离同一条任务能聊的人这么近就不标，只标人（米）
    const float SameSpot = 15f;

    /// 地图上的一个点。Key = 哪条任务的哪个区域 / 哪个人；Who = 点跟着走的人（不会走的是 null）
    readonly record struct Point(string Key, string Name, Vector3 At, Player Who);

    static bool tried;
    /// 它的：造一个任务点的定义 / 把定义放上地图 / 重画任务点；这会儿开着的地图 / 它画着的任务点；定义上的字 / 点的位置
    static MethodInfo create, add, redraw;
    static FieldInfo view, markers;
    static PropertyInfo text, position;

    /// 它管任务点的那个对象（这一局画过才有）；上一次画的是哪些点；跟着人走的点；这一轮有几个点换成了章节名（记日志用）
    static object painter;
    static string drawn;
    static readonly List<(object Marker, Player Who)> walking = new();
    static int renamed;
    static float next;

    /// RaidWatcher 第一拍调一次（这时别的插件都加载完了）：装了就接上
    public static void Load()
    {
        if (tried) return;
        tried = true;
        if (!IL2CPPChainloader.Instance.Plugins.TryGetValue(MapsGuid, out var maps) || maps.Instance == null) return;
        try
        {
            Hook(maps.Instance.GetType().Assembly);
            Plugin.L.LogInfo($"VisitAPI: {maps} found, story objectives are shown on its map.");
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: {maps} is installed but could not be linked (another version?), story objectives are not shown on its map: {e.GetBaseException().Message}"); }
    }

    /// 找齐要用的那几样，再挂两个补丁；少一样就抛
    static void Hook(Assembly maps)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Type quests = maps.GetType("DynamicMaps.Utils.QuestUtils", true), provider = maps.GetType("DynamicMaps.QuestMarkerProvider", true),
            def = maps.GetType("DynamicMaps.Data.MapMarkerDef", true);
        create = Need(quests.GetMethod("CreateQuestMapMarkerDef", any));
        redraw = Need(provider.GetMethod("RefreshMarkers", any));
        view = Need(provider.GetField("_map", any));
        markers = Need(provider.GetField("_questMarkers", any));
        add = Need(view.FieldType.GetMethod("AddMapMarker", any, new[] { def }));
        text = Need(def.GetProperty("Text", any));
        position = Need(add.ReturnType.GetProperty("Position", any));
        MethodInfo list = Need(quests.GetMethod("GetMarkerDefsForQuest", any)), draw = Need(provider.GetMethod("AddQuestObjectiveMarkers", any));
        var harmony = new Harmony(Plugin.Guid);
        harmony.Patch(list, postfix: new HarmonyMethod(typeof(DynamicMapsLink), nameof(Rename)));
        harmony.Patch(draw, postfix: new HarmonyMethod(typeof(DynamicMapsLink), nameof(Draw)));
    }

    /// 没找到就抛，说清是哪一样
    static T Need<T>(T member, [CallerArgumentExpression(nameof(member))] string what = null) where T : class => member ?? throw new MissingMemberException(what + " not found");

    /// 出图：放掉这一局的
    public static void Clear()
    {
        painter = null;
        drawn = null;
        walking.Clear();
    }

    /// 它给一条任务列好点以后（原版任务也走这里）：任务在章节里就把点上的任务名换成章节名
    static void Rename(QuestStatusData quest, object __result)
    {
        try
        {
            var name = World()?.MainPlayer?.QuestController?.Quests?.GetConditional(quest.Id)?.TryCast<MainQuest>()?.Chapter?.Name;
            if (string.IsNullOrEmpty(name)) return;
            foreach (var def in (IEnumerable)__result) { text.SetValue(def, name); renamed++; }
        }
        catch (Exception e) { Shared.WarnOnce("DynamicMaps.Rename", "Dynamic Maps markers keep the task name: " + e.GetBaseException().Message); }
    }

    /// 它画完任务点以后：画上我们的，放进它的单子，它重画 / 收地图时一起拆
    static void Draw(object __instance, object map)
    {
        try
        {
            painter = __instance;
            walking.Clear();
            var points = Points(World());
            var keys = Keys(points);
            if (keys != drawn) Plugin.L.LogInfo($"VisitAPI: Dynamic Maps: {points.Count} story marker(s) added, {renamed} of its own now show the chapter name.{(keys.Length > 0 ? " " + keys : "")}");
            drawn = keys;
            renamed = 0;
            var list = (IList)markers.GetValue(__instance);
            foreach (var p in points)
            {
                var marker = add.Invoke(map, new[] { create.Invoke(null, new object[] { OnMap(p.At), p.Name }) });
                list.Add(marker);
                if (p.Who is not null) walking.Add((marker, p.Who));
            }
        }
        catch (Exception e) { Shared.WarnOnce("DynamicMaps.Draw", "could not put story objectives on Dynamic Maps: " + e.GetBaseException().Message); }
    }

    /// 战局里 RaidWatcher 每 0.25 秒调，自己限到 0.5 秒：地图开着时，点变了（目标做完 / 门开了 / 人刷出来了）就叫它重画，没变就让人的点跟着走。
    /// 地图没开着不用管，它每次打开都会重画
    public static void Tick(GameWorld world)
    {
        if (painter == null || Time.unscaledTime < next) return;
        next = Time.unscaledTime + Every;
        if (view.GetValue(painter) is not UnityEngine.Object shown || shown == null) return;
        if (Keys(Points(world)) != drawn) { redraw.Invoke(painter, null); return; }
        foreach (var (marker, who) in walking) position.SetValue(marker, OnMap(who.Position));
    }

    /// 这会儿要标的点；一条任务出错只少它自己的
    static List<Point> Points(GameWorld world)
    {
        var points = new List<Point>();
        var book = world?.MainPlayer?.QuestController?.Quests;
        if (book is null) return points;
        foreach (var id in TimedTasks.PackQuests)
        {
            try { AddPoints(id, book, world, points); }
            catch (Exception e) { Shared.WarnOnce("DynamicMaps." + id, $"quest {id} could not be put on Dynamic Maps: " + e.GetBaseException().Message); }
        }
        return points;
    }

    /// 一条任务的点：没做、做完了、章节本身都没有
    static void AddPoints(string id, QuestBook book, GameWorld world, List<Point> points)
    {
        var quest = book.GetConditional(id);
        if (quest?.QuestStatus is not (EQuestStatus.Started or EQuestStatus.AvailableForFinish) || quest.TryCast<QuestChapter>() is not null) return;
        var zones = new HashSet<string>();
        var talk = Wanted(quest, zones);
        if (!talk && zones.Count == 0) return;
        var name = quest.Name;   // 章节里的任务，原生给的就是章节名
        var people = talk ? RaidNpcs.For(id, world) : new List<Player>();
        foreach (var who in people) points.Add(new($"{id}/{who.ProfileId}", name, who.Position, who));
        foreach (var z in RaidTriggers.Placed)
        {
            if (z.EnterSeconds > 0f || z.EnterTimed) continue;   // 到点就做、不看人在哪的没有位置
            var at = new Vector3(z.X, z.Y, z.Z);
            var here = z.IsDialogPoint || z.HasQuestAction
                ? talk && Advances(z, quest, world) && !people.Exists(p => Vector3.Distance(p.Position, at) < SameSpot)
                : zones.Contains(z.Id);
            if (here) points.Add(new($"{id}/{z.Id}", name, at, null));
        }
    }

    /// 这条任务露着、没做完的目标（原生剧情页的同一套判断）：要去的区域收进 zones；有要靠对话完成的（变量型目标），或者全做完了只差交，回 true
    static bool Wanted(Quest quest, HashSet<string> zones)
    {
        var talk = quest.QuestStatus == EQuestStatus.AvailableForFinish;
        if (quest.Template?.Conditions is not { } all || !all.TryGetValue(EQuestStatus.AvailableForFinish, out var goals) || goals is null) return talk;
        foreach (var goal in goals)
        {
            if (goal is null || quest.IsConditionDone(goal) || !quest.CheckVisibilityStatus(goal)) continue;
            if (goal.TryCast<ConditionGlobalVariableValue>() is not null) talk = true;
            else ZonesOf(goal, zones);
        }
        return talk;
    }

    /// 这个目标指着哪些区域；计数型目标看它里面的小条件
    static void ZonesOf(Condition goal, HashSet<string> into)
    {
        if (goal.TryCast<ConditionVisitPlace>() is { } visit) into.Add(visit.target);
        else if (goal.TryCast<ConditionZone>() is { } place) into.UnionWith(place.zoneIds);
        else if (goal.TryCast<ConditionInZone>() is { } inside) into.UnionWith(inside.zoneIds);
        else if (goal.TryCast<ConditionLaunchFlare>() is { } flare) into.Add(flare.zoneID);
        else if (goal.TryCast<ConditionCounterCreator>()?._templateConditions?.Conditions is { } parts)
            foreach (var part in parts)
                if (part is not null) ZonesOf(part, into);
    }

    /// 这个对话点 / 交任务的动作区能推进这条任务，而且这会儿开着（门开着、只触发一次的没用过、这一局没做过）
    static bool Advances(Zone z, Quest quest, GameWorld world)
    {
        var about = z.IsDialogPoint
            ? z.RequiresQuestId == quest.Id || z.OnceQuests.Exists(q => q.Quest == quest.Id && q.Statuses.Contains(quest.QuestStatus.ToString()))
            : z.QuestAction == "finish" && z.QuestId == quest.Id;
        return about && RaidTriggers.GatesOpen(z, world) && !TriggerOnce.Hidden(z, world) && !TriggerQuest.IsDone(z);
    }

    static string Keys(List<Point> points) => string.Join("|", points.Select(p => p.Key));

    /// 世界坐标换成它地图上的坐标（它的高度在第三位）
    static Vector3 OnMap(Vector3 p) => new(p.x, p.z, p.y);

    static GameWorld World() => Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
}
