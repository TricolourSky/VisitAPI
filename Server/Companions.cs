using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Generators.Bot;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Bot;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Bots;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;

namespace VisitAPI.Server;

public class CompanionTicketRequest : IRequestData
{
    [JsonPropertyName("name")] public string? Name { get; set; }
}

/// 战局同伴：读包里 `companions\<名字>.json`（作者手写），借一个原版 BOSS 兵种当底子（role），生成档案时换成文件写的名字、外观 / 语音（appearance）、
/// 各部位血量（health）、装备（equipment）、子弹（ammo）、武器预设（weapon）、备用弹匣数（magazines）、瞄准（aimLike）；换好再发，客户端照原生加载模型包。
/// 认同伴靠票：客户端生成前领票（CompanionRouter），这个会话下一波同兵种的生成每一个都换成同伴；没票、别的兵种、过期的照原样生成。
[Injectable(typePriority: OnLoadOrder.PostLoad)]
public class Companions(JsonUtil json, TemplateTable templates, BotTable bots, ISptLogger<Companions> log) : IOnLoad
{
    internal sealed class Def
    {
        public string Name = "", Role = "", Source = "";
        /// `aimLike`：瞄准 / 开枪照哪个兵种，见 ApplyAim
        public string? AimLike;
        public MongoId? Body, Feet, Hands, Head, Voice;
        public double Health;
        public readonly Dictionary<EquipmentSlots, MongoId> Equipment = new();
        public readonly Dictionary<string, MongoId> Ammo = new();
        public Dictionary<double, double>? Magazines;
        public List<Item> Weapon = new();
    }

    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取
    internal static Companions? Current;
    /// 票多久内有效（客户端领了票马上生成；进图时生成可能排在原生兵后面，留宽一点）
    const double TicketSeconds = 120;

