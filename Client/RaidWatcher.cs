using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// 轮询调度所有模块的总拍子：每帧一拍（TickEveryFrame）+ 每 0.25 秒一拍（TickEverywhere / 进出战局 / TickRaid）；
/// GameWorld 从没有变成有 MainPlayer 就是进战局（藏身处也算，专用主机例外见 IsInRaid）：放触发体、各模块 Begin，变回没有就收掉。
/// 用轮询不打补丁，不依赖具体函数名。
/// ⚠️ 构造函数必须接 IntPtr 并传给基类（Il2CppInterop 注入的 MonoBehaviour 的规矩）。
public sealed class RaidWatcher : MonoBehaviour
{
    public RaidWatcher(IntPtr ptr) : base(ptr) { }

    const float Interval = 0.25f;

    float next;
    bool inRaid;

    /// 已经报过错的地方（按日志那句认）：同一处出错只报第一次，每帧跑的东西不刷屏。进图时清空
    static readonly HashSet<string> Reported = new();

    /// 跑一样东西，各自兜住：抛错就记一条警告，同一处只记第一次
    static void Run(Action step, string failed)
    {
        try { step(); }
        catch (Exception e) { if (Reported.Add(failed)) Plugin.L.LogWarning(failed + e.GetBaseException().Message); }
    }

    /// 同 Run，但记成错误、带整段异常（进图时准备这一局的那几样）
    static void RunLoud(Action step, string failed)
    {
        try { step(); }
        catch (Exception e) { if (Reported.Add(failed)) Plugin.L.LogError(failed + e); }
    }

    /// 每帧最后：旁白期间原生在我们之后又把对话框打开的话，赶在这一帧画出来之前收回去（见 NarrationBox.Conceal）；藏身处角色摆这一帧的姿势
    public void LateUpdate()
    {
        Run(NarrationBox.LateTick, "VisitAPI: narration box late tick failed: ");
        Run(HideoutCast.LateTick, "VisitAPI: hideout character pose tick failed: ");
    }

    public void Update()
    {
        TickEveryFrame();

        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + Interval;

        TickEverywhere();

        var world = CurrentWorld();
        var nowInRaid = IsInRaid(world);
        if (nowInRaid && !inRaid) { EnterRaid(world); return; }
        if (!nowInRaid && inRaid) { LeaveRaid(world); return; }
        if (inRaid) TickRaid(world);
    }

    void TickEveryFrame()
    {
        // 声音 / 3D 场景（排在对话背景前面，同一帧里背景层就看得到场景）
        TickSound();
        // 对话背景：视频准备好了要立刻开播，所以每帧都看。菜单里也要跑
        Run(DialogueBackdrop.Tick, "VisitAPI: dialogue background tick failed: ");
        // 旁白框：点击要当帧响应
        Run(NarrationBox.Tick, "VisitAPI: narration box tick failed: ");
        // 访问自定义商人：载入屏停够了开对话，对话迟迟不出来就收掉（主菜单）
        Run(VisitLoading.Tick, "VisitAPI: visit loading screen tick failed: ");
        // 关键抉择窗点了「否」：下一帧跳到写的那个节点
        Run(ChoiceWindow.Tick, "VisitAPI: choice window tick failed: ");
        // AI 队友队伍栏：后台问服务端的回包到了就在主线程收尾（主菜单）
        Run(EscortParty.Tick, "VisitAPI: AI teammate party tick failed: ");
        // AI 队友进图后清订单的回包：出局那一刻还在路上也要抄进本地档案
        Run(EscortRaid.TickEverywhere, "VisitAPI: AI teammate order clear-up failed: ");
        // F11 量坐标
        Run(CoordKey.Tick, "VisitAPI: coordinate key (F11) failed: ");
        // 「（结束）」看门狗：点了 2 秒对话屏还开着就记警告
        Run(DialogEndFallback.Tick, "VisitAPI: dead-end dialogue watch failed: ");
        // 改状态类选项点完：任务状态晚一拍才变，变了就重画当前页
        Run(DialogRefresh.Tick, "VisitAPI: dialogue page redraw failed: ");
        if (inRaid) TickRaidEveryFrame();
    }

