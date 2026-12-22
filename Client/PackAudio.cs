using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using EFT.UI;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Common.Http;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace VisitAPI.Client;

/// 包里的声音的公共件：台词语音、BGM、包商人语音、区域语音共用这一份「取文件 → 解码 → 缓存」。只认 WAV（PCM）：取字节、认格式、解成浮点采样都在后台（RequestHandler.GetData 会卡住调用的线程），主线程只 AudioClip.Create / SetData。
/// 按网址缓存，记下是谁要的（对话 / 战局），对话结束、出局时按「谁要的」整批销毁（长 BGM 解出来几十 MB）。
/// ⚠️ OGG / MP3 解不了：交给引擎解码要的 UnityWebRequestMultimedia / DownloadHandlerAudioClip 游戏里根本没有，遇到就报一句「转成 WAV」。
/// ⚠️ 取失败的网址本次开游戏不再取：SPT 客户端取不到会连试 4 次、每次一条红字。
static class PackAudio
{
    /// 战局 3D 声音传多远（米）
    const int Rolloff = 30;

    sealed class Entry
    {
        public string Key, Name;
        public readonly HashSet<string> Scopes = new();
        /// 后台取字节 + 解码的结果
        public Task<Pcm> Fetch;
        public AudioClip Clip;
        public readonly List<Action<AudioClip>> Waiters = new();
    }

    /// 后台解好的声音：交错的浮点采样、声道数、采样率；Error 不为 null = 用不了（为什么）
    sealed class Pcm
    {
        public float[] Samples;
        public int Channels, Rate;
        public string Error;
    }

    static readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    /// 还在取字节 / 解码的
    static readonly List<Entry> busy = new();
    static readonly HashSet<string> failed = new(StringComparer.OrdinalIgnoreCase);

    /// 包里 voice\商人id\ 的文件在服务端的路由
    internal static string VoiceRoute(string trader, string id) =>
        "/files/visitapi/voice/" + Uri.EscapeDataString(trader) + "/" + Uri.EscapeDataString(id);

    /// 要一个声音（route = 服务端给的网址、原样用，name 只写日志，scope = 谁要的 "dialogue" / "raid"）：解好了当场回调、正在取的排队，失败过的 / 没网址的不取也不回调（没网址报一次），回调都在主线程。
    internal static void Get(string route, string name, string scope, Action<AudioClip> done)
    {
        if (string.IsNullOrEmpty(route))
        {
            if (!string.IsNullOrEmpty(name)) Shared.WarnOnce("sound-" + name, $"sound {name} has no address on the server (not in its content pack), it stays silent.");
            return;
        }
        if (failed.Contains(route)) return;
        if (!entries.TryGetValue(route, out var e))
        {
            e = new Entry { Key = route, Name = name ?? route };
            e.Fetch = Task.Run(() => Load(route));
            entries[route] = e;
            busy.Add(e);
        }
        e.Scopes.Add(scope);
        if (e.Clip != null) Call(done, e.Clip);
        else if (done != null) e.Waiters.Add(done);
    }

    /// 每帧（RaidWatcher，菜单里也跑）：后台解好了就建声音、回调
    internal static void Tick()
    {
        for (var i = busy.Count - 1; i >= 0; i--)
        {
            var e = busy[i];
            bool finished;
            try { finished = Step(e); }
            catch (Exception ex) { Fail(e, ex.GetBaseException().Message); finished = true; }
            if (finished) busy.Remove(e);
        }
    }

    /// 推一步；有结果了（成了或失败了）回 true
    static bool Step(Entry e)
    {
        if (!e.Fetch.IsCompleted) return false;
        if (e.Fetch.IsFaulted || e.Fetch.Result == null)
        {
            var why = e.Fetch.Exception?.GetBaseException().Message ?? "empty";
            Fail(e, $"the server did not have it at {e.Key} ({why})");
            return true;
        }
        var pcm = e.Fetch.Result;
        if (pcm.Error != null) Fail(e, pcm.Error);
        else Done(e, Clip(pcm, e.Name));
        return true;
    }

