using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VisitAPI.Compiler;

/// 按任务库（BuildInputs.QuestDir 下的 *.json）给任务分类，对话（NativeEmitter）和触发点（ZoneEmitter）共用。
public static class QuestKinds
{
    /// `complete <任务>` 编成「交任务」（true）还是「写变量」（false）。写变量：没有真目标（IsRealObjective：前置任务、变量、占位到达点 `visitapi_*` 都不算，对话本身就是目标），
    /// 或者是混合型（前面有真目标、最后一步是对话，目标里已有一条读这个变量的条件，照原版混合任务）；交任务：有真目标（杀敌、到某处、交东西、藏身处…）。
    /// ⚠️ 两种不能混用（见服务端 DialogueFinishPatcher）：对「写变量」型发 FinishQuest 客户端会拒、对话卡住；把「交任务」型换成变量会把真目标吞掉。
    /// 任务不在任务库里（比如原生任务）按「交任务」处理 —— 原生任务都有自己的目标。
    public static bool IsHandIn(DlgDocument doc, string questId)
    {
        if (!doc.QuestData.TryGetValue(questId, out var quest)) return true;
        if (Finish(quest) is not { } aff) return false;

        var finishVariable = Ids.FinishVariable(questId);
        if (aff.EnumerateArray().Any(c => Str(c, "conditionType") == "GlobalVariableValue" && TargetOf(c) == finishVariable))
            return false;

        foreach (var c in aff.EnumerateArray())
        {
            if (Str(c, "conditionType") == "CounterCreator")
            {
                if (c.TryGetProperty("counter", out var counter) && counter.ValueKind == JsonValueKind.Object
                    && counter.TryGetProperty("conditions", out var inner) && inner.ValueKind == JsonValueKind.Array)
                    foreach (var ic in inner.EnumerateArray())
                        if (IsRealObjective(ic)) return true;
            }
            else if (IsRealObjective(c)) return true;
        }
        return false;
    }

