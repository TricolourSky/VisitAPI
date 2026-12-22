using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;

namespace VisitAPI.Server;

/// 读包里 `effects\*.json`（作者手写，对话结束给玩家上的身体效果：挫伤 / 视野变窄 / 眩晕 / 迷失方向），回给客户端（GET /visitapi/effects）。
/// 一条 = { id, talk: { script, node }, contusion?: { seconds, strength }, tunnelVision?: { seconds }, stun?: …, disorientation?: … }。
/// 唯一的加工：talk 的节点换成那个节点第一句台词的 id（talk.line，用 SpawnRouter.LineOf：先找这条效果自己的包，加话剧本也认），客户端执行到这一句记下、对话框关了上效果。
public class EffectRouter
{
    static List<JsonElement>? cached;
    static readonly object Gate = new();

    /// 全部效果（第一次要时读包），路由在 PackDataRouter
    internal static List<JsonElement> Load(ISptLogger<EffectRouter> log)
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            var list = new List<JsonElement>();
            using var scripts = new ParsedScripts();
            ContentPacks.EachItem(log, "effects", FileLabel.Folder, (e, label, pack) => list.Add(Resolve(e, label, pack, log, scripts)));
            return cached = list;
        }
    }

    /// `talk: { script, node }` → 加上 `talk.line`（节点第一句台词 id）；找不到报错、原样返回（客户端跳过这一条）
    static JsonElement Resolve(JsonElement e, string label, PackInfo pack, ISptLogger<EffectRouter> log, ParsedScripts scripts)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("talk", out var talk) || talk.ValueKind != JsonValueKind.Object) return e.Clone();
        var script = Shared.Str(talk, "script");
        var node = Shared.Str(talk, "node");
        var line = script == null || node == null ? null : SpawnRouter.LineOf(script, node, pack, log, scripts);
        if (line == null)
        {
            log.Error($"[VisitAPI] {label}：效果 {Shared.Str(e, "id") ?? "?"} 的 talk 找不到剧本 {script ?? "（没写 script）"} 的节点 <{node ?? "没写 node"}>，这条不生效"
                + $" / {label}: the talk of effect {Shared.Str(e, "id") ?? "?"} can't find node <{node ?? "no node given"}> of script {script ?? "(no script given)"}; this one does nothing");
            return e.Clone();
        }
        var o = JsonNode.Parse(e.GetRawText())!.AsObject();
        o["talk"]!["line"] = line;
        using var fixedDoc = JsonDocument.Parse(o.ToJsonString());
        return fixedDoc.RootElement.Clone();
    }
}
