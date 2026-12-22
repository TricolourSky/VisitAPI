using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VisitAPI.DlgConvert;

/// 把 24 位任务 id 换成人能读的别名（任务 JSON 里的 QuestName）；给不出别名的（任务文件里没这条）留着原始 id，不瞎编。
public class QuestAliases
{
    readonly Dictionary<string, string> byId = new();
    public List<string> Warnings { get; } = new();

    /// 读一个任务 JSON（`{ "<id>": { "QuestName": "...", ... }, ... }`），严格读：命令行用这个。
    public void Load(string path) => Load(path, default);

    /// 同上，读法由调用方给：编辑器的转换按钮用宽松读法（允许尾逗号和注释，同编辑器 / 编译器读任务库）。
    public void Load(string path, JsonDocumentOptions options)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path), options);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

        var taken = new HashSet<string>(byId.Values);
        foreach (var q in doc.RootElement.EnumerateObject())
        {
            if (q.Value.ValueKind != JsonValueKind.Object) continue;
            if (!q.Value.TryGetProperty("QuestName", out var n) || n.ValueKind != JsonValueKind.String) continue;
            var alias = Sanitize(n.GetString());
            if (alias.Length == 0) continue;
            byId[q.Name] = Unique(alias, taken);
        }
    }

    /// 别名要能当一个「词」用：掐掉首尾空白、把中间的空白换成下划线、去掉会和语法冲突的字符。
    static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var s = Regex.Replace(name.Trim(), @"\s+", "_");
        return Regex.Replace(s, @"[<>|""#,=]", string.Empty);
    }

    static string Unique(string alias, HashSet<string> taken)
    {
        if (taken.Add(alias)) return alias;
        for (var n = 2; ; n++)
        {
            var candidate = $"{alias}_{n}";
            if (taken.Add(candidate)) return candidate;
        }
    }

    /// 查不到就原样返回传进来的 id。
    public string Resolve(string id) => byId.GetValueOrDefault(id, id);

    public bool IsKnown(string id) => byId.ContainsKey(id);

    /// 这份文档实际用到的 id → 别名，按别名排序，用来写文件头的 `quest` 声明。
    public IEnumerable<KeyValuePair<string, string>> Used(IEnumerable<string> ids) =>
        ids.Distinct().Where(IsKnown).Select(id => new KeyValuePair<string, string>(id, byId[id]))
           .OrderBy(kv => kv.Value, System.StringComparer.Ordinal);
}
