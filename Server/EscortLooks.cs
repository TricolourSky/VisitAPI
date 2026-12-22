using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;

namespace VisitAPI.Server;

/// 设一个干员的外观的请求。四格都空 = 换回兵种原样
public class EscortLookRequest : IRequestData
{
    /// 干员编号 1～4（= 好友 / 队伍栏的 aid 9900001～4）
    [JsonPropertyName("operative")] public int Operative { get; set; }
    [JsonPropertyName("upper")] public string? Upper { get; set; }
    [JsonPropertyName("lower")] public string? Lower { get; set; }
    [JsonPropertyName("head")] public string? Head { get; set; }
    [JsonPropertyName("voice")] public string? Voice { get; set; }
}

/// 一个干员的外观：上衣套装、裤子套装、头、语音（外观表里的 id）。空的那一格进图时保持兵种原样
public sealed class EscortLook
{
    [JsonPropertyName("upper")] public string? Upper { get; set; }
    [JsonPropertyName("lower")] public string? Lower { get; set; }
    [JsonPropertyName("head")] public string? Head { get; set; }
    [JsonPropertyName("voice")] public string? Voice { get; set; }

    [JsonIgnore]
    public bool Empty => Upper == null && Lower == null && Head == null && Voice == null;
}

/// AI 队友外观：每个干员一套（上衣、裤子、头、语音），存在档案根的 "visitapi" 段（见 ProfileRoot）：
/// "escortLooks": { "1": { "upper", "lower", "head", "voice" } }（键 = 干员编号 1～4）。
/// 进图：EscortPartyRouter 的 /raid 把这一局点到的干员的外观一起回给客户端（For），客户端放人之前换档案、补加载模型。
/// POST /visitapi/escort/look：设一个干员的外观，只认外观表里真有、种类对得上的 id，有一格不对整条不存（目前客户端没有调用方）。
[Injectable]
public class EscortLooksRouter(JsonUtil jsonUtil, HttpResponseUtil http, SaveServer saves, TemplateTable templates, ISptLogger<EscortLooksRouter> log)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/visitapi/escort/look",
            async (url, info, sessionId, output, ct) =>
                http.GetBody(await Set(saves, templates, log, sessionId, info as EscortLookRequest)),
            typeof(EscortLookRequest))
    ])
{
    /// 档案根 "visitapi" 段里放外观的键（读改写走 ProfileRoot，和对话好感的记账共用那一段）
    const string Key = "escortLooks";

    /// 外观表里各种类的父节点（_parent）：上衣套装、裤子套装、头、语音
    const string UpperSuite = "5cd944ca1388ce03a44dc2a4", LowerSuite = "5cd944d01388ce000a659df9";
    const string HeadNode = "5cc085e214c02e000c6bea67", VoiceNode = "5fc100cf95572123ae738483";

    static readonly JsonSerializerOptions Compact = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// 进图：这几个干员（编号 1～4，顺序同 picked）各自的外观，没设的是 null
    internal static List<EscortLook?> For(SptProfile? profile, IEnumerable<int> operatives)
    {
        var all = All(profile);
        return operatives.Select(i => all.TryGetValue(i, out var look) && !look.Empty ? look : null).ToList();
    }

    /// 档案里存的全部外观：干员编号 → 外观
    internal static Dictionary<int, EscortLook> All(SptProfile? profile) => Looks(ProfileRoot.Read(profile));

    /// "visitapi" 那一段里的外观表
    static Dictionary<int, EscortLook> Looks(JsonObject? section)
    {
        var result = new Dictionary<int, EscortLook>();
        if (section?[Key] is not JsonObject looks) return result;
        foreach (var (name, node) in looks)
            if (int.TryParse(name, out var i) && node is JsonObject o)
                result[i] = o.Deserialize<EscortLook>() ?? new EscortLook();
        return result;
    }

    /// 写进 "visitapi" 那一段（段里别的键原样留着，由 ProfileRoot 写回档案）；空外观不存
    static void Store(JsonObject section, Dictionary<int, EscortLook> looks)
    {
        var map = new JsonObject();
        foreach (var (i, look) in looks.OrderBy(kv => kv.Key))
            if (!look.Empty) map[i.ToString()] = JsonSerializer.SerializeToNode(look, Compact);
        section[Key] = map;
    }

    static async Task<object> Set(SaveServer saves, TemplateTable t, ISptLogger<EscortLooksRouter> log, MongoId sessionId, EscortLookRequest? r)
    {
        var profile = Shared.FindProfile(saves, sessionId);
        if (profile == null) return new { ok = false, errors = new List<string> { "没有这个档案 / no such profile" } };
        if (r == null || r.Operative < 1 || r.Operative > EscortFriends.Max)
            return new { ok = false, errors = new List<string> { $"干员编号只能是 1～{EscortFriends.Max} / the operative number must be 1–{EscortFriends.Max}" } };
        var look = new EscortLook { Upper = Clean(r.Upper), Lower = Clean(r.Lower), Head = Clean(r.Head), Voice = Clean(r.Voice) };
        var errors = Check(t, look);
        if (errors.Count > 0)
        {
            log.Warning($"[VisitAPI] AI 队友 {r.Operative} 号外观没存 / AI teammate {r.Operative}'s look wasn't saved: {string.Join("；", errors)}");
            return new { ok = false, errors };
        }
        var operative = r.Operative;
        ProfileRoot.Edit(profile, section =>
        {
            var all = Looks(section);
            all[operative] = look;
            Store(section, all);
            return true;
        });
        await Shared.SaveQuietly(saves, log, sessionId, "AI 队友外观", "AI teammate look");
        return new { ok = true, operative = r.Operative, look };
    }

    static string? Clean(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();

    /// 每一格：外观表里要有、种类要对（父节点）
    static List<string> Check(TemplateTable t, EscortLook look)
    {
        var errors = new List<string>();
        Kind(t, look.Upper, UpperSuite, "上衣", "top", errors);
        Kind(t, look.Lower, LowerSuite, "裤子", "trousers", errors);
        Kind(t, look.Head, HeadNode, "头", "head", errors);
        Kind(t, look.Voice, VoiceNode, "语音", "voice", errors);
        return errors;
    }

    static void Kind(TemplateTable t, string? id, string parent, string what, string whatEn, List<string> errors)
    {
        if (id == null) return;
        if (!MongoId.IsValidMongoId(id)) errors.Add($"{what} {id} 不是 24 位 id / {whatEn} {id} isn't a 24-character id");
        else if (!t.Customization.TryGetValue(new MongoId(id), out var item) || item == null) errors.Add($"{what} {id} 不在外观表里 / {whatEn} {id} isn't in the customization table");
        else if (item.Parent != parent) errors.Add($"{what} {id} 种类不对（{item.Name}） / {whatEn} {id} is the wrong kind ({item.Name})");
    }
}
