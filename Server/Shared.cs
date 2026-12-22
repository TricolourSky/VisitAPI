using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 服务端各处共用的小工具（读 JSON、任务数据、档案、网址名、挂补丁）。
/// 读内容包文件的工具在 ContentPacks，24 位 id 用编译器那份 Ids.Make（csproj 链接进来的 Compiler\Ids.cs）。
static class Shared
{
    /// 对象里 key 那一项的字符串；不是对象、没有这一项、不是字符串都给 null
    internal static string? Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// 任务数据里的 visitapi 段（编辑器写的扩展字段）；没写、不是对象给 null
    internal static JsonElement? Visit(Quest quest) =>
        quest.ExtensionData != null && quest.ExtensionData.TryGetValue("visitapi", out var raw)
        && raw is JsonElement { ValueKind: JsonValueKind.Object } v ? v : null;

    /// 任务数据里写的 QuestName（去掉首尾空白）；任务不在表里、没写都给 null
    internal static string? QuestName(TemplateTable templates, MongoId id) =>
        templates.Quests.TryGetValue(id, out var q) && q?.ExtensionData != null
        && q.ExtensionData.TryGetValue("QuestName", out var n) && n is JsonElement { ValueKind: JsonValueKind.String } s
            ? s.GetString()?.Trim()
            : null;

    /// 日志里的商人：「id（名字）」；商人表里没有、没有名字就只写 id
    internal static string TraderLabel(TradersTable traders, MongoId id) =>
        traders.TryGetValue(id, out var t) && t?.Base?.Nickname is { Length: > 0 } nick ? $"{id}（{nick}）" : id.ToString();

    /// 条件的 `target`：可能是单个字符串，也可能是数组，两种都取第一个；没有给 null
    internal static string? FirstTarget(QuestCondition? c) =>
        c?.Target?.IsItem == true ? c.Target.Item : c?.Target?.List?.FirstOrDefault();

    /// 这个会话的档案，没有给 null。⚠️ SaveServer.GetProfile 对不存在的档案直接抛（服务端重启后游戏没重登、带旧会话来），所以先问有没有
    internal static SptProfile? FindProfile(SaveServer saves, MongoId sessionId) =>
        saves.ProfileExists(sessionId) ? saves.GetProfile(sessionId) : null;

    /// 存这个会话的档案；存不上只记一行警告（what / whatEn = 改了什么，中英各一份；下次存档时会带上）
    internal static async Task SaveQuietly<T>(SaveServer saves, ISptLogger<T> log, MongoId sessionId, string what, string whatEn)
    {
        try { await saves.SaveProfileAsync(sessionId); }
        catch (Exception e) { log.Warning($"[VisitAPI] {what}已改，存档没存上（下次存档时会带上） / {whatEn} changed, but the profile wasn't saved (it goes out with the next save): {e.Message}"); }
    }

    /// 文件名 → 网址里那一段：ASCII 字母数字和 _ - 留着，别的一律换成 _（图片、声音的网址都用它）。
    /// ⚠️ 必须和编译器的 NativeEmitter.Safe 一模一样：台词里的图名是编译器按它换的，服务端按这里的规则在包里找，不一样就换不上、图取不到。
    /// 原生对话图的文件名都是 24 位 id、没空格；包里的图常叫 `Narrate 1.png` 这种，空格进了网址就断。
    internal static string Safe(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString();
    }

    /// 相对 SPT_Runtime（服务端当前目录）的路径、正斜杠：客户端 / 原生按 <游戏根>\SPT_Runtime\<路径> 拼
    internal static string Relative(string path) =>
        Path.GetRelativePath(Directory.GetCurrentDirectory(), path).Replace('\\', '/');

    /// 网址在 SPT 图片登记表里的键，查法同 ImageRouter：第一个点号起截掉、解码、转小写
    internal static string RouteKey(string url) => Uri.UnescapeDataString(url.Split('.')[0]).ToLowerInvariant();

    /// 用 Harmony 给原方法挂前缀 / 后缀（patches 类里叫这个名字的静态方法，不挂的给 null），挂完马上查一遍要挂的是不是都挂上了。挂上了回 true。
    /// 没挂上各记一行 Error，整句由调用方给：挂完一查没挂上记 missing、挂的时候出错记 failed。
    /// ⚠️ 不用 SPT 的 AbstractPatch.Enable()：它比对「调用方程序集」，对不上就静默跳过、不报错
    internal static bool Hook<T>(ISptLogger<T> log, HarmonyLib.Harmony harmony, Func<MethodBase> target, Type patches, string? prefix, string? postfix,
        Func<MethodBase, string> missing, Func<Exception, string> failed)
    {
        try
        {
            var method = target();
            harmony.Patch(method, prefix: prefix == null ? null : new HarmonyLib.HarmonyMethod(patches, prefix),
                postfix: postfix == null ? null : new HarmonyLib.HarmonyMethod(patches, postfix));
            var info = HarmonyLib.Harmony.GetPatchInfo(method);
            var mine = (prefix == null || info?.Prefixes.Any(p => p.owner == harmony.Id) == true)
                && (postfix == null || info?.Postfixes.Any(p => p.owner == harmony.Id) == true);
            if (!mine) log.Error(missing(method));
            return mine;
        }
        catch (Exception e)
        {
            log.Error(failed(e));
            return false;
        }
    }
}
