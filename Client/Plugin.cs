using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace VisitAPI.Client;

/// VisitAPI 5.0 客户端插件入口（BepInEx 6 / IL2CPP，EFT 1.3）。剧情骨架（对话状态机、任务、章节、日记、变量）是原生的，由服务端把数据放进原生表；插件只补原生做不到 / 没有入口的部分：
/// 自定义坐标的触发点（RaidTriggers 等）、自定义商人的访问入口（VisitPatches / VisitLoading / ChapterTalkButton / DialogStartRouter / TalkBadge）、对话的表现（DialogueBackdrop / DialogueAudio / DialogueScene / NarrationBox / ChoiceWindow）、AI 队友和战局 NPC（Escort* / RaidNpcs / NpcTalk）、藏身处角色（HideoutCast / PoseRig）。
/// 每个功能一个类，各自挂补丁、各自兜住异常，挂不上只影响它自己（见 ApplyPatches）。
[BepInPlugin(Guid, "TricolourSky-VisitAPI", "1.4.0")]
public sealed class Plugin : BasePlugin
{
    /// ⚠️ 三处必须一样：这里、服务端 ModMetadata、SP MOD 页面上填的。设置文件也按它起名（BepInEx\config\com.sora.visitapi.cfg）。
    public const string Guid = "com.sora.visitapi";

    internal static ManualLogSource L;
    internal static ConfigEntry<bool> Verbose;
    internal static ConfigEntry<float> SpawnCheckDelay;
    internal static ConfigEntry<float> SpawnCheckDistance;
    internal static ConfigEntry<float> VoiceVolume;
    internal static ConfigEntry<float> BgmVolume;
    internal static ConfigEntry<bool> Scenes;

    public override void Load()
    {
        L = Log;
        Verbose = Config.Bind("General", "Verbose", false,
            "Write detailed diagnostic lines: every trigger zone as it is created and which quest gate it waits for, AI teammate status every 10 s, "
            + "companion path patches, and extra dialogue / menu details. Leave off unless you are reporting a problem.");

        // 做成配置项是因为「多久算过场结束」没有可靠的程序信号可查（找不到可读的过场状态位，出生动画里也会移动好几米）；两个条件同时满足才补检。
        SpawnCheckDelay = Config.Bind("Triggers", "SpawnCheckDelaySeconds", 20f,
            "How long after entering a raid before zones the player already stands in are fired. "
            + "Raise it if a chapter starts during the spawn cutscene.");
        SpawnCheckDistance = Config.Bind("Triggers", "SpawnCheckDistanceMeters", 10f,
            "How far the player must move from the spawn point before those zones are fired. "
            + "The get-up animation alone moves a few metres, so keep this above that.");

        // 音量再乘游戏自己的音量滑条；3D 场景出问题时关掉 = 一律 2D 背景
        VoiceVolume = Config.Bind("Dialogue", "VoiceVolume", 1f, "Volume of dialogue voice lines (0-1), on top of the game's own sliders.");
        BgmVolume = Config.Bind("Dialogue", "BgmVolume", 0.5f, "Volume of dialogue background music (0-1), on top of the game's music slider.");
        Scenes = Config.Bind("Dialogue", "Scenes", true, "Load author-made 3D scenes when visiting a trader. Turn off to always use 2D backgrounds.");

        L.LogInfo("VisitAPI 5.0 client loaded (IL2CPP): raid / hideout triggers, visit entries, dialogue presentation, AI teammates.");
        ZoneSource.Prefetch();
        MediaSource.Prefetch();
        StorySpawns.Prefetch();
        LockedTraderHide.Prefetch();
        TalkBadge.Prefetch();
        ChoiceWindow.Prefetch();
        StoryHints.Prefetch();
        RaidNpcs.Prefetch();
        DialogueEffects.Prefetch();   // 对话结束的身体效果
        DialogueScene.Prefetch();
        DialogueGates.Prefetch();   // 对话选项的门
        VisitTabs.Prefetch();       // 访问页的 tab
        ScreenJump.Prefetch();      // @services 跳转
        TimedTasks.Prefetch();      // 包里的任务表（定时任务只替这些接；成功不打日志）
        HideoutCast.Prefetch();     // 藏身处角色
        ApplyPatches(new HarmonyLib.Harmony(Guid));
        AttachWatcher();
        EscortFollow.Hook();
    }

    /// 各功能自己的 Harmony 补丁（每个功能一个类，挂不上只影响它自己，各自报错）
    static void ApplyPatches(HarmonyLib.Harmony harmony)
    {
        DialoguePatches.Apply(harmony);
        DialogueTextPatches.Apply(harmony);
        DialogStartPatches.Apply(harmony);
        StartMissionPatches.Apply(harmony);
        TimedTasks.Apply(harmony);
        VisitPatches.Apply(harmony);
        VisitLoading.Apply(harmony);
        LockedTraderHide.Apply(harmony);
        InputGuard.Apply(harmony);
        TriggerOnce.Apply(harmony);
        TriggerQuest.Apply(harmony);        // 战局任务动作按 F
        DialogEndFallback.Apply(harmony);
        DialogRefresh.Apply(harmony);       // 改状态类选项点完当场消失
        TalkBadge.Apply(harmony);
        ChoiceWindow.Apply(harmony);
        EscortParty.Apply(harmony);
        EscortGuard.Apply(harmony);
        EscortCommands.Apply(harmony);
        EscortHop.Apply(harmony);   // 队友用原生动作跳下 / 翻过玩家走过的断口
        EscortCombat.Apply(harmony);   // 队友边跟边打，玩家开枪打的人告诉它们
        RaidNpcs.Apply(harmony);
        NpcGuard.Apply(harmony);
        DialogueAudio.Apply(harmony);
        DialogueScene.Apply(harmony);
        ZoneVoice.Apply(harmony);
        WhenLevel.Apply(harmony);           // `when level` 按玩家等级换对话入口
        ScreenJump.Apply(harmony);          // @services 跳转
        ChapterTalkButton.Apply(harmony);   // 剧情页「对话」按钮
        MenuScreen.Apply(harmony);          // 藏身处界面开没开
        DialogStartRouter.Apply(harmony);   // 各入口开对话的统一路由
        TalkSpawns.Apply(harmony);          // 对话走到某节点就刷
        RaidCompanion.Apply(harmony);       // 战局同伴的击杀算玩家的
        StoryKeep.Apply(harmony);           // 原版 BOSS 保底：记下这一组谁被谁打死
    }

    /// 挂一个常驻物体盯战局。⚠️ 用无参 GameObject 构造：GameObject(string) 在 IL2CPP 上可能被裁掉。
    static void AttachWatcher()
    {
        try
        {
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<RaidWatcher>())
                ClassInjector.RegisterTypeInIl2Cpp<RaidWatcher>();

            var go = new GameObject();
            go.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(go);
            go.AddComponent<RaidWatcher>();
            L.LogInfo("VisitAPI: raid watcher attached.");
        }
        catch (System.Exception e)
        {
            L.LogError("VisitAPI: could not attach the raid watcher, custom trigger zones will not be placed: " + e);
        }
    }
}
