using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 内容包对话里 NPC 台词的原版动作 / 语音（编译器的 `anim` / `voice`，编出来 end 是 0）：开服时照原版对话表把时长填上（DialogueInjector 调）。
/// 原版规律：语音时长按「说话人 + 名字」固定（同一个名字各家录的不一样长）；动作时长每句不同、一般和语音一起结束；字幕 end = 语音 end。
/// ⚠️ 原生到语音 end 秒直接掐断、在动作 end 前收势（动作 end 留 0 会出错）；名字不在这个商人的字典里，客户端报错跳过 —— 原版没用过的名字报 Warning。
/// 自定义商人（原版表里没有他的台词）没有原版 3D 房间：语音由插件放包里 voice\<商人id>\ 的录音（不看 end），动作没效果。
[Injectable]
public class NativeMotions(ISptLogger<NativeMotions> log, TradersTable traders)
{
    /// (说话人, 语音名) → 原版录音长度、音量（同一个键原版基本只有一个长度，取第一次见到的）
    readonly Dictionary<(MongoId, string), (double Length, double Volume)> voices = new();
    /// (说话人, 动作名) → 原版各次的时长（排好序，取中位数）
    readonly Dictionary<(MongoId, string), List<double>> anims = new();
    /// 名字 → 原版用过它的说话人（Warning 里说「谁有」）
    readonly Dictionary<string, List<MongoId>> voiceUsers = new(StringComparer.Ordinal), animUsers = new(StringComparer.Ordinal);
    /// 原版说话人：原版表里有他 NPC 台词的商人
    readonly HashSet<MongoId> speakers = new();
    /// 内容包里有录音的「商人id/名字」（同 AudioRoutes 登记的 voice\<商人id>\<名字>.wav|ogg|mp3）
    readonly HashSet<string> recorded = new(StringComparer.OrdinalIgnoreCase);

    /// 一句出问题的地方（报 Warning 用）：哪组对话、哪个包 / 文件、哪句、谁说的、这组已经报过的名字
    sealed record Spot(TraderDialogElement Element, string Label, TraderDialogLine Line, MongoId Speaker, HashSet<string> Said);

    /// 灌包之前建一次原版索引（对话表里现有的 = 原版 + 先加载的模组），再记下各包 voice\ 里有的商人录音
    public void Index(TraderDialogs table, IReadOnlyList<PackInfo> packs)
    {
        foreach (var element in table.Elements ?? [])
            foreach (var line in element?.Lines ?? [])
                if (element != null && IsNpc(line)) Learn(Speaker(line!, element), line!.AnimationData);
        foreach (var times in anims.Values) times.Sort();
        foreach (var pack in packs) FindRecordings(pack);
    }

    /// 记下一句原版 NPC 台词：说话人、语音（长度 + 音量）、动作（时长）
    void Learn(MongoId speaker, TraderDialogAnimationData? data)
    {
        speakers.Add(speaker);
        foreach (var lip in data?.LipSyncs ?? [])
            if (lip?.LipSyncId is { Length: > 0 } id && voices.TryAdd((speaker, id), (lip.End - lip.Start, lip.Volume)))
                AddUser(voiceUsers, id, speaker);
        foreach (var a in data?.Animations ?? [])
        {
            if (a?.AnimationId is not { Length: > 0 } id) continue;
            if (!anims.TryGetValue((speaker, id), out var times)) anims[(speaker, id)] = times = new List<double>();
            times.Add(a.End - a.Start);
            AddUser(animUsers, id, speaker);
        }
    }

    /// 名字 → 用过它的说话人，一个说话人记一次
    static void AddUser(Dictionary<string, List<MongoId>> users, string id, MongoId speaker)
    {
        if (!users.TryGetValue(id, out var list)) users[id] = list = new List<MongoId>();
        if (!list.Contains(speaker)) list.Add(speaker);
    }