    /// 战局里每帧：要跟着镜头每帧挪的（对话点、战局 NPC）+ 挂不上 onBeforeRender 时的队友跟随
    static void TickRaidEveryFrame()
    {
        // 局内对话点：走近并面朝时把交互碰撞体贴到准星前，要跟着镜头每帧挪
        Run(RaidTriggers.TickDialogPoints, "VisitAPI: dialog point tick failed: ");
        // 战局 NPC 互动：准星对着指定的兵时把交互碰撞体贴到准星前（同对话点）；对话时让他看着玩家
        Run(RaidNpcs.Tick, "VisitAPI: raid NPC tick failed: ");
        // 现场补地图：正在补的那段每帧摸 2 毫秒；补过的话每秒查一次别的兵有没有落到补丁上
        Run(TrailNav.Work, "VisitAPI: companion path patch tick failed: ");
        // AI 队友跟随平时挂在 onBeforeRender 上推（EscortFollow.Hook），挂不上才在这里推
        if (EscortFollow.Hooked) return;
        Run(EscortFollow.Tick, "VisitAPI: AI teammate follow tick failed: ");
    }

    /// 每帧（菜单里也跑）：3D 场景包加载推进、后台解好的声音建成 AudioClip、台词语音到点放；战局里「使用」点贴到准星前
    void TickSound()
    {
        Run(DialogueScene.Tick, "VisitAPI: 3D scene tick failed: ");
        Run(PackAudio.Tick, "VisitAPI: sound loading tick failed: ");
        Run(DialogueAudio.Tick, "VisitAPI: dialogue voice / music tick failed: ");
        if (!inRaid) return;
        Run(ZoneVoice.TickUse, "VisitAPI: zone use point tick failed: ");
    }

    void TickEverywhere()
    {
        // 装了 FIKA：接上联网那个小插件（第一拍做一次；这时所有插件都加载完了）
        Run(FikaLink.Load, "VisitAPI: connecting to FIKA failed: ");
        // 装了动态地图：把剧情任务标到它的地图上（同样只做一次）
        Run(DynamicMapsLink.Load, "VisitAPI: connecting to Dynamic Maps failed: ");

        // 定时章节任务到点自动开始（大厅 / 藏身处 / 战局里都查）
        Run(() => TimedTasks.Tick(inRaid), "VisitAPI: timed task tick failed: ");

        // 藏身处对话的输入锁：对话屏没了就放开，不能把玩家锁死
        Run(InputGuard.Tick, "VisitAPI: input guard tick failed: ");

        // 聊天邀请「回复」：进了藏身处就开那个点的对话
        Run(InviteHideout.Tick, "VisitAPI: invite reply tick failed: ");
    }

    static GameWorld CurrentWorld()
    {
        try { return Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null; }
        catch { return null; }
    }

    // ⚠️ 必须等 MainPlayer 就位才放触发体：只看 GameWorld 会跑得太早，拿不到玩家档案，
    // 任务状态的门读不到东西只能放行，剧情还没走到的触发点就被放下了。
    // ⚠️ FIKA 专用主机没有自己的玩家，MainPlayer 一直是空的，等不来：地图有了就算进图（它也不放触发体）。
    static bool IsInRaid(GameWorld world) =>
        world != null
        && !string.IsNullOrEmpty(world.LocationId)
        && (world.MainPlayer != null || Room.Headless);

    /// 日志用：世界的 IL2CPP 类名 + 地图
    static string Describe(GameWorld world)
    {
        if (world == null) return "none";
        try { return $"{world.GetIl2CppType().Name} '{world.LocationId}'"; }
        catch (Exception e) { return "unreadable (" + e.GetBaseException().Message + ")"; }
    }

