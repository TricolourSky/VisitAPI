using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using VisitAPI.Compiler;

namespace VisitAPI.Server;

/// 把任务上的两个 visitapi 字段翻成原生奖励（在服务端翻，编辑器直接写的包也适用）：
/// unlockDialogue: ["商人id", …] → rewards.Success 加 TraderDialogueUnlock（SPT 发奖励时置 TradersInfo[商人].dialogueAvailable = true，撤离合并只抄好感、不会冲掉它）；
/// setVariables: { "Started" | "Success" | "Fail": { "24位变量id": 整数 } } → 对应状态的 GlobalVariable（SPT 在接 / 交 / 失败任务时写档案变量并随回包下发）。
/// unlockLocations 不支持，写了只报一行提示。
/// ⚠️ 战局里交的任务：撤离时 SPT 拿客户端那份档案的变量整个盖服务端（HandlePostRaidPmc），客户端局内交任务时若没本地加这条变量就会被冲掉。
[Injectable]
public class NativeRewards(ISptLogger<NativeRewards> log, TemplateTable templates, TradersTable traders)
{
    /// 商人 → 解锁它对话的任务（GET /visitapi/dialoguegates，客户端拿它决定自定义商人的「访问」灰不灰）。
    /// 路由是静态的、拿不到注入，所以放静态表；开服时建一次，之后只读。
    internal static readonly Dictionary<string, List<string>> DialogueGates = new(StringComparer.OrdinalIgnoreCase);

    /// setVariables 写到的变量 id：新手教程撤离不合并档案，要靠 StoryState 抄回去（PackLoader 把它传进去）
    public HashSet<MongoId> VariableIds { get; } = new();

    static readonly string[] Buckets = ["Started", "Success", "Fail"];

    /// 原版 quests.json 里这两种奖励都写着这三个模式（gameMode），照抄，免得客户端按模式筛奖励时漏掉
    static readonly string[] GameModes = ["regular", "pve", "pvp-season"];

    /// 任务都进表之后调：visitapi.unlockDialogue / setVariables 翻成原生奖励，记下解锁对话的门表
    public void Apply(IReadOnlyList<QuestInjector.InjectedFile> files)
    {
        DialogueGates.Clear();
        VariableIds.Clear();
        foreach (var id in files.SelectMany(f => f.Quests))
        {
            if (!templates.Quests.TryGetValue(id, out var quest) || quest == null) continue;
            if (Shared.Visit(quest) is { } v)
            {
                AddDialogueUnlocks(id, quest, v);
                AddVariableRewards(id, quest, v);
                if (v.TryGetProperty("unlockLocations", out _))
                    log.Warning($"[VisitAPI] 任务 {id} 写了 unlockLocations（任务解锁地图），5.0 不支持这个字段，已忽略"
                        + $" / Quest {id} has unlockLocations (a quest unlocking maps); 5.0 doesn't support this field, so it's ignored");
            }
            RecordGates(id, quest);
        }
    }

    /// unlockDialogue：数组里每个 24 位商人 id 一条 Success 奖励。商人不在表里照加（SPT 发奖励时也只警告），但提示一声
    void AddDialogueUnlocks(MongoId questId, Quest quest, JsonElement v)
    {
        if (!v.TryGetProperty("unlockDialogue", out var list)) return;
        if (list.ValueKind != JsonValueKind.Array)
        {
            log.Warning($"[VisitAPI] 任务 {questId} 的 unlockDialogue 不是一组商人 id，没有生效 / The unlockDialogue of quest {questId} isn't a list of trader ids, so it does nothing");
            return;
        }
        foreach (var item in list.EnumerateArray())
        {
            var trader = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (trader is not { Length: 24 } || !MongoId.IsValidMongoId(trader))
            {
                log.Warning($"[VisitAPI] 任务 {questId} 的 unlockDialogue 里「{item}」不是商人 id，跳过 / “{item}” in the unlockDialogue of quest {questId} isn't a trader id; skipped");
                continue;
            }
            if (!traders.ContainsKey(new MongoId(trader)))
                log.Warning($"[VisitAPI] 任务 {questId} 要解锁对话的商人 {trader} 不在商人表里（那个商人的模组没装？），奖励照加"
                    + $" / Trader {trader}, whose dialogue quest {questId} unlocks, isn't in the trader table (is that trader's mod installed?); the reward is added anyway");
            AddReward(questId, quest, "Success", RewardType.TraderDialogueUnlock, trader, null);
        }
    }