    /// 包里 voice\<商人id>\ 这一层的录音（文件名不带点号，同 AudioRoutes 登记的那些）记成「商人id/名字」；读不动的包只记一行
    void FindRecordings(PackInfo pack)
    {
        var root = Path.Combine(pack.Folder, "voice");
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
                foreach (var file in Directory.GetFiles(dir).Where(PackAssets.IsSound))
                    if (!Path.GetFileNameWithoutExtension(file).Contains('.'))
                        recorded.Add(Path.GetFileName(dir) + "/" + Path.GetFileNameWithoutExtension(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warning($"[VisitAPI] 内容包 {pack.Name} 的 voice\\ 读不动，这个包的商人录音当没有"
                + $" / Content pack {pack.Name}: voice\\ can't be read, so this pack's trader recordings count as missing: {e.Message}");
        }
    }

    /// 一组包对话进表前：每句 NPC 台词 end 0 的语音 / 动作照原版填上，填不了的 Warning（同一组里同一个说话人的同一个名字只报一次）
    public void Fill(TraderDialogElement element, string label)
    {
        var said = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in element.Lines ?? [])
        {
            if (!IsNpc(line) || line!.AnimationData is not { } data) continue;
            var at = new Spot(element, label, line, Speaker(line, element), said);
            FillVoices(at, data);
            FillAnims(at, data);
        }
    }

    /// 这句 end 0 的语音。原版说话人用过 → end = 录音长度、音量照原版、这句字幕拉到一样长；原版说话人没用过 → Warning、end = 字幕 end；
    /// 自定义商人不查原版、end 不动（插件整段放包里的录音），包里没录音才 Warning。写了秒数的（end > 0）不动、不报
    void FillVoices(Spot at, TraderDialogAnimationData data)
    {
        foreach (var lip in data.LipSyncs ?? [])
        {
            if (lip == null || lip.End != 0) continue;
            if (!speakers.Contains(at.Speaker)) { CheckRecording(at, lip.LipSyncId); continue; }
            if (voices.TryGetValue((at.Speaker, lip.LipSyncId), out var known))
            {
                lip.End = lip.Start + known.Length;
                lip.Volume = known.Volume;
                foreach (var sub in data.Subtitles ?? []) if (sub != null) sub.End = Math.Max(sub.End, lip.End);
                continue;
            }
            Warn(at, "voice", lip.LipSyncId, $"原版没有语音 {lip.LipSyncId}{Others(voiceUsers, lip.LipSyncId)}—— 房间里不会出声；自己录的写 `voice 名字 秒数`",
                $"no stock voice {lip.LipSyncId}{OthersEn(voiceUsers, lip.LipSyncId)} — no sound in the room; for your own recording write `voice name seconds`");
            lip.End = SubtitleEnd(data);
        }
    }

    /// 这句 end 0 的动作：原版说话人用过 → end = max(这句语音 end, 原版这个动作的中位时长)；原版没用过 / 自定义商人 → Warning、end = 这句的长度（不能留 0）
    void FillAnims(Spot at, TraderDialogAnimationData data)
    {
        foreach (var a in data.Animations ?? [])
        {
            if (a == null || a.End != 0) continue;
            if (anims.TryGetValue((at.Speaker, a.AnimationId), out var times))
            {
                a.End = Math.Max(VoiceEnd(data), a.Start + Median(times));
                continue;
            }
            var stock = speakers.Contains(at.Speaker);
            Warn(at, "anim", a.AnimationId, stock
                ? $"原版没有动作 {a.AnimationId}{Others(animUsers, a.AnimationId)}—— 动作只认这个商人自己模型的，房间里不会做"
                : $"不是原版商人，没有原版 3D 房间，`anim {a.AnimationId}` 没效果",
                stock ? $"no stock motion {a.AnimationId}{OthersEn(animUsers, a.AnimationId)} — motions only work with this trader's own model, so nothing happens in the room"
                : $"not a stock trader, so there's no stock 3D room; `anim {a.AnimationId}` does nothing");
            a.End = a.Start + LineLength(data);
        }
    }