    readonly Dictionary<string, Def> defs = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<MongoId, (Def def, DateTime until)> tickets = new();
    /// 认了票的那一波（生成参数对象 → 同伴）。TryGenerateSingleBot 拿到的就是这个对象（GenerateBotWave 原样传下去）
    static readonly ConditionalWeakTable<BotGenerationDetails, Def> marked = new();
    /// ⚠️ 这个线程正在生成的是谁（TryGenerateSingleBot → PrepareAndGenerateBot → GenerateBot 是同一个线程里同步调下去的，所以用 ThreadStatic 传）
    [ThreadStatic] static Def? current;

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            Load();
            Current = this;
            foreach (var d in defs.Values) ApplyAim(d);
            if (defs.Count > 0) Hook();
        }
        catch (Exception e) { log.Error($"[VisitAPI] 战局同伴没装上 / Raid companions not loaded: {e.Message}"); }
        return Task.CompletedTask;
    }

    /// 静态补丁里记日志用（主构造函数的参数从静态方法里点不出来）
    void Warn(string message) => log.Warning(message);
    void Fail(string message) => log.Error(message);

    // ───────────────────────── 读 companions\*.json ─────────────────────────

    /// 各包 companions\ 里的同伴；同一个名字两份的点名、先来的赢
    void Load()
    {
        foreach (var pack in ContentPacks.All(log))
            foreach (var file in ContentPacks.DataFiles(pack, "companions"))
            {
                var label = $"{pack.Name}/companions/{Path.GetFileName(file)}";
                try
                {
                    using var doc = ContentPacks.ParseFile(file);
                    var errors = new List<string>();
                    var d = Read(doc.RootElement, label, errors);
                    if (errors.Count > 0) { log.Error($"[VisitAPI] 战局同伴 {label} 没装上 / Raid companion {label} not loaded: {string.Join("；", errors)}"); continue; }
                    if (defs.TryGetValue(d.Name, out var first))
                    {
                        log.Error($"[VisitAPI] 战局同伴 {d.Name} 在 {first.Source} 和 {label} 里都有，用前者 / Raid companion {d.Name} is in both {first.Source} and {label}; using the first");
                        continue;
                    }
                    defs[d.Name] = d;
                }
                catch (Exception e) { log.Error($"[VisitAPI] 战局同伴 {label} 读不动，跳过 / Raid companion {label} can't be read; skipped: {e.Message}"); }
            }
    }

    Def Read(JsonElement r, string label, List<string> errors)
    {
        var d = new Def { Name = Shared.Str(r, "name")?.Trim() ?? "", Role = Shared.Str(r, "role")?.Trim() ?? "", Source = label };
        if (d.Name.Length == 0) errors.Add("没写 name / name is missing");
        if (d.Role.Length == 0) errors.Add("没写 role（底子兵种，比如 bossWedge） / role is missing (the base bot type, e.g. bossWedge)");
        ReadLook(r, d, errors);
        if (r.TryGetProperty("health", out var h) && h.ValueKind == JsonValueKind.Number) d.Health = h.GetDouble();
        ReadEquipment(r, d, errors);
        ReadAmmo(r, d, errors);
        d.Magazines = ReadWeights(r, "magazines", errors);
        if (r.TryGetProperty("weapon", out var w) && w.ValueKind == JsonValueKind.Array)
            d.Weapon = json.Deserialize<List<Item>>(w.GetRawText()) ?? new List<Item>();
        if (d.Weapon.Count > 0 && !string.IsNullOrEmpty(d.Weapon[0].ParentId)) errors.Add("weapon 第一件要是枪本身（不写 parentId） / the first item in weapon must be the gun itself (no parentId)");
        d.AimLike = Shared.Str(r, "aimLike")?.Trim();
        return d;
    }

    /// aimLike 只改这一档：原版底子兵种不用这一档，所以改它 = 只改同伴；同伴的刷兵条目要写 `difficulty: impossible` 才吃得到
    const string AimLevel = "impossible";

    /// `aimLike`：把底子兵种 AimLevel 那一档的瞄准（Aiming）、开枪（Shoot）、散布（Scattering）换成另一个兵种同一档的。
    /// 客户端开局一次拿全部兵种的难度表（/singleplayer/settings/bot/difficulties），服务端开服时改好就行。
    void ApplyAim(Def d)
    {
        if (string.IsNullOrEmpty(d.AimLike)) return;
        var src = Level(d.AimLike);
        var dst = Level(d.Role);
        if (src?.Aiming == null || src.Shoot == null || src.Scattering == null || dst == null)
        {
            log.Error($"[VisitAPI] 战局同伴 {d.Name}：兵种表里找不到 {d.AimLike} 或 {d.Role} 的「{AimLevel}」档（或者缺瞄准 / 开枪 / 散布），瞄准照 {d.Role} 原样"
                + $" / Raid companion {d.Name}: the bot table has no “{AimLevel}” level for {d.AimLike} or {d.Role} (or it lacks aiming / shooting / scattering), so aiming stays as {d.Role}'s");
            return;
        }
        dst.Aiming = Clone(src.Aiming)!;
        dst.Shoot = Clone(src.Shoot)!;
        dst.Scattering = Clone(src.Scattering)!;
    }

    /// 兵种表里这个兵种 AimLevel 那一档的设置；没有返回 null
    DifficultyCategories? Level(string role)
    {
        var types = bots.Types;
        if (types == null || !types.TryGetValue(role.ToLowerInvariant(), out var type) || type?.BotDifficulty == null) return null;
        return type.BotDifficulty.TryGetValue(AimLevel, out var level) ? level : null;
    }

    /// 深拷一份（两个兵种不共用同一个设置对象）
    T? Clone<T>(T? o) where T : class => o == null ? null : json.Deserialize<T>(json.Serialize(o));

    static void ReadLook(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("appearance", out var a) || a.ValueKind != JsonValueKind.Object) return;
        d.Body = Id(a, "body", errors);
        d.Feet = Id(a, "feet", errors);
        d.Hands = Id(a, "hands", errors);
        d.Head = Id(a, "head", errors);
        d.Voice = Id(a, "voice", errors);
    }

    static void ReadEquipment(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("equipment", out var e) || e.ValueKind != JsonValueKind.Object) return;
        foreach (var p in e.EnumerateObject())
        {
            if (!Enum.TryParse<EquipmentSlots>(p.Name, out var slot)) { errors.Add($"equipment 里的 {p.Name} 不是装备格的名字 / {p.Name} in equipment isn't an equipment slot name"); continue; }
            if (Id(e, p.Name, errors) is { } tpl) d.Equipment[slot] = tpl;
        }
    }

    static void ReadAmmo(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("ammo", out var a) || a.ValueKind != JsonValueKind.Object) return;
        foreach (var p in a.EnumerateObject())
            if (Id(a, p.Name, errors) is { } tpl) d.Ammo[p.Name] = tpl;
    }

    /// `{ "2": 1, "3": 2 }`（几个 → 权重），同 SPT 兵种文件 generation 的 weights
    static Dictionary<double, double>? ReadWeights(JsonElement r, string key, List<string> errors)
    {
        if (!r.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        var map = new Dictionary<double, double>();
        foreach (var p in w.EnumerateObject())
            if (double.TryParse(p.Name, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n)
                && p.Value.ValueKind == JsonValueKind.Number) map[n] = p.Value.GetDouble();
            else errors.Add($"{key} 里的「{p.Name}」看不懂（写成 \"几个\": 权重） / can't read “{p.Name}” in {key} (write it as \"count\": weight)");
        return map;
    }

    static MongoId? Id(JsonElement o, string key, List<string> errors)
    {
        var s = Shared.Str(o, key)?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (MongoId.IsValidMongoId(s)) return new MongoId(s);
        errors.Add($"{key} 的「{s}」不是 24 位 id / “{s}” in {key} isn't a 24-character id");
        return null;
    }

    // ───────────────────────── 票 ─────────────────────────

    /// POST /visitapi/companion/ticket：这个会话下一波同兵种的生成按这位同伴来（TicketSeconds 秒内有效；一个会话只记一张，再领一次就换新的）
    internal object Ticket(MongoId sessionId, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !defs.TryGetValue(name.Trim(), out var d))
        {
            log.Warning($"[VisitAPI] 战局同伴「{name}」没有定义（任务包 companions\\ 里没有这个 name），这一次照底子兵种原样生成"
                + $" / Raid companion “{name}” isn't defined (no such name in the packs' companions\\); this time it spawns as the base bot type");
            return new { ok = false, error = "no such companion" };
        }
        tickets[sessionId] = (d, DateTime.UtcNow.AddSeconds(TicketSeconds));
        return new { ok = true };
    }

    // ───────────────────────── 挂到 SPT 的生成上 ─────────────────────────

    void Hook()
    {
        var harmony = new Harmony("com.sora.visitapi.server.companions");
        var hooked = 0;
        hooked += Patch(harmony, AccessTools.Method(typeof(BotController), "GenerateBotWave"), nameof(WavePrefix), null);
        hooked += Patch(harmony, AccessTools.Method(typeof(BotController), "TryGenerateSingleBot"), nameof(SinglePrefix), nameof(SinglePostfix));
        hooked += Patch(harmony, AccessTools.Method(typeof(BotGenerator), "GenerateBot"), nameof(DressPrefix), null);
        if (hooked != 3) log.Error($"[VisitAPI] 战局同伴的生成补丁只挂上 {hooked}/3 个，同伴会照底子兵种原样生成 / Only {hooked}/3 raid companion spawn hooks took, so companions spawn as their base bot type");
    }

    int Patch(Harmony harmony, System.Reflection.MethodInfo? target, string prefix, string? postfix)
    {
        if (target == null) { log.Error($"[VisitAPI] 战局同伴：SPT 里找不到要挂的方法（{prefix}） / Raid companions: the method to hook isn't in SPT ({prefix})"); return 0; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(Companions), prefix),
            postfix: postfix == null ? null : new HarmonyMethod(typeof(Companions), postfix));
        var info = Harmony.GetPatchInfo(target);
        var ok = info != null && info.Prefixes.Any(p => p.owner == harmony.Id);
        if (!ok) log.Error($"[VisitAPI] 战局同伴：{target.DeclaringType?.Name}.{target.Name} 挂完一查没挂上 / Raid companions: the hook on {target.DeclaringType?.Name}.{target.Name} didn't stick");
        return ok ? 1 : 0;
    }

    /// 这一波是不是领了票的同伴：是就记下这一波、只生成要的个数（⚠️ 参数名要和原方法一致，Harmony 按名字对）
    static void WavePrefix(MongoId sessionId, GenerateCondition generateRequest, BotGenerationDetails botGenerationDetails)
    {
        try
        {
            if (!tickets.TryGetValue(sessionId, out var t) || generateRequest == null
                || !string.Equals(generateRequest.Role, t.def.Role, StringComparison.OrdinalIgnoreCase)) return;
            if (!tickets.TryRemove(sessionId, out t)) return;
            if (DateTime.UtcNow > t.until)
            {
                Current?.Warn($"[VisitAPI] 战局同伴 {t.def.Name} 的票过期了，这一波 {generateRequest.Role} 照原样生成"
                    + $" / Raid companion {t.def.Name}'s ticket expired; this wave of {generateRequest.Role} spawns as usual");
                return;
            }
            marked.AddOrUpdate(botGenerationDetails, t.def);
            botGenerationDetails.BotCountToGenerate = Math.Max(1, generateRequest.Limit);
        }
        catch (Exception e) { Current?.Warn($"[VisitAPI] 战局同伴认票出错，这一波照原样生成 / Checking a raid companion ticket failed; this wave spawns as usual: {e.Message}"); }
    }

    /// 生成一个兵之前：属于认了票的那一波就记进这个线程的 current（DressPrefix 换模板、SinglePostfix 定名字）
    static void SinglePrefix(BotGenerationDetails generationDetails) =>
        current = generationDetails != null && marked.TryGetValue(generationDetails, out var d) ? d : null;

    /// 名字最后再定一次（SPT 起名可能给重名的加后缀）
    static void SinglePostfix(BotBase __result)
    {
        var d = current;
        current = null;
        if (d == null || __result?.Info == null) return;
        try { __result.Info.Nickname = d.Name; }
        catch (Exception e) { Current?.Warn($"[VisitAPI] 战局同伴 {d.Name} 生成后收尾出错 / Finishing raid companion {d.Name} after it spawned failed: {e.Message}"); }
    }

    /// 改这一次生成用的兵种模板副本。⚠️ SPT 只拷一层：血量、技能、名字、武器 / 装备预设、配件权重和数据库共用，只能整个换掉、不能就地改（不然这个兵种以后刷的兵全跟着变）
    static void DressPrefix(BotType botJsonTemplate)
    {
        var d = current;
        if (d == null || botJsonTemplate == null) return;
        try { Current?.Dress(botJsonTemplate, d); }
        catch (Exception e) { Current?.Fail($"[VisitAPI] 战局同伴 {d.Name} 的模板没换全，这一个可能带着 {d.Role} 原来的东西"
            + $" / Raid companion {d.Name}: the template wasn't fully swapped, so this one may still carry {d.Role}'s own things: {e.Message}"); }
    }

    // ───────────────────────── 换模板 ─────────────────────────

    void Dress(BotType t, Def d)
    {
        t.FirstNames = new List<string> { d.Name };
        t.LastNames = new List<string>();
        Look(t.BotAppearance, d);
        if (d.Health > 0) t.BotHealth = t.BotHealth with { BodyParts = new List<BodyPart> { Parts(d.Health) } };
        Gear(t, d);
        if (d.Magazines != null) t.BotGeneration.Items.Magazines = new GenerationData { Weights = new(d.Magazines), Whitelist = new() };
    }

    /// ⚠️ 外观：外观表里没有的那一格不换（SPT 按身体 id 查外观表，查不到整只兵生成失败）
    void Look(Appearance a, Def d)
    {
        a.Body = One(a.Body, d.Body, "上衣", "top", d);
        a.Feet = One(a.Feet, d.Feet, "下装", "bottom", d);
        a.Hands = One(a.Hands, d.Hands, "手", "hands", d);
        a.Head = One(a.Head, d.Head, "头", "head", d);
        a.Voice = One(a.Voice, d.Voice, "语音", "voice", d);
    }

    Dictionary<MongoId, double> One(Dictionary<MongoId, double> was, MongoId? id, string what, string whatEn, Def d)
    {
        if (id == null) return was;
        if (templates.Customization.ContainsKey(id.Value)) return new Dictionary<MongoId, double> { [id.Value] = 1 };
        log.Warning($"[VisitAPI] 战局同伴 {d.Name}：{what} {id} 不在外观表里（带这件外观的模组没装？），这一格照 {d.Role} 原样"
            + $" / Raid companion {d.Name}: {whatEn} {id} isn't in the customization table (is the mod that adds it installed?), so this slot stays as {d.Role}'s");
        return was;
    }

    static BodyPart Parts(double hp)
    {
        MinMax<double> M() => new(hp, hp);
        return new BodyPart { Head = M(), Chest = M(), Stomach = M(), LeftArm = M(), RightArm = M(), LeftLeg = M(), RightLeg = M() };
    }

    /// 装备：写了的格子只给那一样（必出），没写的格子清空、不出；子弹只给写的；武器用写的那套预设（SPT 的 weaponBuilds）
    static void Gear(BotType t, Def d)
    {
        var inv = t.BotInventory;
        foreach (var slot in inv.Equipment.Keys.ToList()) inv.Equipment[slot] = new Dictionary<MongoId, double>();
        foreach (var (slot, tpl) in d.Equipment) inv.Equipment[slot] = new Dictionary<MongoId, double> { [tpl] = 1 };
        var chances = t.BotChances.EquipmentChances;
        foreach (var key in chances.Keys.ToList())
            chances[key] = Enum.TryParse<EquipmentSlots>(key, out var s) && d.Equipment.ContainsKey(s) ? 100 : 0;
        foreach (var slot in d.Equipment.Keys) chances[slot.ToString()] = 100;
        if (d.Ammo.Count > 0) inv.Ammo = d.Ammo.ToDictionary(kv => kv.Key, kv => new Dictionary<MongoId, double> { [kv.Value] = 1 });
        if (d.Weapon.Count > 0)
            inv.WeaponBuilds = new Dictionary<MongoId, List<BotItemBuild>>
            {
                [d.Weapon[0].Template] = new List<BotItemBuild> { new() { Weight = 1, Items = d.Weapon } }
            };
    }
}

/// POST /visitapi/companion/ticket {name}：客户端生成同伴档案之前领票（见 Companions）
[Injectable]
public class CompanionRouter(JsonUtil jsonUtil, HttpResponseUtil http)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/companion/ticket",
            (url, info, sessionId, output, ct) => ValueTask.FromResult<object>(http.GetBody(
                Companions.Current?.Ticket(sessionId, (info as CompanionTicketRequest)?.Name)
                ?? new { ok = false, error = "companions not loaded" })),
            typeof(CompanionTicketRequest))
    ])
{
}
