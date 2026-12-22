using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static VisitAPI.Compiler.Lang;

namespace VisitAPI.Compiler;

/// 读译文文件 `<名字>.<语言码>.loc`：一行一条 `键 = 文本`，`#` 开头是注释（原文参考）。
/// 键由 dlgconvert 或编辑器存盘时生成，形如 `初遇.7`（节点名 ＋ 本节点内第几句）。
public static class LocFiles
{
    /// 游戏认识的语言码（SPT 的 database\locales\global 下那 20 份文件名）
    static readonly string[] GameLangs = ["ch", "cz", "en", "es", "es-mx", "fr", "ge", "hu", "in", "it", "jp", "kr", "pl", "po", "ro", "ru", "sk", "th", "tu", "vi"];

    /// 读 `.dlg` 旁边所有同名的 `.loc`，返回 语言码（小写）→ (键 → 文本)。
    public static Dictionary<string, Dictionary<string, string>> LoadBeside(string dlgPath, List<string> warnings)
    {
        var all = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.GetDirectoryName(Path.GetFullPath(dlgPath)) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(dlgPath);

        foreach (var file in Directory.GetFiles(dir, stem + ".*.loc").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            // 文件名是 <stem>.<lang>.loc，语言码就是去掉 .loc 之后剩下的扩展名；游戏的语言码全是小写，`X.EN.loc` 也算英文
            var lang = Path.GetExtension(Path.GetFileNameWithoutExtension(file)).TrimStart('.').ToLowerInvariant();
            if (lang.Length == 0) { warnings.Add(L($"{Path.GetFileName(file)}：看不出语言码，跳过", $"{Path.GetFileName(file)}: can't tell the language code; skipped")); continue; }
            if (!GameLangs.Contains(lang))
                warnings.Add(L($"{Path.GetFileName(file)}：「{lang}」不是游戏认识的语言码，这份译文哪门语言都用不上 —— "
                    + $"文件名要用游戏的语言码（中文是 .ch.loc，英文是 .en.loc；全部：{string.Join(" ", GameLangs)}）",
                    $"{Path.GetFileName(file)}: “{lang}” is not a language code the game knows, so this translation won't be used for any language — the file name must use the game's language code (Chinese is .ch.loc, English is .en.loc; all of them: {string.Join(" ", GameLangs)})"));
            all[lang] = Read(file, warnings);
        }
        return all;
    }

    /// 读一份 `.loc`。不是 UTF-8 存的（GBK / cp1251 / ANSI）坏字节读出来全是 �：照读，警告一句
    static Dictionary<string, string> Read(string file, List<string> warnings)
    {
        var lines = File.ReadLines(file).ToList();
        var bad = lines.FindIndex(l => l.Contains((char)0xFFFD));
        if (bad >= 0)
            warnings.Add(L($"{Path.GetFileName(file)} 第 {bad + 1} 行：读出来是乱码（�）—— 这个文件不是 UTF-8 存的（多半是 GBK / ANSI），用 UTF-8 重新存一次",
                $"{Path.GetFileName(file)} line {bad + 1}: reads as garbled text (�) — this file isn't saved as UTF-8 (most likely GBK / ANSI); save it again as UTF-8"));
        return Parse(lines, Path.GetFileName(file), warnings);
    }

    /// 一份 `.loc` 的内容 → 键 → 文本。编辑器存盘前拿它把刚生成的译文读回来核对，所以读法只有这一份
    public static Dictionary<string, string> Parse(IEnumerable<string> lines, string name, List<string> warnings)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        var lineNo = 0;

        foreach (var raw in lines)
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) { warnings.Add(L($"{name} 第 {lineNo} 行：没有等号，跳过 -> {line}", $"{name} line {lineNo}: no equals sign; skipped -> {line}")); continue; }

            var key = line[..eq].Trim();
            var text = line[(eq + 1)..].Trim();
            if (key.Length == 0) { warnings.Add(L($"{name} 第 {lineNo} 行：键是空的，跳过", $"{name} line {lineNo}: the key is empty; skipped")); continue; }
            if (rows.ContainsKey(key)) { warnings.Add(L($"{name} 第 {lineNo} 行：键 `{key}` 出现两次，用前面那条", $"{name} line {lineNo}: key `{key}` appears twice; the first one is used")); continue; }
            rows[key] = text;
        }
        return rows;
    }
}
