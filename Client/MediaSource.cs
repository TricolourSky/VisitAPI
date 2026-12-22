using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using static VisitAPI.Client.Shared;   // Str：读包 JSON

namespace VisitAPI.Client;

/// 一句台词的背景、语音、节点 BGM：GET /visitapi/media 的一条（编译器产出的 `media\*.json`，服务端补上包里文件的网址）。
/// 原名只写日志、判断这一句有没有画面；取文件一律用服务端给的网址（包里没有这个文件 = null）。
public sealed class LineMedia
{
    /// 图片的原文件名；视频的话是同名海报，可能为 null。
    public string Image;
    /// 图片的网址（服务端从内容包 images\dialogue\ 发）。
    public string ImageUrl;
    /// 视频的原文件名。
    public string Video;
    /// 视频的网址；VideoFile = 同一个文件相对 SPT_Runtime 的路径（服务端在本机时直接读）。
    public string VideoUrl, VideoFile;
    /// 视频只播一次，播完停在最后一帧。
    public bool Once;
    /// 旁白，或者旁白后面那个「下一步」：放进字幕框显示（NarrationBox）。
    public bool Narrate;
    /// 剧本写了 `bg none`：这一句明确不要背景，把上一张撤掉、露出后面的画面。
    /// 一个 bg 都没写的句子没有这个标记，照旧接着显示上一张
    public bool None;
    /// 这一句的语音：原文件名 / 网址（服务端从内容包 audio\ 发）。见 DialogueAudio
    public string Voice;
    public string VoiceUrl;
    /// 这个节点的 BGM（编译器挂在节点第一句上）：原文件名 / 网址，同上
    public string Bgm;
    public string BgmUrl;

    /// 这一条有画面（图片 / 视频）。只配了声音的条目对背景来说等于没有，见 DialogueBackdrop
    public bool HasPicture => Image != null || Video != null;
    /// 这一条管背景：有画面，或者明确不要（None）
    public bool SetsBackdrop => HasPicture || None;
}

/// 从服务端取「台词 id → 背景」表（GET /visitapi/media）。
/// 商人对话（TraderDialogScreen）原生没有图片面板，只有「事件对话」EventDialogScreen 才有，视频更是没位置，所以 media.image 写了也不会显示，得插件自己画（DialogueBackdrop）。
public static class MediaSource
{
    static readonly ServerTable<Dictionary<string, LineMedia>> table = new("/visitapi/media", "no dialogue backgrounds, voices or music", Parse,
        () => new Dictionary<string, LineMedia>(StringComparer.OrdinalIgnoreCase));

    public static void Prefetch() => Task.Run(() =>
    {
        try { var n = All().Count; Plugin.L.LogInfo($"VisitAPI: {n} dialogue line background(s) ready."); }
        catch (Exception e) { Plugin.L.LogWarning("VisitAPI: media prefetch failed: " + e.GetBaseException().Message); }
    });

    public static bool TryGet(string lineId, out LineMedia media)
    {
        media = null;
        return !string.IsNullOrEmpty(lineId) && All().TryGetValue(lineId, out media);
    }

    /// 「台词 id → 背景 / 声音」表；还没取到时是空的（取法见 ServerTable）
    static Dictionary<string, LineMedia> All() => table.Get();

    /// 读服务端回的表：读不动读到多少算多少
    static Dictionary<string, LineMedia> Parse(string json)
    {
        var map = new Dictionary<string, LineMedia>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in root.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object) map[p.Name] = Read(p.Value);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("VisitAPI: /visitapi/media could not be parsed: " + e.GetBaseException().Message);
        }
        return map;
    }

    /// 读一条 `media` 记录（image / video / voice / bgm 原名，imageUrl / videoUrl / videoFile / voiceUrl / bgmUrl 服务端给的，once / narrate / none 标记）
    static LineMedia Read(JsonElement e) => new()
    {
        Image = Str(e, "image"),
        ImageUrl = Str(e, "imageUrl"),
        Video = Str(e, "video"),
        VideoUrl = Str(e, "videoUrl"),
        VideoFile = Str(e, "videoFile"),
        Once = e.TryGetProperty("once", out var o) && o.ValueKind == JsonValueKind.True,
        Narrate = e.TryGetProperty("narrate", out var n) && n.ValueKind == JsonValueKind.True,
        None = e.TryGetProperty("none", out var x) && x.ValueKind == JsonValueKind.True,
        Voice = Str(e, "voice"),
        VoiceUrl = Str(e, "voiceUrl"),
        Bgm = Str(e, "bgm"),
        BgmUrl = Str(e, "bgmUrl")
    };
}