    void EnterRaid(GameWorld world)
    {
        inRaid = true;
        Plugin.L.LogInfo($"VisitAPI: entered a raid / the hideout, game world {Describe(world)}.");
        Reported.Clear();   // 每一局各报一次
        Shared.ResetWarnings();   // 各模块的一次性警告同样每局各报一次
        StoryEvents.Clear();
        Room.Begin();   // 联机的记账从头来。⚠️ 排在最前面：下面各模块开局都要看自己是不是进了别人的房间
        RunLoud(() => RaidTriggers.Spawn(world), "VisitAPI: placing trigger zones failed: ");
        // 剧情提示小窗：挑出这张图上走到某处 / 进图就弹的（TickRaid 里等玩家能动了再判）
        RunLoud(() => StoryHints.Begin(world), "VisitAPI: preparing story hints failed (raid unaffected): ");
        // 剧情刷兵：排进队列，等原生刷兵系统就绪后由 TickRaid 一步步推
        RunLoud(() => StorySpawns.Begin(world), "VisitAPI: queueing story spawns failed (raid unaffected): ");
        // 原版 BOSS 保底：挑出这张图上的规则，TickRaid 里看门、补刷
        RunLoud(() => StoryKeep.Begin(world), "VisitAPI: preparing boss keep-alive rules failed (raid unaffected): ");
        // AI 队友：PMC 局问服务端订单，有单就在玩家身边刷
        RunLoud(() => EscortRaid.Begin(world), "VisitAPI: asking for AI teammates failed (raid unaffected): ");
        // 对话走到某节点就刷兵：先把档案生成好。⚠️ 排在上面两个后面，它们开局会清刷兵队列、队友名单
        RunLoud(() => TalkSpawns.Begin(world), "VisitAPI: preparing dialogue-triggered story spawns failed (raid unaffected): ");
        // 门一开就刷兵：同样先生成档案；剧情里的人到点离开地图；对话结束的身体效果
        RunLoud(() => GateSpawns.Begin(world), "VisitAPI: preparing gate-triggered story spawns failed (raid unaffected): ");
        RunLoud(() => StoryLeave.Begin(world), "VisitAPI: preparing story leaving failed (raid unaffected): ");
        RunLoud(DialogueEffects.Clear, "VisitAPI: clearing dialogue effects failed (raid unaffected): ");
        // 战局 NPC 互动：清掉上一局的认人 / 中立 / 被惹记录
        RunLoud(() => RaidNpcs.Begin(world), "VisitAPI: preparing raid NPCs failed (raid unaffected): ");
        // 藏身处角色：进的是藏身处才干活，TickRaid 里看门、造人
        RunLoud(() => HideoutCast.Begin(world), "VisitAPI: preparing hideout characters failed (hideout unaffected): ");
        // 上一局没拆干净的补图补丁（出图那一下没走到 LeaveRaid）这里兜一次
        Run(TrailNav.Clear, "VisitAPI: removing companion path patches failed: ");
    }

    /// 出图 / 出藏身处：每样各自兜住，一样抛错不能让后面的不收；触发体、入口、导航网格都在 RaidTriggers.Clear 里
    void LeaveRaid(GameWorld world)
    {
        inRaid = false;
        Plugin.L.LogInfo($"VisitAPI: left the raid / the hideout, game world now {Describe(world)}.");
        Room.Reset();
        StoryEvents.Clear();
        Run(RaidTriggers.ResetMissionSignals, "VisitAPI: resetting the get-up signals failed: ");
        Run(StorySpawns.Clear, "VisitAPI: clearing story spawns failed: ");
        Run(StoryKeep.Clear, "VisitAPI: clearing boss keep-alive rules failed: ");
        Run(TalkSpawns.Clear, "VisitAPI: clearing dialogue-triggered story spawns failed: ");
        Run(GateSpawns.Clear, "VisitAPI: clearing gate-triggered story spawns failed: ");
        Run(StoryLeave.Clear, "VisitAPI: clearing story leaving failed: ");
        Run(DialogueEffects.Clear, "VisitAPI: clearing dialogue effects failed: ");
        Run(EscortRaid.Clear, "VisitAPI: clearing AI teammates failed: ");
        Run(StoryHints.Clear, "VisitAPI: clearing story hints failed: ");
        Run(RaidNpcs.Clear, "VisitAPI: clearing raid NPCs failed: ");
        Run(HideoutCast.Clear, "VisitAPI: clearing hideout characters failed: ");
        Run(DynamicMapsLink.Clear, "VisitAPI: clearing the Dynamic Maps link failed: ");
        // 现场补的地图出图就拆（运行时加的网格不跟场景走，带到下一张图会在同样坐标多出一块）
        Run(TrailNav.Clear, "VisitAPI: removing companion path patches failed: ");
        Run(RaidTriggers.Clear, "VisitAPI: clearing trigger zones failed: ");
    }

