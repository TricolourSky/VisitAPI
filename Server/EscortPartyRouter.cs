using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

public class EscortPartyRequest : IRequestData
{
    /// 队伍栏上现在是哪几个干员（aid 字符串，例如 "9900001"）
    [JsonPropertyName("members")] public List<string>? Members { get; set; }
}

/// AI 队友的订单路由：GET /visitapi/escort/party（解锁几个 max、点了谁 picked、四个人是谁 members）、POST order（队伍栏邀请 / 移出后写订单）、
/// GET raid（这一局刷几个、叫什么、兵种 / 难度、外观、allies）、POST consume（刷到人后订单清零）。
/// 订单存在档案变量里、和解锁用同一个剧本：`escort` = 几个，`escort_pick` = 哪几个（第 i 位 = 干员 i）。
/// ⚠️ 撤离时 SPT 用客户端那份变量整个覆盖服务端的，只写服务端的话打一局就被改回去；所以 order / consume 把写了的变量和值回给客户端，客户端本地也写一份。
[Injectable]
public class EscortPartyRouter(JsonUtil jsonUtil, HttpResponseUtil http, SaveServer saves, ISptLogger<EscortPartyRouter> log)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/escort/party",
            (url, info, sessionId, output, ct) => ValueTask.FromResult<object>(http.GetBody(Party(saves, sessionId))),
            typeof(EscortPartyRequest)),
        new RouteAction("/visitapi/escort/order",
            async (url, info, sessionId, output, ct) =>
                http.GetBody(await Order(saves, log, sessionId, info as EscortPartyRequest)),
            typeof(EscortPartyRequest)),
        new RouteAction("/visitapi/escort/raid",
            (url, info, sessionId, output, ct) => ValueTask.FromResult<object>(http.GetBody(Raid(saves, sessionId))),
            typeof(EscortPartyRequest)),
        new RouteAction("/visitapi/escort/consume",
            async (url, info, sessionId, output, ct) => http.GetBody(await Consume(saves, log, sessionId)),
            typeof(EscortPartyRequest))
    ])
{
    const string PickName = "escort_pick";

    /// 一个档案此刻的订单（没解锁返回 null）
    sealed class State
    {
        public EscortFriends F = null!;
        public SptProfile Profile = null!;
        public PmcData Pmc = null!;
        public string Script = "";
        public int Max, Count, Mask;
        public List<string> Names = new();
        /// 被点名的干员编号（1～Max）
        public List<int> Picked => EscortPartyRouter.Picked(Mask, Count, Max);
    }

    /// 一个档案此刻的订单；找不到档案也当「没订单」
    static State? Read(SaveServer saves, MongoId sessionId)
    {
        var f = EscortFriends.Current;
        var profile = Shared.FindProfile(saves, sessionId);
        var pmc = profile?.CharacterData?.PmcData;
        if (f == null || profile == null || pmc == null) return null;
        lock (profile)      // 和 Write 同一把锁：别的请求正在写变量时，这里不读到一半
        {
            var (max, script) = f.Unlock(pmc.Variables);
            if (max == 0 || script == null) return null;
            return new State
            {
                F = f, Profile = profile, Pmc = pmc, Script = script, Max = max,
                Count = Math.Clamp(Get(pmc.Variables, EscortFriends.VarId(script, "escort")), 0, max),
                Mask = Get(pmc.Variables, EscortFriends.VarId(script, PickName)),
                Names = f.Names(sessionId.ToString())
            };
        }
    }

    /// 写订单（几个 + 哪几个），回「变量id → 值」给客户端照抄
    static Dictionary<string, int> Write(State s, int count, int mask)
    {
        var vars = new Dictionary<string, int>
        {
            [EscortFriends.VarId(s.Script, "escort").ToString()] = count,
            [EscortFriends.VarId(s.Script, PickName).ToString()] = mask
        };
        lock (s.Profile)      // 写档案变量都锁整份档案（同 ProfileRoot / 触发点那两条路由）
        {
            s.Pmc.Variables ??= new Dictionary<MongoId, int>();
            foreach (var (id, value) in vars) s.Pmc.Variables[new MongoId(id)] = value;
        }
        return vars;
    }

    static object Party(SaveServer saves, MongoId sessionId)
    {
        var s = Read(saves, sessionId);
        if (s == null) return new { max = 0, picked = new List<string>(), members = new List<object>() };
        return new
        {
            max = s.Max,
            picked = s.Picked.Select(Aid).ToList(),
            members = Enumerable.Range(1, s.Max)
                .Select(i => new { aid = Aid(i), id = EscortFriends.OperativeId(i).ToString(), nick = Nick(s.Names, i) })
                .ToList()
        };
    }

    static async Task<object> Order(SaveServer saves, ISptLogger<EscortPartyRouter> log, MongoId sessionId, EscortPartyRequest? request)
    {
        var s = Read(saves, sessionId);
        if (s == null || request?.Members == null) return new { vars = new Dictionary<string, int>() };
        var mask = Mask(request.Members, s.Max);
        var count = Picked(mask, -1, s.Max).Count;
        var vars = Write(s, count, mask);
        await Shared.SaveQuietly(saves, log, sessionId, "AI 队友订单", "AI teammate order");
        return new { vars };
    }

    /// 进图：这一局刷几个、叫什么（和队伍栏同一套点名）、什么兵种 / 难度，各自的外观（没设的是 null，顺序同 names），
    /// 同阵营的兵种（pack.json escort.allies，没配 = 空数组）
    static object Raid(SaveServer saves, MongoId sessionId)
    {
        var s = Read(saves, sessionId);
        var allies = EscortFriends.Current?.Allies ?? new List<string>();
        if (s == null || s.Count == 0)
            return new { count = 0, names = new List<string>(), role = (string?)null, difficulty = "normal", looks = new List<EscortLook?>(), allies };
        var picked = s.Picked;
        return new
        {
            count = s.Count, names = picked.Select(i => Nick(s.Names, i)).ToList(), role = s.F.Role, difficulty = s.F.Difficulty,
            looks = EscortLooksRouter.For(s.Profile, picked), allies
        };
    }

    /// 刷到人了：订单清零，回变量给客户端照抄进本局和菜单的档案
    static async Task<object> Consume(SaveServer saves, ISptLogger<EscortPartyRouter> log, MongoId sessionId)
    {
        var s = Read(saves, sessionId);
        if (s == null) return new { vars = new Dictionary<string, int>() };
        var vars = Write(s, 0, 0);
        await Shared.SaveQuietly(saves, log, sessionId, "AI 队友订单", "AI teammate order");
        return new { vars };
    }

    /// 被点名的干员编号（1～max）。count 给 -1 = 只看掩码；位数和 count 对不上（对话下的单没点名）就按前 count 个
    static List<int> Picked(int mask, int count, int max)
    {
        var bits = Enumerable.Range(1, max).Where(i => (mask & (1 << (i - 1))) != 0).ToList();
        return count < 0 || bits.Count == count ? bits : Enumerable.Range(1, count).ToList();
    }

    /// 队伍栏上的 aid → 掩码（只认 9900001～990000max）
    static int Mask(IEnumerable<string> members, int max)
    {
        var mask = 0;
        foreach (var aid in members)
            if (int.TryParse(aid, out var a) && a > EscortFriends.AidBase && a <= EscortFriends.AidBase + max)
                mask |= 1 << (a - EscortFriends.AidBase - 1);
        return mask;
    }

    static int Get(Dictionary<MongoId, int>? vars, MongoId id) => vars != null && vars.TryGetValue(id, out var v) ? v : 0;

    static string Aid(int i) => (EscortFriends.AidBase + i).ToString();

    static string Nick(List<string> names, int i) => i - 1 < names.Count ? names[i - 1] : "#" + i;
}
