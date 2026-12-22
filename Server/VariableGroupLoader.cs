using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 内容包的变量组 `variables\*.json` 并进原生变量组表。格式同原生 `variableGroups.json`：`[ { "id": "<组id>", "variables": ["<成员id>", …] } ]`（都是 24 位 id）。
/// 「组的值 = 成员之和」原生自己算（客户端取 `/client/variable/group`、服务端判章节也现算），所以不往档案里写。剧本里引用组 / 成员，变量名要写 24 位 id。
[Injectable]
public class VariableGroupLoader(ISptLogger<VariableGroupLoader> log, TemplateTable templates)
{
    /// 各包 variables\ 里的变量组并进原生表
    public void Load(IReadOnlyList<PackInfo> packs)
    {
        foreach (var pack in packs)
            foreach (var file in ContentPacks.DataFiles(pack, "variables"))
                LoadFile(file, $"{pack.Name}/variables/{Path.GetFileName(file)}");
    }

    /// 读一个变量组文件；读不动整个文件跳过。
    void LoadFile(string file, string label)
    {
        try
        {
            using var doc = ContentPacks.ParseFile(file);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                log.Error($"[VisitAPI] 变量组 {label}：最外层要是数组 [ {{ \"id\", \"variables\" }}, … ]（原生 variableGroups.json 的格式），整个文件跳过"
                    + $" / Variable groups {label}: the top level must be an array [ {{ \"id\", \"variables\" }}, … ] (the format of the native variableGroups.json); the whole file is skipped");
                return;
            }
            foreach (var g in doc.RootElement.EnumerateArray()) Add(g, label);
        }
        catch (Exception e)
        {
            log.Error($"[VisitAPI] 变量组 {label} 读不动，整个文件跳过 / Variable groups {label} can't be read; the whole file is skipped: {e.Message}");
        }
    }

    /// 一组：id 和成员都要是 24 位 id、至少一个成员；表里已有同 id（原版 42 组或前一个包）点名、先来的赢
    void Add(JsonElement group, string label)
    {
        var id = Shared.Str(group, "id");
        if (id is not { Length: 24 } || !MongoId.IsValidMongoId(id))
        {
            log.Error($"[VisitAPI] 变量组 {label} 里有一组的 id 不是 24 位 id（{id ?? "没写"}），跳过 / Variable groups {label}: a group's id isn't a 24-character id ({id ?? "missing"}); skipped");
            return;
        }
        var members = group.TryGetProperty("variables", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(m => m.ValueKind == JsonValueKind.String ? m.GetString() : null).ToList()
            : new List<string?>();
        if (members.Count == 0 || members.Any(m => m is not { Length: 24 } || !MongoId.IsValidMongoId(m)))
        {
            log.Error($"[VisitAPI] 变量组 {id}（{label}）的 variables 要是一组 24 位变量 id、至少一个，跳过"
                + $" / The variables of variable group {id} ({label}) must be a list of at least one 24-character variable id; skipped");
            return;
        }
        if (templates.VariableGroups.Any(g => string.Equals(g.Id.ToString(), id, StringComparison.OrdinalIgnoreCase)))
        {
            log.Error($"[VisitAPI] 变量组 {id}（{label}）原生表里已经有了（原版的或前一个包的），用先来的"
                + $" / Variable group {id} ({label}) is already in the native table (stock or from an earlier pack); using the one that came first");
            return;
        }
        templates.VariableGroups.Add(new VariableGroupData { Id = new MongoId(id), Variables = members.Select(m => new MongoId(m!)).ToList() });
    }
}