    /// 后台：取字节 → 认格式 → WAV 解成浮点采样；OGG / MP3 解不了（见类说明），记一句为什么。
    /// ⚠️ 跑在后台线程：只用托管代码，不碰任何 Unity 对象 / 函数（AudioClip 留给主线程建）
    static Pcm Load(string route)
    {
        var bytes = RequestHandler.GetData(route);
        if (bytes == null || bytes.Length == 0) return new Pcm { Error = $"the server did not have it at {route} (empty)" };
        try
        {
            var kind = Sniff(bytes);
            if (kind == null) return new Pcm { Error = "not a WAV / OGG / MP3 file" };
            if (kind != "wav") return new Pcm { Error = $"it is {kind.ToUpperInvariant()}, which EFT 1.3.5 cannot decode; convert it to WAV" };
            return FromWav(bytes) ?? new Pcm { Error = "unsupported WAV encoding (PCM 8/16/24/32-bit or 32-bit float only)" };
        }
        catch (Exception ex) { return new Pcm { Error = ex.GetBaseException().Message }; }
    }

    /// 主线程：解好的采样建成声音
    static AudioClip Clip(Pcm pcm, string name)
    {
        var clip = AudioClip.Create(name, pcm.Samples.Length / pcm.Channels, pcm.Channels, pcm.Rate, false);
        clip.SetData(new Il2CppStructArray<float>(pcm.Samples), 0);
        return clip;
    }

    static void Done(Entry e, AudioClip clip)
    {
        // ⚠️ 不标这个，游戏换场景时 UnloadUnusedAssets 会把它当没人用的资源卸掉（IL2CPP 那边看不到我们这边的引用）
        clip.hideFlags = HideFlags.DontUnloadUnusedAsset;
        if (e.Scopes.Count == 0) { Object.Destroy(clip); entries.Remove(e.Key); return; }   // 取的时候已经不要了
        e.Clip = clip;
        Plugin.L.LogInfo($"VisitAPI: sound {e.Name} ready ({clip.length:0.0} s).");
        var waiters = e.Waiters.ToArray();
        e.Waiters.Clear();
        foreach (var w in waiters) Call(w, clip);
    }

    static void Fail(Entry e, string why)
    {
        failed.Add(e.Key);
        entries.Remove(e.Key);
        e.Waiters.Clear();
        Plugin.L.LogWarning($"VisitAPI: sound {e.Name} could not be loaded, it stays silent and won't be retried this session: {why}.");
    }

    static void Call(Action<AudioClip> done, AudioClip clip)
    {
        if (done == null) return;
        try { done(clip); }
        catch (Exception ex) { Shared.WarnOnce("callback", "playing a loaded sound failed: " + ex.GetBaseException().Message); }
    }

    /// 这一方（对话结束 / 出局）不要了：没有别人要的整批销毁；还在取的等取完再销毁（Done）
    internal static void Release(string scope)
    {
        var drop = new List<string>();
        foreach (var e in entries.Values)
        {
            if (!e.Scopes.Remove(scope) || e.Scopes.Count > 0) continue;
            e.Waiters.Clear();
            if (e.Clip == null) continue;
            Object.Destroy(e.Clip);
            drop.Add(e.Key);
        }
        foreach (var k in drop) entries.Remove(k);
    }

    // ───────────────────────── 解码 ─────────────────────────

    /// 认文件头：服务端没这个文件时回的是别的东西，不能当声音解
    static string Sniff(byte[] b)
    {
        if (b == null || b.Length < 12) return null;
        if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E') return "wav";
        if (b[0] == 'O' && b[1] == 'g' && b[2] == 'g' && b[3] == 'S') return "ogg";
        if ((b[0] == 'I' && b[1] == 'D' && b[2] == '3') || (b[0] == 0xFF && (b[1] & 0xE0) == 0xE0)) return "mp3";
        return null;
    }

