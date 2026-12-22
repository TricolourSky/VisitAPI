using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;

namespace VisitAPI.Server;

/// 读包里 `hints\*.json`（编辑器保存时从包里手写的 `.hints` 编出来），原样回给客户端（GET /visitapi/hints）。
/// 一条 = 什么时候弹（走到某处 / 进图 / 任务状态 / 目标打勾 / 对话结束）+ 标题 / 正文的文案键 + 可选 `once`（弹过记档案的变量）；
/// 文字跟着每条走（`titles` / `texts`），由 LocaleInjector 登记进原生文案表。窗口是原生的 Player.TriggerTutorialHint，判断和弹窗全在客户端。
public class HintRouter
{
    static List<JsonElement>? cached;
    static readonly object Gate = new();

    /// 全部提示（第一次要时读包），路由在 PackDataRouter
    internal static List<JsonElement> Load(ISptLogger<HintRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var list = new List<JsonElement>();
            ContentPacks.EachItem(log, "hints", FileLabel.Kind, (h, _) => list.Add(h.Clone()));
            return cached = list;
        }
    }

    /// 所有提示「弹过了」的档案变量（条目的 once）。⚠️ 普通战局撤离时 SPT 合并客户端的变量，但新手教程撤离不合并，
    /// 要靠 StoryState 把这些也抄回去，不然序章里弹过的提示下一局会再弹一次。
    public static List<MongoId> OnceVariables<T>(IReadOnlyList<PackInfo> packs, ISptLogger<T> log) =>
        ContentPacks.StringsAt(packs, "hints", OnceOf, "教程撤离后可能重弹提示", "hints may pop up again after the tutorial extraction", log).Select(id => new MongoId(id)).ToList();

    /// 一条提示的 once 变量（合法的 id）；没写给 null
    static string? OnceOf(JsonElement h) =>
        h.ValueKind == JsonValueKind.Object && h.TryGetProperty("once", out var v)
        && v.ValueKind == JsonValueKind.String && v.GetString() is { } id && MongoId.IsValidMongoId(id) ? id : null;
}