    /// 自定义商人的语音：包里 voice\<商人id>\<名字>.wav|ogg|mp3 都没有才 Warning（插件放的就是它；只放得了 WAV）
    void CheckRecording(Spot at, string name)
    {
        if (!recorded.Contains($"{at.Speaker}/{name}"))
            Warn(at, "voice", name, $"不是原版商人，内容包里没有 voice\\{at.Speaker}\\{name}.wav —— 这句不会出声",
                $"not a stock trader, and the content pack has no voice\\{at.Speaker}\\{name}.wav — this line makes no sound");
    }

    /// 一条 Warning：「内容包 包/文件 的对话 id 台词「…」：说话人 问题」，问题中英各一份（what / whatEn）；同一组里同一个说话人的同一个名字只报一次（拆成几份的不刷屏）
    void Warn(Spot at, string kind, string name, string what, string whatEn)
    {
        if (!at.Said.Add($"{kind}|{at.Speaker}|{name}")) return;
        log.Warning($"[VisitAPI] 内容包 {at.Label} 的对话 {at.Element.Id} 台词「{Said(at.Element, at.Line)}」：{Who(at.Speaker)} {what}"
            + $" / Content pack {at.Label}, dialogue {at.Element.Id}, line “{Said(at.Element, at.Line)}”: {Who(at.Speaker)}: {whatEn}");
    }

    /// Warning 里「谁有」：（therapist、mechanic 有）；原版谁都没有就照说
    string Others(Dictionary<string, List<MongoId>> users, string name) =>
        users.TryGetValue(name, out var list) && list.Count > 0 ? $"（{string.Join("、", list.Select(Who))} 有）" : "（原版哪个商人都没有这个名字）";

    /// 同 Others，英文那半句用
    string OthersEn(Dictionary<string, List<MongoId>> users, string name) =>
        users.TryGetValue(name, out var list) && list.Count > 0
            ? $" ({string.Join(", ", list.Select(Who))} {(list.Count == 1 ? "has" : "have")} it)" : " (no stock trader has this name)";

    /// 日志里的说话人：商人表里的名字（nickname），没有就写 id
    string Who(MongoId id) => traders.TryGetValue(id, out var t) && t?.Base?.Nickname is { Length: > 0 } nick ? nick : id.ToString();

    /// 报 Warning 时认句子：这句字幕的文案（先中文、再英文、再随便哪种），截前 20 个字；找不到用台词 id
    static string Said(TraderDialogElement element, TraderDialogLine line)
    {
        var id = line.AnimationData?.Subtitles?.FirstOrDefault()?.Id;
        var loc = element.LocalizationDictionary;
        var map = loc == null ? null : loc.GetValueOrDefault("ch") ?? loc.GetValueOrDefault("en") ?? loc.Values.FirstOrDefault();
        var text = id is { } key && map != null && map.TryGetValue(key, out var t) && t.Length > 0 ? t : line.Id.ToString();
        return text.Length <= 20 ? text : text[..20] + "…";
    }

    /// 排好序的时长取中位数（偶数个取中间两个的平均）
    static double Median(List<double> sorted) =>
        sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;

    /// 这句语音的 end（几段取最晚的；没有语音是 0）
    static double VoiceEnd(TraderDialogAnimationData data) =>
        (data.LipSyncs ?? []).Where(x => x != null).Select(x => x.End).DefaultIfEmpty(0).Max();

    /// 这句字幕的 end（几条取最晚的；没有字幕按编译器的 1 秒）
    static double SubtitleEnd(TraderDialogAnimationData data)
    {
        var end = (data.Subtitles ?? []).Where(x => x != null).Select(x => x.End).DefaultIfEmpty(0).Max();
        return end > 0 ? end : 1;
    }

    /// 这句有多长：语音 / 字幕 end 里最大的
    static double LineLength(TraderDialogAnimationData data) => Math.Max(VoiceEnd(data), SubtitleEnd(data));

    static bool IsNpc(TraderDialogLine? line) => line != null && string.Equals(line.DialogSide, "Npc", StringComparison.OrdinalIgnoreCase);

    /// 说这句的：台词自己的 TraderId，空的用对话的商人（同插件 DialogueAudio.SpeakerOf）
    static MongoId Speaker(TraderDialogLine line, TraderDialogElement element) =>
        line.TraderId is { } own && own != default ? own : element.MainTrader;
}
