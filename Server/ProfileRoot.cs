using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Eft.Profile;

namespace VisitAPI.Server;

/// 档案文件根上我们自己的 `"visitapi"` 一段（SptProfile 带 [JsonExtensionData]：存盘原样留着、不发给客户端、撤离合并碰不到）。
/// 各占一个键：对话好感记账 `standingApplied`（DialogueStanding）、AI 队友外观 `escortLooks`（EscortLooksRouter）。
/// ⚠️ 改这一段一律走 Edit，锁住这份档案：都是「读出整段 → 改自己的键 → 整段写回」，不锁的话同时来两个请求，后写的会盖掉先写的键
/// （丢了 standingApplied，下次存对话进度会把那几条好感再加一遍）。触发点写档案变量（TriggerOnceRouter / TriggerQuestRouter）也用同一把锁。
static class ProfileRoot
{
    const string Root = "visitapi";

    /// 只读：这一段的一份拷贝（从文件读进来是 JsonElement，写回去的也是）；没有回 null
    internal static JsonObject? Read(SptProfile? profile)
    {
        if (profile == null) return null;
        lock (profile)
        {
            if (profile.ExtensionData == null || !profile.ExtensionData.TryGetValue(Root, out var raw) || raw == null) return null;
            var text = raw is JsonElement e ? e.GetRawText() : JsonSerializer.Serialize(raw);
            return JsonNode.Parse(text) as JsonObject;
        }
    }

    /// 读改写：锁住档案，把这一段（没有就是空的）交给 edit 去改；edit 回 true 才写回（这一段里别的键原样留着）
    internal static void Edit(SptProfile profile, Func<JsonObject, bool> edit)
    {
        lock (profile)
        {
            var section = Read(profile) ?? new JsonObject();
            if (!edit(section)) return;
            profile.ExtensionData![Root] = JsonSerializer.SerializeToElement(section);
        }
    }
}