    /// 一条完成条件算不算真目标：前置任务、变量、占位到达点（`visitapi_…`）不算；计数器外壳（CounterCreator）要看里面那几条，调用的人自己拆（同 IsHandIn）。
    /// 编辑器的任务分类（ScriptQuests）也用这一份，免得两边判法走样
    public static bool IsRealObjective(JsonElement c)
    {
        var type = Str(c, "conditionType");
        if (type is null or "Quest" or "GlobalVariableValue") return false;
        if (type == "VisitPlace")
        {
            var target = TargetOf(c);
            return target == null || !target.StartsWith("visitapi_", StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    /// 条件的 target：原生数据里有时是字符串、有时是单元素数组；别的形状（数字、对象…）当没写，一条手改坏的任务不能让整次编译抛异常
    public static string? TargetOf(JsonElement c)
    {
        if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("target", out var t)) return null;
        if (t.ValueKind == JsonValueKind.Array) t = t.GetArrayLength() > 0 ? t[0] : default;
        return t.ValueKind == JsonValueKind.String ? t.GetString() : null;
    }

    /// 是不是某个章节的任务：任务库里标了 `visitapi.chapter` 的任务用 Quest 条件指着它。章节任务由服务端按顺序自动开始，对话里不能再接（NativeEmitter.SendsAccept）。
    /// ⚠️ 必须看对方是不是章节：很多任务的完成条件就是「前一个任务 Success」，不看的话普通任务（比如隐藏任务）也会被当成章节任务，
    /// AcceptQuest 发不出去，服务端又把它自动开了。
    public static bool IsChapterTask(DlgDocument doc, string questId)
    {
        foreach (var (id, quest) in doc.QuestData)
        {
            if (id == questId || !IsChapter(quest)) continue;
            if (Finish(quest) is not { } aff) continue;
            foreach (var c in aff.EnumerateArray())
                if (Str(c, "conditionType") == "Quest" && TargetOf(c) == questId) return true;
        }
        return false;
    }

    public static bool IsChapter(JsonElement quest) =>
        quest.ValueKind == JsonValueKind.Object && quest.TryGetProperty("visitapi", out var v) && v.ValueKind == JsonValueKind.Object
        && v.TryGetProperty("chapter", out var c) && c.ValueKind == JsonValueKind.True;

    /// 任务开着聊天邀请（「等 N 小时后商人联系」到点在聊天里出金色邀请）：`mailSettings.isEnabled` 是 true、发信商人 `fromTraderId` 是 24 位 id、
    /// 没开「自动接」（`visitapi.autoStart`）—— 和编辑器信封页「这封信发得出去」同一个判法（服务端关掉不满足的邀请，客户端 TimedTasks 不替玩家接开着邀请的任务）。
    /// 这种任务停在「可接」等玩家从邀请进对话接，所以对话里的 `accept` 要真发 AcceptQuest（NativeEmitter.SendsAccept）
    public static bool HasChatInvite(DlgDocument doc, string questId)
    {
        if (!doc.QuestData.TryGetValue(questId, out var q) || q.ValueKind != JsonValueKind.Object) return false;
        if (!q.TryGetProperty("mailSettings", out var ms) || ms.ValueKind != JsonValueKind.Object) return false;
        if (!ms.TryGetProperty("isEnabled", out var on) || on.ValueKind != JsonValueKind.True) return false;
        if (Str(ms, "fromTraderId") is not { Length: 24 } from || !from.All(Uri.IsHexDigit)) return false;
        return !(q.TryGetProperty("visitapi", out var v) && v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("autoStart", out var auto) && auto.ValueKind == JsonValueKind.True);
    }

    /// 任务 id 是不是一个章节本身（`visitapi.chapter`）
    public static bool IsChapter(DlgDocument doc, string questId) =>
        doc.QuestData.TryGetValue(questId, out var q) && IsChapter(q);

    /// 任务里要交东西的条件（原生 HandoverItem 必须点名条件 id），按任务里的顺序；
    /// 对话里的「交东西」每次交第一个还没交完的，几个条件就交几次（NativeEmitter.Guards.cs）
    public static List<string> HandoverConditions(DlgDocument doc, string questId)
    {
        var found = new List<string>();
        if (doc.QuestData.TryGetValue(questId, out var quest) && Finish(quest) is { } aff)
            foreach (var c in aff.EnumerateArray())
                if (Str(c, "conditionType") == "HandoverItem" && Str(c, "id") is { } id) found.Add(id);
        return found;
    }

    /// 这条任务的 VisitPlace 目标指着哪些区域（`zone 名字`）。触发点 `-> finish` 指着它们时原生到达就打勾，不用另做
    public static HashSet<string> VisitTargets(DlgDocument doc, string questId)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!doc.QuestData.TryGetValue(questId, out var quest) || Finish(quest) is not { } aff) return set;
        foreach (var c in aff.EnumerateArray())
        {
            // 目标也可能包在计数器里（CounterCreator 的 counter.conditions）
            var inner = c.ValueKind == JsonValueKind.Object && c.TryGetProperty("counter", out var counter) && counter.ValueKind == JsonValueKind.Object
                && counter.TryGetProperty("conditions", out var ics) && ics.ValueKind == JsonValueKind.Array ? ics.EnumerateArray().ToList() : new List<JsonElement>();
            foreach (var x in inner.Prepend(c))
                if (Str(x, "conditionType") == "VisitPlace" && TargetOf(x) is { } target) set.Add(target);
        }
        return set;
    }

    /// 选项的 `done <目标id>`：任务库里哪条任务的完成条件（顶层，同触发点 `done` 的 Build.CheckDoneGates）是这个 id。
    /// id 不分大小写比，回的是任务文件里的写法（原生按它比）；找不到 → null（Build.CheckOptionDones 报错点名）
    public static (string Quest, string Condition)? ObjectiveOwner(DlgDocument doc, string conditionId)
    {
        foreach (var (questId, quest) in doc.QuestData)
        {
            if (Finish(quest) is not { } aff) continue;
            foreach (var c in aff.EnumerateArray())
                if (Str(c, "id") is { } id && id.Equals(conditionId, StringComparison.OrdinalIgnoreCase)) return (questId, id);
        }
        return null;
    }

    /// 完成条件；任务或 conditions 不是对象（手改坏的）当没有 —— TryGetProperty 对不是对象的会抛异常
    static JsonElement? Finish(JsonElement quest) =>
        quest.ValueKind == JsonValueKind.Object && quest.TryGetProperty("conditions", out var conds) && conds.ValueKind == JsonValueKind.Object
        && conds.TryGetProperty("AvailableForFinish", out var aff) && aff.ValueKind == JsonValueKind.Array ? aff : null;

    public static string? Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
