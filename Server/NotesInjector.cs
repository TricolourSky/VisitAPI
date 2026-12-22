using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Spt.Tables;
using VisitAPI.Compiler;

namespace VisitAPI.Server;

/// 建原生 `mainQuestNotes`：章节页和章节列表都是从它 build 的，一条日记都没有的章节在游戏里不出现。
/// 任务 `notes` 按状态指向日记 id，mainQuestNotes 把日记 id 归到某个 chapterId（章节任务的 id）。
/// 同时把目标打勾解锁的日记（`cond:<目标id>`）和相关物品（任务的 `visitapi.items` / `visitapi.noteLinks`）翻成原生写法。
[Injectable]
public class NotesInjector(ISptLogger<NotesInjector> log, TemplateTable templates, LocaleTable locales)
{
    /// 日记文字的原生键是 `<id> questNoteText`。
    const string NoteTextSuffix = " questNoteText";

    /// 一条要进表的日记：哪条任务的（章节占位行没有任务）、是不是「目标打勾解锁」（Condition = 目标 id）
    record NoteSpec(string Id, MongoId? Quest, string? Condition);

    IReadOnlyDictionary<MongoId, Dictionary<string, string>> conditionNotes = new Dictionary<MongoId, Dictionary<string, string>>();
    bool warnedLinkType;
    /// 报过「不在物品表里」的「任务/物品」：同一件坏物品每条日记都要查一遍，只报一次
    readonly HashSet<string> warnedItems = new(StringComparer.Ordinal);

    /// 建所有章节的日记。日记挂到「列着这条任务的那一章」（任务写在别的章节文件里也不挂错）；哪一章都没列的才挂到文件声明的章节。
    /// conditionNotes 是任务注入时摘下来的 `cond:` 日记（QuestInjector.ConditionNotes）。
    public void Build(IReadOnlyList<QuestInjector.InjectedFile> files, IReadOnlyDictionary<MongoId, Dictionary<string, string>> conditionNotes)
    {
        this.conditionNotes = conditionNotes;
        warnedItems.Clear();
        var listedIn = TaskChapters(files);
        WarnStartlessItems(listedIn);
        var byChapter = new Dictionary<MongoId, List<NoteSpec>>();
        foreach (var group in files.Where(g => g.Chapter != null))
            byChapter.TryAdd(group.Chapter!.Value, new List<NoteSpec>());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in files)
        {
            var orphans = 0;
            foreach (var questId in group.Quests)
                foreach (var note in NotesOf(questId).Where(n => seen.Add(n.Id)))
                {
                    MongoId? chapter = listedIn.TryGetValue(questId, out var c) ? c : group.Chapter;
                    if (chapter == null) { orphans++; continue; }
                    byChapter[chapter.Value].Add(note);
                }
            if (orphans > 0)
                log.Warning($"[VisitAPI] {group.Label} 里有 {orphans} 条日记，但没有标 chapter 的任务，"
                    + $"这些日记没地方挂，它的章节也不会在游戏里出现 / {group.Label} has {orphans} note(s) but no quest marked chapter, so these notes have nowhere to go and its chapter won't appear in game");
        }

        var added = byChapter.Sum(e => RegisterChapter(e.Key, e.Value));
        if (added == 0)
        {
            // 本来就没有标 chapter 的任务（只装加话包、只有支线）不用报；有章节却一条都没建上才是出错了
            if (byChapter.Count > 0) log.Warning("[VisitAPI] 有章节，却一条日记都没建上 —— 章节页是按 mainQuestNotes 建的，没有日记就没有章节"
                + " / There are chapters, but not a single note was built — the chapter page is built from mainQuestNotes, so no notes means no chapters");
            return;
        }

