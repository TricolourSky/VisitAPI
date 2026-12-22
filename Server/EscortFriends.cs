using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Dialog;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using VisitAPI.Compiler;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// AI 队友的好友：剧情解锁队友后（变量 `escort_max` ≥ 1），好友列表末尾多出干员（aid 9900001～4，Savage、30 级），主菜单「邀请至队伍」里能看到。
/// 挂 DialogueController.GetFriendList 后缀（客户端两条好友路由最后都调它）；SPT 的队伍路由是空壳，进队 / 队伍栏由 EscortPartyRouter + 客户端 EscortParty 做。
/// 设置在 pack.json 的 `escort`：{ role 兵种, difficulty 难度（没写 normal）, names, nameTypes 取名字的兵种, excludeNames, allies 不互打的兵种名（不分大小写） }。
[Injectable(typePriority: OnLoadOrder.PostLoad)]
public class EscortFriends(BotTable bots, SaveServer saves, ISptLogger<EscortFriends> log) : IOnLoad
{
    /// Harmony 补丁是静态方法，拿不到依赖注入，只能从这里取
    internal static EscortFriends? Current;

    internal const int Max = 4;
    internal const int AidBase = 9900000;
    /// 名字池凑不够四个时补
    static readonly string[] Spare = { "Cipher", "Dusk", "Banshee", "Wraith" };

    List<string> pool = new();
    /// 各剧本名（内容包 dialogue\ 下的文件名 = .dlg 文件名）；变量按剧本分 id
    List<string> scripts = new();

