using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Services.Image;
using Path = System.IO.Path;

namespace VisitAPI.Server;

/// 把内容包里的声音登记成网址，客户端用 SPTushonka 的 RequestHandler.GetData 取字节；走 SPT 原生的 ImageRouter（网址 → 磁盘文件表），声音留在包里不搬。
/// 两种登记：
/// `audio\**\*.wav|ogg|mp3`（子文件夹不进网址）→ `/files/visitapi/audio/<包>/<WebName>`（见 PackAssets；媒体表的 voiceUrl / bgmUrl、区域语音的 audioUrl 都是它）；
/// `voice\<商人id>\*.wav|ogg|mp3` → `/files/visitapi/voice/<商人id>/<原名去扩展名>`，原名 = 台词原生字段 lipSyncs[].lipSyncId。
/// ⚠️ SPT 查表前把请求路径解码、转小写、从第一个点号起截掉，所以键一律不带扩展名，商人语音文件名里有点号的取不到。
/// ⚠️ 登记表后写覆盖前写：同键两个包都有就点名、先来的赢；表里本来就有（原版或别的模组先登记的）就报错不登记，不顶掉人家的（同 ImageRoutes）。
[Injectable]
public class AudioRoutes(ISptLogger<AudioRoutes> log, ImageRouter images, ImageRouterService routes)
{
    public const string VoiceRoute = "/files/visitapi/voice/";

    /// 各包的 audio\ 和 voice\<商人id>\ 登记成网址
    public void Register(IReadOnlyList<PackInfo> packs)
    {
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs)
        {
            RegisterAudio(pack, owner);
            RegisterVoice(pack, owner);
        }
    }

    /// 包里 audio\ 的声音按 PackAssets 的网址登记
    void RegisterAudio(PackInfo pack, Dictionary<string, string> owner)
    {
        foreach (var clash in PackAssets.Clashes(pack, PackAssets.Kind.Audio)) log.Error(clash);
        foreach (var asset in PackAssets.All(pack, PackAssets.Kind.Audio)) Add(asset.Key, asset.File, asset.Label, owner);
    }

    void RegisterVoice(PackInfo pack, Dictionary<string, string> owner)
    {
        var root = Path.Combine(pack.Folder, "voice");
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var trader = Path.GetFileName(dir);
            if (!MongoId.IsValidMongoId(trader)) { log.Error($"[VisitAPI] {pack.Name}/voice/{trader}：文件夹名要是 24 位商人 id，跳过"
                + $" / {pack.Name}/voice/{trader}: the folder name must be a 24-character trader id; skipped"); continue; }
            foreach (var file in Sounds(dir, SearchOption.TopDirectoryOnly))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var label = $"{pack.Name}/voice/{trader}/{Path.GetFileName(file)}";
                if (stem.Contains('.')) { log.Warning($"[VisitAPI] 商人语音 {label} 的文件名里有点号，SPT 会从点号截断网址、永远取不到，已跳过 —— 把点号去掉"
                    + $" / Trader voice {label} has a dot in its file name; SPT cuts URLs at the dot, so it could never be fetched — skipped; remove the dot"); continue; }
                Add($"{VoiceRoute}{trader}/{stem}", file, label, owner);
            }
        }
        if (Directory.GetFiles(root).Any(PackAssets.IsSound))
            log.Warning($"[VisitAPI] {pack.Name}/voice/ 下面直接放了声音文件，要放进 voice\\<商人id>\\ 才登记得上"
                + $" / {pack.Name}/voice/ has sound files right inside it; they only get registered inside voice\\<traderId>\\");
    }

    /// 这个文件夹下的声音（扩展名见 PackAssets.IsSound），按路径排序
    IEnumerable<string> Sounds(string dir, SearchOption depth) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*", depth).Where(PackAssets.IsSound).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            : Enumerable.Empty<string>();

    /// 登记一个键；同一个键（SPT 不分大小写）前面的包已经登记过、或者登记表里本来就有，就点名、不登记。登记的不是 WAV 报一句（插件放不了，OGG / MP3 登记了也不出声）
    void Add(string key, string file, string label, Dictionary<string, string> owner)
    {
        var norm = Uri.UnescapeDataString(key).ToLowerInvariant();
        if (owner.TryGetValue(norm, out var first))
        {
            log.Error($"[VisitAPI] 声音网址 {key} 撞车：{first} 和 {label}，用前者（文件名不算扩展名、不分大小写算同名）"
                + $" / Sound URL {key} clashes: {first} and {label}; using the first (file names count without the extension and case-insensitively)");
            return;
        }
        if (routes.ExistsByKey(norm))
        {
            log.Error($"[VisitAPI] 声音网址 {key}（{label}）原版（或别的模组）已经登记过了，跳过 —— 登记了会顶掉人家的，换个文件名"
                + $" / Sound URL {key} ({label}) is already registered by the stock game (or another mod); skipped — registering it would replace theirs; rename the file");
            return;
        }
        owner[norm] = label;
        images.AddRoute(key, file);
        if (!file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            log.Warning($"[VisitAPI] 声音 {label} 不是 WAV：游戏插件只放得了 WAV（PCM 8/16/24/32 位或 32 位浮点），这个文件不会出声 —— 转成 .wav"
                + $" / Sound {label} isn't a WAV: the game plugin can only play WAV (PCM 8/16/24/32-bit or 32-bit float), so this file won't make a sound — convert it to .wav");
    }

    /// 声音文件在网址上的名字：Safe(主名) + "-" + MD5(小写主名的 UTF-8) 前 8 位小写十六进制 + 小写扩展名（只用 Safe 不够：中文名会变成一串下划线撞车）。
    /// 只有服务端算：媒体表、区域字幕里写的是原文件名，PackAssets 按这个名字找文件、登记网址，编译器不算它。
    public static string WebName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(stem.ToLowerInvariant())))[..8];
        return $"{Shared.Safe(stem)}-{hash}{ext}";
    }
}
