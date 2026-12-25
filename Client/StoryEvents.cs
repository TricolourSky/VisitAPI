using System;
using System.Collections.Generic;

namespace VisitAPI.Client;

/// 这一局发生过的剧情事件（名字 = 刷兵条目 id + 后缀），进图 / 出图清空：
/// `条目id.arrived` = 带路的同伴走到路线终点（EscortFollow）；`条目id.gone` = 沿路线走的那队兵都走完了（StoryWalk）。
/// RaidNpcs 里写了 `auto.on` 的对话条目等事件发生才自动开口。这里不认识具体剧情，全是包数据。
/// 联机：事都发生在房主那边，由房主告诉大家；变量只写给正在做这一步的人（StorySpawns.Mine）。
static class StoryEvents
{
    static readonly HashSet<string> happened = new(StringComparer.OrdinalIgnoreCase);

    /// 记下一件事（同一件事一局只记一次、只写一条日志）；联机时房主顺便告诉大家
    public static void Raise(string name)
    {
        if (string.IsNullOrEmpty(name) || !happened.Add(name)) return;
        Plugin.L.LogInfo($"VisitAPI: story event '{name}' happened this raid.");
        Room.Tell("event", name, keep: true);
    }

    /// 这件事这一局发生过没有（没写事件名 = 不用等，算发生过）
    public static bool Has(string name) => string.IsNullOrEmpty(name) || happened.Contains(name);

    public static void Clear() => happened.Clear();

    /// 剧情里的一个变量（带路的 `lead.arrivedVar`、沿路线走的 `walk.doneVar`，值是编译器算好的变量 id；剧本 `ifvar` 读它）：写给本机玩家（联机时他也在做 entry 这一步才写），房主再告诉队友。
    /// 变量 id 为空什么都不做。
    internal static void SetVar(StorySpawns.Entry entry, string varId, int value, string why)
    {
        if (string.IsNullOrEmpty(varId)) return;
        TellVar(entry, varId, value);
        if (StorySpawns.Mine(entry, World)) Write(varId, value, why);
    }

    /// 房主：把一个变量告诉队友（StoryPerch 的 followVar 自己写自己的，也走这里说）
    internal static void TellVar(StorySpawns.Entry entry, string varId, int value) =>
        Room.Tell("var", $"{entry.Key}\t{varId}\t{value}", keep: true);

    /// 客机：房主说的变量（条目、变量、值）。自己也在做那一步才写
    internal static void FromHost(string[] f)
    {
        if (f.Length < 3 || !int.TryParse(f[2], out var value) || StorySpawns.ByKey(f[0], World) is not { } entry) return;
        if (StorySpawns.Mine(entry, World)) Write(f[1], value, $"{entry.Id}: told by the host");
    }

    static EFT.GameWorld World => Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;

    /// 写进本局玩家档案：局内对话读写的就是这一份，撤离 / 阵亡时原生带回服务端
    static void Write(string varId, int value, string why)
    {
        try
        {
            var vars = World?.MainPlayer?.Profile?.ProfileVariables;
            if (vars == null) { Plugin.L.LogWarning($"VisitAPI: could not set variable {varId} to {value} ({why}): the player's profile is not readable."); return; }
            EFT.MongoID id = varId;
            vars.SetVariableValue(id, value);
            Plugin.L.LogInfo($"VisitAPI: variable {varId} = {value} ({why}).");
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: could not set variable {varId} to {value} ({why}): {e.GetBaseException().Message}"); }
    }
}
