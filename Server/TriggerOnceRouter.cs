using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 触发点要服务端记下的一个档案变量：{ "variable": "24 位 id" }（/visitapi/once、/visitapi/questvar 共用）
public class TriggerVariableRequest : IRequestData
{
    [JsonPropertyName("variable")] public string? Variable { get; set; }
}

/// POST /visitapi/once：只触发一次的对话点用过了，把它的档案变量记成 1。藏身处的对话不撤离，客户端改的变量不会合并回服务端，
/// 所以要服务端记；只认内容包 `zones\*.json` 里写着的 `once` 变量，别的一概不改。
[Injectable]
public class TriggerOnceRouter(JsonUtil jsonUtil, HttpResponseUtil http, SaveServer saves, ISptLogger<TriggerOnceRouter> log)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/once",
            (url, info, sessionId, output, ct) =>
                ValueTask.FromResult<object>(http.GetBody(Mark(saves, log, sessionId, info as TriggerVariableRequest, () => Allowed(log),
                    "/visitapi/once", "不是内容包里的只触发一次变量 / not a once-only variable from a content pack"))),
            typeof(TriggerVariableRequest))
    ])
{
    static HashSet<string>? allowed;
    static readonly object Gate = new();

    /// 两条路由共用：变量在白名单（whitelist，用到才建）里就在这个档案里记成 1，回 ok=true；不记就回 ok=false + 原因。
    /// 日志里的路由名、不在白名单的原因由各路由给（route / notOurs）。
    internal static object Mark<T>(SaveServer saves, ISptLogger<T> log, MongoId sessionId, TriggerVariableRequest? r,
        Func<HashSet<string>> whitelist, string route, string notOurs)
    {
        var id = r?.Variable;
        if (id == null || !MongoId.IsValidMongoId(id) || !whitelist().Contains(id)) return Refuse(log, route, sessionId, id, notOurs);
        // ⚠️ 不用 saves.GetProfile：它对不存在的档案直接抛
        var profile = Shared.FindProfile(saves, sessionId);
        var pmc = profile?.CharacterData?.PmcData;
        if (profile == null || pmc == null) return Refuse(log, route, sessionId, id, "没有这个档案 / no such profile");
        lock (profile)      // 和档案根 visitapi 段的读改写同一把锁（ProfileRoot）
        {
            pmc.Variables ??= new Dictionary<MongoId, int>();
            pmc.Variables[new MongoId(id)] = 1;
        }
        return new { ok = true };
    }

    /// 不记：回 ok=false，并记一行带原因的警告
    static object Refuse<T>(ISptLogger<T> log, string route, MongoId sessionId, string? id, string why)
    {
        log.Warning($"[VisitAPI] {route} 没记：档案 {sessionId} 的变量 {id ?? "（空）"} / {route} not recorded: variable {id ?? "(empty)"} of profile {sessionId}: {why}");
        return new { ok = false, error = why };
    }

    static HashSet<string> Allowed<T>(ISptLogger<T> log)
    {
        lock (Gate) return allowed ??= new HashSet<string>(OnceVariables(ContentPacks.All(log), log), StringComparer.OrdinalIgnoreCase);
    }

    /// 内容包 `zones\*.json` 里对话点的 once 变量（编译器写的 24 位 id）。
    /// 新手教程撤离不合并档案，StoryState 要把这些也抄回去（同 HintRouter.OnceVariables）。
    public static List<string> OnceVariables<T>(IReadOnlyList<PackInfo> packs, ISptLogger<T> log) =>
        ContentPacks.StringsAt(packs, "zones", OnceOf, "只触发一次的对话点可能记不住", "once-only dialogue points may not be remembered", log);

    /// 一个区域的 once 变量（24 位合法 id）；没写给 null
    static string? OnceOf(JsonElement z) =>
        z.ValueKind == JsonValueKind.Object && z.TryGetProperty("once", out var v)
        && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: 24 } id && MongoId.IsValidMongoId(id) ? id : null;
}

/// POST /visitapi/questvar：触发点 `-> finish / fail 任务` 在客户端写了任务变量（让任务自己完成 / 失败），把它记进服务端档案 = 1。
/// 和 TriggerOnceRouter 同理同一份 Mark；只认内容包 `zones\*.json` 里 `quest.var` 写着的变量（编译器写的），别的一概不改。
/// 新手教程撤离要抄回的变量表也要加上这些（QuestVariables，PackLoader 那边接）。
[Injectable]
public class TriggerQuestRouter(JsonUtil jsonUtil, HttpResponseUtil http, SaveServer saves, ISptLogger<TriggerQuestRouter> log)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/questvar",
            (url, info, sessionId, output, ct) =>
                ValueTask.FromResult<object>(http.GetBody(TriggerOnceRouter.Mark(saves, log, sessionId, info as TriggerVariableRequest, () => Allowed(log),
                    "/visitapi/questvar", "不是内容包里触发点的任务变量 / not a trigger-point quest variable from a content pack"))),
            typeof(TriggerVariableRequest))
    ])
{
    static HashSet<string>? allowed;
    static readonly object Gate = new();

    static HashSet<string> Allowed<T>(ISptLogger<T> log)
    {
        lock (Gate) return allowed ??= new HashSet<string>(QuestVariables(ContentPacks.All(log), log), StringComparer.OrdinalIgnoreCase);
    }

    /// 内容包 `zones\*.json` 里区域 quest.var 的变量（编译器写的 24 位 id）。
    public static List<string> QuestVariables<T>(IReadOnlyList<PackInfo> packs, ISptLogger<T> log) =>
        ContentPacks.StringsAt(packs, "zones", VarOf, "触发点的任务变量可能记不住", "trigger-point quest variables may not be remembered", log);

    /// 一个区域 quest.var 的变量（24 位合法 id）；没写给 null
    static string? VarOf(JsonElement z) =>
        z.ValueKind == JsonValueKind.Object && z.TryGetProperty("quest", out var q) && q.ValueKind == JsonValueKind.Object
        && q.TryGetProperty("var", out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: 24 } id && MongoId.IsValidMongoId(id) ? id : null;
}
