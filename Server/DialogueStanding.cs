using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Inventory;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.InRaid;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 对话里加 / 减好感。原生对话动作里没有改好感的，所以编译器把「选了这个选项」写成一个 Profile 变量（= 1），
/// 再把「变量 → 改哪个商人、改多少」写进内容包 standing\*.json；这里看到变量就改好感。
/// 三处会看（每个变量每份档案只算一次，记在档案根 visitapi.standingApplied）：大厅对话（SetDialogueProgress 后，同一个回包当场更新）、
/// 战局对话（撤离合并后，HandlePostRaidPmc）、开服把所有存档过一遍（兜底）。
/// ⚠️ 战局那处必须在撤离合并之后算：合并会拿客户端的好感盖掉服务端的（ApplyTraderStandingAdjustments）。
/// ⚠️ 记账放档案根、不放变量表：撤离时客户端的变量表会整个盖掉服务端的，记在变量里会被冲掉、重复加。
[Injectable]
public class DialogueStanding(ISptLogger<DialogueStanding> log, SaveServer saves, TradersTable traders, TraderHelper traderHelper)
{
    static DialogueStanding? Current;
    /// 档案根 "visitapi" 段里记账的键（读改写走 ProfileRoot）
    const string Key = "standingApplied";

    /// 好感变量 → 改哪个商人、改多少（内容包 standing\*.json；Label = 写它的那份文件）
    readonly Dictionary<MongoId, (MongoId Trader, double Delta, string Label)> changes = new();
    bool patched;

