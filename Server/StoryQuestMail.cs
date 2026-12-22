using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Commerce;

namespace VisitAPI.Server;

/// 剧情任务的商人消息只在带奖励物品时才发：SPT 在任务开始 / 完成 / 失败时以商人名义发消息，这里拦掉没附件的。
/// 拦的范围：章节标了 visitapi.mailRewardsOnly 的章节和同一个任务文件里的全部任务；包里标了 isStoryQuest 的任务。别的任务（含原版剧情任务）照 SPT 原样发。
/// ⚠️ 只认开服记下的这两张名单，不看任务现在的原生 IsStoryQuest：原版有近两百条任务带原生 IsStoryQuest，按它判会把原版剧情任务的纯文字信也吞掉。
/// ⚠️ 「包里标了 isStoryQuest」要在 ChapterGate 降级之前记下（Prepare）：站边这类任务不在章节里，降级后就不是剧情任务了，但仍然不该发信。
[Injectable]
public class StoryQuestMail(ISptLogger<StoryQuestMail> log, TemplateTable templates)
{
    static StoryQuestMail? Current;
    static readonly Regex QuestKey = new("^([0-9a-f]{24}) (description|startedMessageText|successMessageText|failMessageText)$", RegexOptions.Compiled);

    readonly HashSet<string> rewardsOnly = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> packStory = new(StringComparer.OrdinalIgnoreCase);
    bool patched;

    /// 任务进表之后、ChapterGate 之前调：记下两张名单，挂补丁
    public void Prepare(IReadOnlyList<QuestInjector.InjectedFile> files)
    {
        Current = this;
        foreach (var file in files)
        {
            foreach (var id in file.Quests)
                if (templates.Quests.TryGetValue(id, out var q) && q.IsStoryQuest == true) packStory.Add(id.ToString());
            if (file.Chapter is not { } chapter || !RewardsOnlyChapter(chapter)) continue;
            rewardsOnly.Add(chapter.ToString());
            foreach (var id in file.Quests) rewardsOnly.Add(id.ToString());
        }
        Patch();
    }

    bool RewardsOnlyChapter(MongoId chapter) =>
        templates.Quests.TryGetValue(chapter, out var q)
        && Shared.Visit(q) is { } v && v.TryGetProperty("mailRewardsOnly", out var flag) && flag.ValueKind == JsonValueKind.True;

    /// 这条消息拦不拦：只看任务的四种文案键（说明 / 开始 / 完成 / 失败），带附件的一律照发；只认开服记下的两张名单（见类注释）
    internal bool Suppress(string? messageLocaleId, bool hasItems)
    {
        if (hasItems || string.IsNullOrEmpty(messageLocaleId)) return false;
        var m = QuestKey.Match(messageLocaleId);
        if (!m.Success) return false;
        var id = m.Groups[1].Value;
        return rewardsOnly.Contains(id) || packStory.Contains(id);
    }

    void Patch()
    {
        if (patched) return;
        patched = Shared.Hook(log, new HarmonyLib.Harmony("com.sora.visitapi.server.mail"), MailPatch.Target, typeof(MailPatch), nameof(MailPatch.Prefix), null,
            _ => "[VisitAPI] 剧情任务消息过滤挂完一查没挂上，剧情任务的开始 / 完成消息会照常发 / The story quest message filter hook didn't stick, so story quest start / finish messages are sent as usual",
            e => "[VisitAPI] 剧情任务消息过滤挂不上，剧情任务的开始 / 完成消息会照常发 / Couldn't hook the story quest message filter, so story quest start / finish messages are sent as usual: " + e.Message);
    }

    /// ⚠️ 参数名必须和原方法一致（Harmony 按名字对）。用 Harmony 直接挂，不走 SPT 的 AbstractPatch（见 StoryState.HookPatches）。
    public static class MailPatch
    {
        public static MethodBase Target() =>
            typeof(MailSendService).GetMethod(nameof(MailSendService.SendLocalisedNpcMessageToPlayer), BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException(nameof(MailSendService), nameof(MailSendService.SendLocalisedNpcMessageToPlayer));

        public static bool Prefix(string messageLocaleId, IEnumerable<Item>? items)
        {
            try { return Current?.Suppress(messageLocaleId, items?.Any() == true) != true; }
            catch { return true; }   // 出错就照常发，不能让发信本身失败
        }
    }
}
