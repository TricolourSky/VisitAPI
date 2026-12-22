using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 内容包任务用到的商人。VisitAPI 不登记商人（自定义商人由作者自己的商人模组登记），这里只按 id 认。
static class PackTraders
{
    /// 包任务里用到的非原版商人，按任务进表的先后、不重复：任务奖励里 TraderUnlock 的；withGivers 时再加上任务自己的商人。
    public static List<string> Used(TemplateTable templates, bool withGivers)
    {
        var vanilla = Vanilla();
        var ids = new List<string>();
        void Add(string? id)
        {
            if (id != null && MongoId.IsValidMongoId(id) && !vanilla.Contains(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        }
        foreach (var qid in QuestInjector.PackQuestIds)
        {
            if (!templates.Quests.TryGetValue(qid, out var quest) || quest == null) continue;
            if (withGivers && !quest.TraderId.IsEmpty) Add(quest.TraderId.ToString());
            if (quest.Rewards == null) continue;
            foreach (var r in quest.Rewards.Values.SelectMany(l => l ?? []))
                if (r?.Type == RewardType.TraderUnlock) Add(r.Target);
        }
        return ids;
    }

    /// 原版的旁白说话人 trader_story：SPT 的 Traders 常量里没有它，单独补上
    const string Storyteller = "6864e812f9fe664cb8b8e152";

    /// SPT 自带的原版商人 id：Traders 里的常量 + trader_story（SPT 以后加的商人要等它补进 Traders 才认得）
    static HashSet<string> Vanilla()
    {
        var set = typeof(Traders).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(MongoId))
            .Select(f => f.GetValue(null)?.ToString() ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        set.Add(Storyteller);
        return set;
    }
}

/// 给老档案补包任务用到的商人的 TradersInfo 条目（PackLoader 在任务进表之后调）。
/// ⚠️ SPT 建档时建 TradersInfo，之后只在客户端取商人列表时补缺的；下发任务列表时「档案里没有这个商人」= 整条任务不发（QuestHelper）→ 开服先补，不赌登录时先取哪个。
/// 记录自己构造（见 NewRecord，数照 SPT 建档的模板给），不调 ResetTrader（它会顺手按档案模板重设跳蚤封禁）。
[Injectable]
public class TraderProfiles(SaveServer saves, TradersTable traders, TemplateTable templates, ISptLogger<TraderProfiles> log)
{
    /// 每个档案缺哪个补哪个；商人表里没有的不补（那个商人的模组没装，QuestInjector 已经点过名）。
    public void FillSaved()
    {
        var ids = PackTraders.Used(templates, withGivers: true).Select(id => new MongoId(id))
            .Where(id => traders.TryGetValue(id, out var t) && t?.Base != null).ToList();
        if (ids.Count == 0) return;
        foreach (var (sessionId, profile) in saves.GetProfiles())
        {
            var pmc = profile?.CharacterData?.PmcData;
            if (pmc?.Info?.Side == null || pmc.TradersInfo == null) continue;
            var template = TemplateOf(profile!.ProfileInfo?.Edition, pmc.Info.Side);
            foreach (var id in ids.Where(id => !pmc.TradersInfo.ContainsKey(id)))
            {
                try { pmc.TradersInfo.TryAdd(id, NewRecord(id, traders[id].Base!, template)); }
                catch (Exception e) { log.Error($"[VisitAPI] 给档案 {sessionId} 补商人 {id} 失败 / Adding trader {id} to profile {sessionId} failed: {e.Message}"); }
            }
        }
    }

    /// SPT 建档用的那份商人模板：档案版本 + 阵营 → templates.Profiles[版本] 的 bear / usec 的 trader（同 ProfileHelper.GetProfileTemplateForSide）；版本不在模板表里给 null
    ProfileTraderTemplate? TemplateOf(string? edition, string side) =>
        edition != null && templates.Profiles.TryGetValue(edition, out var sides) && sides != null
            ? (string.Equals(side, "bear", StringComparison.OrdinalIgnoreCase) ? sides.Bear : sides.Usec)?.Trader
            : null;

    /// 一条新的商人记录，数照 SPT 建档（TraderHelper.ResetTrader）：等级 = initialLoyaltyLevel[商人]（没有 1）、销售额 = initialSalesSum、
    /// 好感见 Standing；锁不锁照 base.json 的 unlockedByDefault。模板拿不到按 1 级、0 销售额、0 好感
    static TraderInfo NewRecord(MongoId id, TraderBase b, ProfileTraderTemplate? t) => new()
    {
        Disabled = false,
        LoyaltyLevel = t?.InitialLoyaltyLevel?.GetValueOrDefault(id, 1) ?? 1,
        SalesSum = t?.InitialSalesSum ?? 0,
        Standing = Standing(id, t),
        NextResupply = b.NextResupply,
        Unlocked = b.UnlockedByDefault
    };

    /// 起始好感：模板 initialStanding 里这个商人的，没有用 "default"，都没有 0（同 TraderHelper.GetStartingStanding）
    static double Standing(MongoId id, ProfileTraderTemplate? t) =>
        t?.InitialStanding is { } map && (map.TryGetValue(id.ToString(), out var v) || map.TryGetValue("default", out v)) ? v ?? 0 : 0;
}

/// 解锁前不出现在商人列表的商人（客户端 LockedTraderHide 没解锁时把它们拿掉）：内容包任务奖励里解锁的非原版商人。原版商人还是灰卡。
public static class HiddenTraders
{
    static readonly object Gate = new();
    static List<string>? cached;

    /// 开服后第一次问时算好（那时内容包的任务都已灌进任务表，unlockTraderOnReady 也已翻成原生 TraderUnlock）
    public static List<string> Get(TemplateTable templates)
    {
        lock (Gate) return cached ??= PackTraders.Used(templates, withGivers: false);
    }
}

/// `GET /visitapi/traders`：见 HiddenTraders。
[Injectable]
public class TraderListRouter(JsonUtil jsonUtil, HttpResponseUtil httpResponse, TemplateTable templates)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/traders",
            (url, info, sessionId, output, ct) =>
                ValueTask.FromResult<object>(httpResponse.GetBody(HiddenTraders.Get(templates))),
            typeof(PackRequest))
    ]);