        AliasNoteText(byChapter.Values.SelectMany(v => v).Select(n => n.Id).ToList());
    }

    /// 一章的日记进表，返回建了几条。
    int RegisterChapter(MongoId chapter, List<NoteSpec> notes)
    {
        // ⚠️ 一条日记都没有的章节也得在 mainQuestNotes 里占一行：SPT 判「哪条任务是章节」只看这张表。
        // 不占的话章节被当普通任务发给客户端，客户端找不到章节就每帧刷 "is not included in any chapter"。
        // 占位日记 id 不挂在任何任务的 notes 上，永远解锁不到，剧情页不显示。
        var list = notes.Count > 0 ? notes : new List<NoteSpec> { new(Ids.Make("visitapi.chapter.marker", chapter.ToString()), null, null) };
        return Register(list, chapter);
    }

    /// 任务 → 列着它的章节（章节的 AvailableForFinish 里的 Quest 条件）。
    Dictionary<MongoId, MongoId> TaskChapters(IReadOnlyList<QuestInjector.InjectedFile> files)
    {
        var map = new Dictionary<MongoId, MongoId>();
        foreach (var chapter in files.Where(g => g.Chapter != null).Select(g => g.Chapter!.Value))
        {
            if (!templates.Quests.TryGetValue(chapter, out var q)) continue;
            foreach (var c in q.Conditions?.AvailableForFinish ?? [])
            {
                var target = Shared.FirstTarget(c);
                if (c?.ConditionType == "Quest" && target != null && MongoId.IsValidMongoId(target)) map.TryAdd(new MongoId(target), chapter);
            }
        }
        return map;
    }

    /// 一条任务的日记，按剧情页的顺序：开始 → 各目标打勾的（按目标顺序）→ 完成 / 失败…
    IEnumerable<NoteSpec> NotesOf(MongoId questId)
    {
        if (!templates.Quests.TryGetValue(questId, out var quest)) yield break;
        var byStatus = (quest.Notes ?? new Dictionary<string, object?>())
            .Select(kv => (Status: kv.Key, Id: kv.Value?.ToString()))
            .Where(kv => kv.Id is { Length: 24 })
            .ToList();
        static bool IsStart(string status) => status.Equals("Started", StringComparison.OrdinalIgnoreCase);
        foreach (var (_, id) in byStatus.Where(s => IsStart(s.Status))) yield return new NoteSpec(id!, questId, null);
        foreach (var note in ConditionNotesOf(questId, quest.Conditions?.AvailableForFinish)) yield return note;
        foreach (var (_, id) in byStatus.Where(s => !IsStart(s.Status))) yield return new NoteSpec(id!, questId, null);
    }

    /// 目标打勾解锁的日记，按目标顺序：`cond:<目标id>` → 那个目标上写 questNoteId（客户端目标打勾时解锁这条日记）；
    /// 目标上本来就写着 questNoteId 的照原样认。要在所有改目标的步骤之后写（二选一会换掉目标对象，id 不变）。
    IEnumerable<NoteSpec> ConditionNotesOf(MongoId questId, List<QuestCondition>? conditions)
    {
        var map = conditionNotes.TryGetValue(questId, out var m) ? m : new Dictionary<string, string>();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in conditions ?? [])
        {
            if (c == null) continue;
            if (map.TryGetValue(c.Id.ToString(), out var noteId))
            {
                if (!found.Add(c.Id.ToString())) continue;
                c.QuestNoteId = new MongoId(noteId);
                yield return new NoteSpec(noteId, questId, c.Id.ToString());
            }
            else if (c.QuestNoteId is { IsEmpty: false } own)
                yield return new NoteSpec(own.ToString(), questId, c.Id.ToString());
        }
        foreach (var missing in map.Keys.Where(k => !found.Contains(k)))
            log.Warning($"[VisitAPI] 任务 {questId} 的日记 cond:{missing} 点名的目标不在任务的完成条件里，这条日记没挂上"
                + $" / The objective named by the cond:{missing} note of quest {questId} isn't among the quest's finish conditions, so this note wasn't attached");
    }

    /// 日记写进 templates.MainQuestNotes；和原版撞号的跳过。
    int Register(List<NoteSpec> notes, MongoId chapter)
    {
        var table = templates.MainQuestNotes;
        if (table == null) { log.Error("[VisitAPI] 原生日记表没准备好，日记没法注入 / The native notes table isn't ready, so notes can't be injected"); return 0; }

        var existing = new HashSet<string>(table.Select(n => n.Id), StringComparer.Ordinal);
        var added = 0;
        foreach (var note in notes)
        {
            if (!existing.Add(note.Id)) { log.Error($"[VisitAPI] 日记 {note.Id} 和原版撞号了，跳过 / Note {note.Id} clashes with a stock id; skipped"); continue; }
            table.Add(new MainQuestNotes
            {
                Id = note.Id,
                ChapterId = chapter,
                ConditionIds = note.Condition != null ? new List<string> { note.Condition } : new List<string>(),
                Links = LinksFor(note)
            });
            added++;
        }
        return added;
    }

    /// 一条日记的相关物品 → 原生 links.items（同一个物品只挂一次）；只挂任务自己的日记
    QuestChapterLinks LinksFor(NoteSpec note)
    {
        var links = new QuestChapterLinks { Items = new(), Offers = new(), Crafts = new() };
        if (note.Quest is { } questId)
            foreach (var (tpl, quests) in LinkedItems(note.Id, questId))
            {
                if (links.Items.Any(i => i.TemplateId == tpl)) continue;
                links.Items.Add(new QuestItemLink { Id = Ids.Make("visitapi.notelink", note.Id, tpl), TemplateId = tpl, Quests = quests });
            }
        return links;
    }

    /// 章节里带相关物品、却没有「开始时」日记的任务，记一条警告。
    /// ⚠️ 原生「当前相关物品」只从本章已解锁的日记上取物品（再只留 quests 里有任务进行中的）：任务刚开始时没有解锁的日记，物品就显示不出来。
    void WarnStartlessItems(Dictionary<MongoId, MongoId> listedIn)
    {
        foreach (var questId in listedIn.Keys)
        {
            if (StartNote(questId) != null || Visit(questId) is not { } v || !v.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) continue;
            log.Warning($"[VisitAPI] 任务 {questId} 有相关物品，但没有开始时的日记：物品只挂在它自己的日记上，"
                + "任务刚开始时剧情页「当前相关物品」不显示它们 —— 要显示就给它写一条开始时的日记"
                + $" / Quest {questId} has related items but no note for its start: the items only hang on its own notes, so when the quest has just started the story page's “current related items” doesn't show them — to show them, write a start note for it");
        }
    }

    /// 这条任务「开始时」那条日记的 id（notes 里的 Started）；没有给 null
    string? StartNote(MongoId questId) =>
        templates.Quests.TryGetValue(questId, out var q) && q.Notes != null
            ? q.Notes.Where(kv => kv.Key.Equals("Started", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Value?.ToString()).FirstOrDefault(id => id is { Length: 24 })
            : null;

    /// 任务的相关物品：先是 `visitapi.noteLinks`（`{ 日记id: [{ type, tpl, quests }] }`，只挂点名的那条日记），再是 `visitapi.items`（物品 id 数组，挂在它每条日记上）
    IEnumerable<(string Tpl, List<string> Quests)> LinkedItems(string noteId, MongoId questId)
    {
        if (Visit(questId) is not { } v) yield break;
        var own = new List<string> { questId.ToString() };
        if (v.TryGetProperty("noteLinks", out var all) && all.ValueKind == JsonValueKind.Object
            && all.TryGetProperty(noteId, out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var l in list.EnumerateArray())
                if (Template(Shared.Str(l, "tpl"), Shared.Str(l, "type"), questId) is { } tpl) yield return (tpl, QuestsOf(l) ?? own);
        if (v.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var s in items.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && Template(s.GetString(), null, questId) is { } tpl) yield return (tpl, own);
    }

    /// 物品写法：`tpl`、`craft:tpl`、`offer:tpl`（noteLinks 里写在 type 字段）。制作 / 商品链接缺藏身处区域等信息，一律按普通物品挂；物品表里没有的跳过。
    string? Template(string? raw, string? type, MongoId questId)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var prefixed = raw.StartsWith("craft:", StringComparison.Ordinal) || raw.StartsWith("offer:", StringComparison.Ordinal);
        var tpl = prefixed ? raw[6..] : raw;
        if ((prefixed || type is "craft" or "offer") && !warnedLinkType)
        {
            warnedLinkType = true;
            log.Warning("[VisitAPI] 相关物品写了制作 / 商品类型：原生要藏身处区域、商人和货品，4.1 的写法里没有，先按普通物品挂（少一个类型小图标）"
                + " / A related item has the craft / goods type: the native data wants a hideout area, a trader and goods, which the 4.1 format doesn't have, so it hangs as a plain item for now (without the small type icon)");
        }
        if (tpl.Length == 24 && MongoId.IsValidMongoId(tpl) && templates.Items.ContainsKey(new MongoId(tpl))) return tpl;
        if (warnedItems.Add($"{questId}/{raw}")) log.Warning($"[VisitAPI] 任务 {questId} 的相关物品 {raw} 不在物品表里，跳过 / Related item {raw} of quest {questId} isn't in the item table; skipped");
        return null;
    }

    JsonElement? Visit(MongoId questId) => templates.Quests.TryGetValue(questId, out var q) ? Shared.Visit(q) : null;

    /// noteLinks 一条里的 quests（24 位任务 id）；没写或是空的回 null，用日记自己的任务
    static List<string>? QuestsOf(JsonElement link)
    {
        if (!link.TryGetProperty("quests", out var q) || q.ValueKind != JsonValueKind.Array) return null;
        var ids = q.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                   .Where(s => s.Length == 24 && MongoId.IsValidMongoId(s)).ToList();
        return ids.Count > 0 ? ids : null;
    }

    /// 日记文字补一份 `<id> questNoteText` 别名，裸 id 键留着不动。
    /// ⚠️ 别删：编辑器把日记文字存在裸 id 下，原生只认带后缀的键。
    void AliasNoteText(List<string> noteIds)
    {
        foreach (var (_, lazyLocale) in locales.Global)
            lazyLocale.AddTransformer(data =>
            {
                if (data == null) return data;
                foreach (var id in noteIds)
                {
                    var key = id + NoteTextSuffix;
                    if (data.ContainsKey(key)) continue;
                    if (data.TryGetValue(id, out var text) && !string.IsNullOrEmpty(text)) data[key] = text;
                }
                return data;
            });
    }
}