    /// setVariables：键只认 Started / Success / Fail（失败类状态都落在 Fail，SPT 失败时发的就是 Fail 桶）；值取整（SPT 发奖励时 Convert.ToInt32）
    void AddVariableRewards(MongoId questId, Quest quest, JsonElement v)
    {
        if (!v.TryGetProperty("setVariables", out var map)) return;
        if (map.ValueKind != JsonValueKind.Object)
        {
            log.Warning($"[VisitAPI] 任务 {questId} 的 setVariables 不是 {{ 状态: {{ 变量: 值 }} }}，没有生效 / The setVariables of quest {questId} isn't {{ status: {{ variable: value }} }}, so it does nothing");
            return;
        }
        foreach (var bucket in map.EnumerateObject())
        {
            var name = Buckets.FirstOrDefault(b => string.Equals(b, bucket.Name, StringComparison.OrdinalIgnoreCase));
            if (name == null || bucket.Value.ValueKind != JsonValueKind.Object)
            {
                log.Warning($"[VisitAPI] 任务 {questId} 的 setVariables 里「{bucket.Name}」不认（只认 Started / Success / Fail），跳过"
                    + $" / “{bucket.Name}” in the setVariables of quest {questId} isn't recognized (only Started / Success / Fail); skipped");
                continue;
            }
            foreach (var pair in bucket.Value.EnumerateObject())
            {
                if (pair.Name.Length != 24 || !MongoId.IsValidMongoId(pair.Name) || pair.Value.ValueKind != JsonValueKind.Number)
                {
                    log.Warning($"[VisitAPI] 任务 {questId} 的 setVariables.{name} 里「{pair.Name}」不是「24 位变量 id: 数字」，跳过"
                        + $" / “{pair.Name}” in setVariables.{name} of quest {questId} isn't “24-character variable id: number”; skipped");
                    continue;
                }
                VariableIds.Add(new MongoId(pair.Name));
                AddReward(questId, quest, name, RewardType.GlobalVariable, pair.Name, Math.Round(pair.Value.GetDouble()));
            }
        }
    }

    /// 往任务某个状态桶里补一条原生奖励（同桶同类型同目标已有就不重复加）。
    /// 写法照原版 quests.json 的同类奖励；id 每次开服都一样（Ids.Make，同编译器）。
    /// ⚠️ 三个桶读任务时已由 QuestInjector.FillRequired 补齐：SPT 发奖励时直接 quest.Rewards[状态]，缺桶会抛。
    void AddReward(MongoId questId, Quest quest, string bucket, RewardType type, string target, double? value)
    {
        var list = quest.Rewards![bucket];
        if (list.Any(r => r?.Type == type && string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase))) return;
        list.Add(new Reward
        {
            Id = new MongoId(Ids.Make("visitapi.reward", $"{questId}/{bucket}/{type}/{target}")),
            Type = type,
            Target = target,
            Value = value,
            Index = list.Count,
            Unknown = false,
            GameMode = GameModes,
            AvailableInGameEditions = new HashSet<string>(),
            IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false
        });
    }

    /// 包里任务（翻完以后）所有 TraderDialogueUnlock 奖励都记进门表：作者直接照原生写的奖励也算，客户端看门不用管它从哪来
    static void RecordGates(MongoId questId, Quest quest)
    {
        foreach (var reward in (quest.Rewards ?? new Dictionary<string, List<Reward>>()).Values.SelectMany(l => l ?? []))
        {
            if (reward?.Type != RewardType.TraderDialogueUnlock || reward.Target is not { Length: 24 } trader) continue;
            if (!DialogueGates.TryGetValue(trader, out var quests)) DialogueGates[trader] = quests = new List<string>();
            if (!quests.Contains(questId.ToString())) quests.Add(questId.ToString());
        }
    }
}

/// GET /visitapi/dialoguegates → { "商人id": ["任务id", …] }：被任务「解锁对话」奖励点名的商人，和点名它的任务。
/// 客户端：没被点名 = 一直能访问；被点名 = 档案 dialogueAvailable 为真、或点名的任务有一条 Success 才能访问。
[Injectable]
public class DialogueGateRouter(JsonUtil jsonUtil, HttpResponseUtil httpResponse)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/dialoguegates",
            (url, info, sessionId, output, ct) =>
                ValueTask.FromResult<object>(httpResponse.GetBody(NativeRewards.DialogueGates)),
            typeof(PackRequest))
    ]);