    /// 读内容包的好感表，有内容才挂补丁
    public void Load(IReadOnlyList<PackInfo> packs)
    {
        Current = this;
        changes.Clear();
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "standing"))
                LoadFile($"{pack.Name}/standing/{Path.GetFileName(file)}", file);
        if (changes.Count > 0) Patch();
    }

    /// 读一份 standing 文件：{ "变量id": { "trader": 商人id, "delta": 数 } }；同一个变量前面的文件写过的点名、先来的赢
    void LoadFile(string label, string file)
    {
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                var trader = entry.Value.TryGetProperty("trader", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var ok = entry.Value.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Number;
                if (!MongoId.IsValidMongoId(entry.Name) || trader == null || !MongoId.IsValidMongoId(trader) || !ok)
                { log.Warning($"[VisitAPI] 好感表 {label} 的 {entry.Name} 写得不对，跳过 / Standing table {label}: {entry.Name} is written wrong; skipped"); continue; }
                if (!traders.ContainsKey(new MongoId(trader)))
                    log.Warning($"[VisitAPI] 好感表 {label}：商人 {trader} 不在商人表里（那个商人的模组没装？），选到也不会改"
                        + $" / Standing table {label}: trader {trader} isn't in the trader table (is that trader's mod installed?), so picking it changes nothing");
                if (changes.TryGetValue(new MongoId(entry.Name), out var first))
                {
                    log.Error($"[VisitAPI] 好感变量 {entry.Name} 在 {first.Label} 和 {label} 里都有，用前者 / Standing variable {entry.Name} is in both {first.Label} and {label}; using the first");
                    continue;
                }
                changes[new MongoId(entry.Name)] = (new MongoId(trader), d.GetDouble(), label);
            }
        }
        catch (Exception e) { log.Error($"[VisitAPI] 好感表 {label} 读不动，整个文件跳过 / Standing table {label} can't be read; the whole file is skipped: {e.Message}"); }
    }

    /// 开服把所有存档过一遍，有改动就存盘；一份档坏了只跳这一份
    public async Task ReconcileAllSaved()
    {
        if (changes.Count == 0) return;
        var n = 0;
        foreach (var (id, profile) in saves.GetProfiles())
        {
            try { n += Apply(profile, id, "开服补算", "startup catch-up"); }
            catch (Exception e) { log.Error($"[VisitAPI] 存档 {id} 开服补算对话好感失败，这一份跳过 / Catching up dialogue standing at startup failed for profile {id}; this one is skipped: {e}"); }
        }
        if (n > 0) await saves.SaveAsync(CancellationToken.None);
    }

    /// 一份档案：选过、还没算的好感变量逐条改好感，返回算了几条。
    /// 「读记账 → 改好感 → 写记账」整个锁在这份档案上（ProfileRoot.Edit），同时来两次也只算一次。where / whereEn = 日志里的「哪里算的」中英各一份
    internal int Apply(SptProfile? profile, MongoId sessionId, string where, string whereEn)
    {
        var pmc = profile?.CharacterData?.PmcData;
        if (profile == null || pmc?.Variables == null || pmc.TradersInfo == null || changes.Count == 0) return 0;
        var n = 0;
        ProfileRoot.Edit(profile, section => (n = ApplyNew(pmc!, sessionId, where, whereEn, section)) > 0);
        return n;
    }

    /// 锁里跑：记账里没有、又选过的好感变量逐条改好感，记进记账（section 里的 standingApplied）。返回算了几条
    int ApplyNew(PmcData pmc, MongoId sessionId, string where, string whereEn, JsonObject section)
    {
        var applied = Applied(section);
        var n = 0;
        foreach (var (variable, change) in changes)
        {
            if (applied.Contains(variable.ToString())) continue;
            if (!pmc.Variables!.TryGetValue(variable, out var value) || value < 1) continue;
            applied.Add(variable.ToString());     // 算过就记；商人不在档案里、这一条出错也不再重试
            n++;
            // 逐条兜：一条抛了不能让前面已经加上的好感漏记账（漏了下次会再加一遍）
            try { AddStanding(pmc, sessionId, change.Trader, change.Delta, where, whereEn); }
            catch (Exception e) { log.Error($"[VisitAPI] 对话好感（{where}）：变量 {variable} 改商人 {change.Trader} 好感出错，这一条不再重算"
                + $" / Dialogue standing ({whereEn}): changing trader {change.Trader}'s standing for variable {variable} failed; this one won't be retried: {e.Message}"); }
        }
        if (n > 0)
            section[Key] = new JsonArray(applied.OrderBy(s => s, StringComparer.Ordinal).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return n;
    }

    /// 加好感不封顶；减好感不减到 0 以下，已经是负的就不再往下减
    void AddStanding(PmcData pmc, MongoId sessionId, MongoId trader, double delta, string where, string whereEn)
    {
        if (!pmc.TradersInfo!.TryGetValue(trader, out var info) || info == null)
        {
            log.Warning($"[VisitAPI] 对话好感（{where}）：档案里没有商人 {Label(trader)}，{delta:+0.###;-0.###} 没加上"
                + $" / Dialogue standing ({whereEn}): the profile has no trader {Label(trader)}, so {delta:+0.###;-0.###} wasn't added");
            return;
        }
        var old = info.Standing ?? 0;
        var target = delta >= 0 ? old + delta : Math.Max(Math.Min(old, 0), old + delta);
        if (target != old) traderHelper.AddStandingToTrader(sessionId, trader, target - old);
    }

    string Label(MongoId id) => Shared.TraderLabel(traders, id);

    /// 档案根上 visitapi.standingApplied：算过的好感变量
    static HashSet<string> Applied(JsonObject section)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (section[Key] is JsonArray list)
            foreach (var node in list)
                if (node?.GetValueKind() == JsonValueKind.String) set.Add(node.GetValue<string>());
        return set;
    }

    void Patch()
    {
        if (patched) return;
        var harmony = new HarmonyLib.Harmony("com.sora.visitapi.server.standing");
        foreach (var (what, whatEn, target, postfix) in new (string, string, Func<MethodBase>, string)[]
                 {
                     ("大厅对话", "lobby dialogue", Hooks.DialogueTarget, nameof(Hooks.AfterDialogue)),
                     ("战局对话（撤离合并后）", "raid dialogue (after the raid is merged)", Hooks.RaidTarget, nameof(Hooks.AfterRaid))
                 })
            if (Shared.Hook(log, harmony, target, typeof(Hooks), null, postfix,
                    _ => $"[VisitAPI] 对话好感挂完一查没挂上，{what}选到的好感不会改（开服时会补算） / The dialogue standing hook didn't stick, so standing picked in {whatEn} won't change (it's caught up at startup)",
                    e => $"[VisitAPI] 对话好感挂不上，{what}选到的好感不会改（开服时会补算） / Couldn't hook dialogue standing, so standing picked in {whatEn} won't change (it's caught up at startup): {e.Message}"))
                patched = true;
    }

    /// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，不走 SPT 的 AbstractPatch（见 StoryState.HookPatches）。
    public static class Hooks
    {
        public static MethodBase DialogueTarget() =>
            typeof(InventoryController).GetMethod(nameof(InventoryController.SetDialogueProgress), BindingFlags.Instance | BindingFlags.Public,
                [typeof(PmcData), typeof(SaveDialogueStateRequest), typeof(MongoId), typeof(ItemEventRouterResponse)])
            ?? throw new MissingMethodException(nameof(InventoryController), nameof(InventoryController.SetDialogueProgress));

        public static MethodBase RaidTarget() =>
            typeof(LocationLifecycleService).GetMethod("HandlePostRaidPmc", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(LocationLifecycleService), "HandlePostRaidPmc");

        // Safely 自己会记异常；这里再兜一层，不能让存对话进度 / 撤离本身失败
        public static void AfterDialogue(MongoId sessionId)
        {
            try { Current?.Safely(null, sessionId, "大厅对话", "lobby dialogue"); }
            catch { }
        }

        public static void AfterRaid(MongoId sessionId, SptProfile fullServerProfile)
        {
            try { Current?.Safely(fullServerProfile, sessionId, "战局对话", "raid dialogue"); }
            catch { }
        }
    }

    /// 补丁里调：档案没给就按会话取；出错只记日志
    void Safely(SptProfile? profile, MongoId sessionId, string where, string whereEn)
    {
        try { Apply(profile ?? saves.GetProfile(sessionId), sessionId, where, whereEn); }
        catch (Exception e) { log.Error($"[VisitAPI] 对话好感（{where}）算失败 / Dialogue standing ({whereEn}) failed: {e.Message}"); }
    }
}