    static void TickRaid(GameWorld world)
    {
        // 联机：客机报自己的门、房主等人报到（单人当场返回）
        Run(() => Room.Tick(world), "VisitAPI: FIKA room tick failed: ");
        Run(() => StorySpawns.Tick(world), "VisitAPI: story spawn tick failed: ");

        // 计时区的倒计时 / 事件，和事件刷出来的兵往警戒区压
        Run(() => StayZones.Tick(world), "VisitAPI: stay timer tick failed: ");
        Run(StoryRush.Tick, "VisitAPI: story rush tick failed: ");
        TickStory(world);
        Run(EscortRaid.Tick, "VisitAPI: AI teammate tick failed: ");
        // 战局同伴：刷出来时对话框还开着就先站在原地，对话关了才开始跟
        Run(RaidCompanion.Tick, "VisitAPI: companion tick failed: ");
        // 原版 BOSS 保底：这一局没有 / 被别人打死就补
        Run(() => StoryKeep.Tick(world), "VisitAPI: boss keep-alive tick failed: ");

        // 补做一次「出生就站在区域里」的检查（只生效一次）
        Run(() => RaidTriggers.SpawnCheck(world), "VisitAPI: spawn check failed: ");
        // `enter N秒` 的盒子：开打 N 秒后才打开（新手教程图从补检那一刻起数，所以排在补检后面）；顺带记开打那一刻、看人走进普通任务盒子
        Run(() => RaidTriggers.TickTimed(world), "VisitAPI: timed zone tick failed: ");

        // 剧情提示小窗（排在补检后面：补检那一刻才算玩家能动）
        Run(() => StoryHints.Tick(world), "VisitAPI: story hint tick failed: ");
        // 区域字幕 / 语音：触发区开始算数以后走进带字幕的区域就播（同样排在补检后面）
        Run(() => ZoneVoice.TickWalkIn(world), "VisitAPI: zone voice tick failed: ");

        // 门会在局内打开（前一个任务刚完成、下一个才下发），被挡下的区域要一直复查，不然玩家得退出重进才能继续剧情
        Run(() => RaidTriggers.Recheck(world), "VisitAPI: re-checking gated zones failed: ");
        // 触发点的任务动作（排在复查后面：门刚开、刚补放的这一轮就能判）
        Run(() => TriggerQuest.Tick(world), "VisitAPI: trigger quest tick failed: ");
        // 藏身处角色：门开了造人、关了收掉
        Run(() => HideoutCast.Tick(world), "VisitAPI: hideout character tick failed: ");
        // 动态地图上的任务点（排在最后：这一拍门开了 / 人刷出来了 / 任务动了都算进去）
        Run(() => DynamicMapsLink.Tick(world), "VisitAPI: Dynamic Maps tick failed: ");
    }

    /// 剧情的几样：沿路线走的那队兵、门一开就刷的兵、剧情里的人到点离开地图、对话关了上身体效果
    static void TickStory(GameWorld world)
    {
        Run(StoryWalk.Tick, "VisitAPI: story walk tick failed: ");
        Run(() => GateSpawns.Tick(world), "VisitAPI: gate-triggered story spawn tick failed: ");
        Run(() => StoryLeave.Tick(world), "VisitAPI: story leave tick failed: ");
        Run(() => DialogueEffects.Tick(world), "VisitAPI: dialogue effect tick failed: ");
    }
}