    /// WAV 自己解成浮点采样（后台线程）：按块走（fmt / data，别的块跳过），支持 PCM 8/16/24/32 位和 32 位浮点、任意声道；解不了回 null
    static Pcm FromWav(byte[] b)
    {
        int fmt = -1, fmtLen = 0, data = -1, dataLen = 0;
        for (var p = 12; p + 8 <= b.Length;)
        {
            var id = Encoding.ASCII.GetString(b, p, 4);
            var len = BitConverter.ToInt32(b, p + 4);
            if (len < 0) break;
            if (id == "fmt ") { fmt = p + 8; fmtLen = len; }
            else if (id == "data") { data = p + 8; dataLen = Math.Min(len, b.Length - data); break; }
            p += 8 + len + (len & 1);
        }
        if (fmt < 0 || fmtLen < 16 || data < 0) return null;
        int format = BitConverter.ToUInt16(b, fmt), channels = BitConverter.ToUInt16(b, fmt + 2);
        int rate = BitConverter.ToInt32(b, fmt + 4), bits = BitConverter.ToUInt16(b, fmt + 14);
        if (format == 0xFFFE && fmtLen >= 26) format = BitConverter.ToUInt16(b, fmt + 24);   // WAVE_FORMAT_EXTENSIBLE：子格式 GUID 头两字节
        if (channels <= 0 || rate <= 0) return null;
        var samples = Samples(b, data, dataLen, format, bits, channels);
        if (samples == null || samples.Length == 0) return null;
        return new Pcm { Samples = samples, Channels = channels, Rate = rate };
    }

    static float[] Samples(byte[] b, int at, int len, int format, int bits, int channels)
    {
        if (bits is not (8 or 16 or 24 or 32) || (format != 1 && format != 3) || (format == 3 && bits != 32)) return null;
        var step = bits / 8;
        var n = len / step / channels * channels;
        var s = new float[n];
        for (var i = 0; i < n; i++)
        {
            var p = at + i * step;
            s[i] = format == 3 ? BitConverter.ToSingle(b, p) : bits switch
            {
                8 => (b[p] - 128) / 128f,
                16 => BitConverter.ToInt16(b, p) / 32768f,
                24 => (b[p] | b[p + 1] << 8 | (sbyte)b[p + 2] << 16) / 8388608f,
                _ => BitConverter.ToInt32(b, p) / 2147483648f
            };
        }
        return s;
    }

    // ───────────────────────── 播放 / 混音组 ─────────────────────────

    /// 战局里在某一点放：先走原生 BetterAudio.PlayAtPoint（Speech 组，吃游戏音量和遮挡）；
    /// 没有实例或抛错就退回裸 AudioSource（3D、线性衰减 2～30 米、播完 0.5 秒销毁）。
    internal static void PlayAt(AudioClip clip, Vector3 at, float volume)
    {
        if (clip == null) return;
        try
        {
            var audio = MonoBehaviourSingleton<BetterAudio>.Instance;
            if (audio != null)
            {
                var options = PlayOptions.Default;
                options.volume = volume;
                audio.PlayAtPoint(at, clip, BetterAudio.AudioSourceGroupType.Speech, Rolloff, ref options);
                return;
            }
        }
        catch (Exception e) { Shared.WarnOnce("betteraudio", "the native 3D sound player failed, using a plain audio source: " + e.GetBaseException().Message); }
        PlayBare(clip, at, volume);
    }

    static void PlayBare(AudioClip clip, Vector3 at, float volume)
    {
        var go = new GameObject();
        go.hideFlags = HideFlags.HideAndDontSave;
        go.transform.position = at;
        var src = go.AddComponent<AudioSource>();
        src.clip = clip;
        src.volume = volume;
        src.spatialBlend = 1f;
        src.rolloffMode = AudioRolloffMode.Linear;
        src.minDistance = 2f;
        src.maxDistance = Rolloff;
        src.dopplerLevel = 0f;
        src.Play();
        Object.Destroy(go, clip.length + 0.5f);
    }

    /// 游戏自己的混音组（跟设置里的音量滑条走）：music = 「音乐」，ui = 「界面」，ambient = 「菜单环境音」。
    /// 取不到回 null：音源不挂组，照样能响、只是不跟滑条。
    internal static AudioMixerGroup Group(string which)
    {
        try
        {
            if (!GUISounds.Exist(out var g) || g == null) return null;
            return which switch
            {
                "music" => g.MusicMixerGroup,
                "ambient" => g._menuAmbientMixerGroup,
                _ => g.UIMixerGroup
            };
        }
        catch { return null; }
    }
}