    /// 进图刷的兵种（pack.json escort.role）和难度（escort.difficulty，没写 normal）
    internal string? Role { get; private set; }
    internal string Difficulty { get; private set; } = "normal";
    /// 同阵营的兵种名（pack.json escort.allies，去空白、去重）
    internal List<string> Allies { get; private set; } = new();

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 内容包没配 escort：AI 队友不会出现在好友里
            var escort = Config();
            if (escort == null) return Task.CompletedTask;
            pool = Pool(escort.Value);
            scripts = Scripts();
            Role = Text(escort.Value, "role");
            Difficulty = Text(escort.Value, "difficulty") ?? "normal";
            Allies = Strings(escort.Value, "allies").Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Current = this;
            Hook();
        }
        catch (Exception e) { log.Error($"[VisitAPI] AI 队友（好友列表）没装上 / AI teammates (friend list) not loaded: {e.Message}"); }
        return Task.CompletedTask;
    }

    /// 第一个配了 escort 的内容包的 pack.json → escort。一个包的 pack.json 坏了只跳过它，不连累别的包
    JsonElement? Config()
    {
        foreach (var pack in ContentPacks.All(log))
        {
            var file = Path.Combine(pack.Folder, "pack.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = ContentPacks.ParseFile(file);
                if (doc.RootElement.TryGetProperty("escort", out var e) && e.ValueKind == JsonValueKind.Object) return e.Clone();
            }
            catch (Exception ex) { log.Warning($"[VisitAPI] AI 队友：内容包 {pack.Name} 的 pack.json 读不动，跳过它的 escort"
                + $" / AI teammates: content pack {pack.Name}'s pack.json can't be read, so its escort is skipped: {ex.Message}"); }
        }
        return null;
    }

    /// 洗牌前的名字池：names，或 nameTypes（默认 role）兵种的代号；剔掉 excludeNames，去重，按序号排（洗牌结果才稳定）
    List<string> Pool(JsonElement escort)
    {
        var names = Strings(escort, "names");
        if (names.Count == 0)
        {
            var types = Strings(escort, "nameTypes");
            if (types.Count == 0 && escort.TryGetProperty("role", out var role)) types.Add((role.GetString() ?? "").ToLowerInvariant());
            foreach (var t in types)
                if (bots.Types.TryGetValue(t, out var type) && type?.FirstNames != null) names.AddRange(type.FirstNames);
                else log.Warning($"[VisitAPI] AI 队友名字：兵种 {t} 没有名字表，跳过 / AI teammate names: bot type {t} has no name list; skipped");
        }
        var exclude = new HashSet<string>(Strings(escort, "excludeNames"), StringComparer.OrdinalIgnoreCase);
        var list = names.Where(n => !string.IsNullOrWhiteSpace(n) && !exclude.Contains(n))
                        .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        foreach (var s in Spare)
            if (list.Count < Max && !list.Contains(s)) list.Add(s);
        return list;
    }

    /// 所有剧本名（内容包 dialogue\ 下的文件名 = .dlg 文件名）
    List<string> Scripts() =>
        ContentPacks.All(log)
            .SelectMany(p => ContentPacks.DataFiles(p, "dialogue"))
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Distinct().ToList();

    /// 某剧本里这个变量名的 id，和编译器 Ids.Make("var", 剧本, 名字) 同算法
    internal static MongoId VarId(string script, string name) => new(Ids.Make("var", script, name));

    /// 干员 i（1～4）在好友 / 队伍栏里的 _id
    internal static MongoId OperativeId(int i) => new(Ids.Make("visitapi.escort", "operative", i.ToString()));

    void Hook()
    {
        var target = typeof(DialogueController).GetMethod(nameof(DialogueController.GetFriendList), new[] { typeof(MongoId) })
                     ?? throw new MissingMethodException("DialogueController.GetFriendList(MongoId) 找不到 / DialogueController.GetFriendList(MongoId) not found");
        var harmony = new HarmonyLib.Harmony("com.sora.visitapi.server.escort");
        harmony.Patch(target, postfix: new HarmonyLib.HarmonyMethod(typeof(EscortFriends), nameof(Postfix)));
        var mine = HarmonyLib.Harmony.GetPatchInfo(target)?.Postfixes.Count(p => p.owner == harmony.Id) ?? 0;
        if (mine == 0) log.Error("[VisitAPI] 好友列表补丁挂完一查没挂上，AI 队友不会出现在好友里 / The friend list hook didn't stick, so AI teammates won't show among friends");
    }

    /// ⚠️ 参数名要和原方法一致（Harmony 按名字对）
    static void Postfix(MongoId sessionId, GetFriendListDataResponse __result) => Current?.Append(sessionId, __result);

    /// 好友列表末尾补上解锁了的 AI 队友（没有档案的会话不加）
    void Append(MongoId sessionId, GetFriendListDataResponse? response)
    {
        try
        {
            var profile = Shared.FindProfile(saves, sessionId);
            if (response == null || profile == null) return;
            int count;
            lock (profile) count = Unlock(profile.CharacterData?.PmcData?.Variables).count;   // 和写档案变量同一把锁（EscortPartyRouter.Write）
            if (count == 0) return;
            response.Friends ??= new List<UserDialogInfo>();
            var names = Names(sessionId.ToString());
            for (var i = 1; i <= Math.Min(count, names.Count); i++)
            {
                var id = OperativeId(i);
                if (response.Friends.Any(f => f.Id.Equals(id))) continue;
                response.Friends.Add(Operative(id, AidBase + i, names[i - 1]));
            }
        }
        catch (Exception e) { log.Error($"[VisitAPI] 好友列表加 AI 队友失败，这次不加 / Adding AI teammates to the friend list failed; not added this time: {e.Message}"); }
    }

    /// 解锁了几个、是哪个剧本解锁的：各剧本 escort_max 取最大（夹在 0～4）。订单变量跟着这个剧本走（见 EscortPartyRouter）
    internal (int count, string? script) Unlock(Dictionary<MongoId, int>? vars)
    {
        if (vars == null) return (0, null);
        var n = 0;
        string? home = null;
        foreach (var s in scripts)
            if (vars.TryGetValue(VarId(s, "escort_max"), out var v) && v > n) (n, home) = (v, s);
        return (Math.Clamp(n, 0, Max), home);
    }

    /// 按档案 id 定种子，从名字池里洗出前四个（MD5("visitapi.escort|档案id") 前 4 字节当种子）
    internal List<string> Names(string profileId)
    {
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("visitapi.escort|" + profileId));
        var rng = new Random(BitConverter.ToInt32(hash, 0));
        var a = pool.ToList();
        for (var i = 0; i < Math.Min(Max, a.Count); i++)
        {
            var j = rng.Next(i, a.Count);
            (a[i], a[j]) = (a[j], a[i]);
        }
        return a.Take(Max).ToList();
    }

    static UserDialogInfo Operative(MongoId id, int aid, string name) => new()
    {
        Id = id,
        Aid = aid,
        Info = new UserDialogDetails
        {
            Nickname = name,
            Side = "Savage",
            Level = 30,
            MemberCategory = MemberCategory.Default,
            SelectedMemberCategory = MemberCategory.Default
        }
    };

    static string? Text(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim() : null;

    static List<string> Strings(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
}
