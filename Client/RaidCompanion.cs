using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using HarmonyLib;
using SPTushonka.Common.Http;
using UnityEngine;

namespace VisitAPI.Client;

/// 战局同伴的客户端这一半：同伴用剧情刷兵（`spawns\*.json` 里写 `as` 的条目）刷出来，借原版兵种的生成档案前领票（服务端按包里 `companions\<名字>.json` 换名字 / 外观 / 血量 / 武器预设）。
/// 档案好了登记成 AI 队友那一套的自己人（EscortRaid.Enlist），到了之后对话框关了再交给 EscortRaid.Join / EscortFollow 跟着玩家走（Tick 由 RaidWatcher 推）；
/// 同伴打死的、条目 `creditKills` 里写的兵种，击杀换成玩家的（KillPatch）。
/// 联机：同伴跟着「给谁刷」的那个人（who，可能是队友）；她打死的，房间里正在做这一步的人各算一只（房主换凶手，队友那边 CountKill 自己补）。
static class RaidCompanion
{
    /// 这一局同伴的档案 id → 它打死了算玩家的兵种
    static readonly Dictionary<string, HashSet<string>> credit = new(StringComparer.Ordinal);
    /// 这一局同伴的档案 id → 刷它的条目的 `as`（认「同伴在不在」用；游戏里的名字不一定等于 `as`）
    static readonly Dictionary<string, string> labels = new(StringComparer.Ordinal);
    /// 到了、但对话框还开着：先站在刷出来的地方，对话关了才开始跟
    sealed class Wait
    {
        public StorySpawns.Entry E;
        public BotOwner Bot;
        /// 跟谁（null = 本机玩家）
        public Player Who;
        public float Since;
        /// 摘下来的大脑（null = 还没摘到：刚激活那一下大脑还没起来）
        public AICoreAgentBase Agent;
        public AICoreController Ctrl;
    }

    static readonly List<Wait> waiting = new();
    /// 对话框一直不关的保险：等这么久就开始跟
    const float WaitMax = 600f;

    public static void Apply(Harmony harmony)
    {
        try { harmony.PatchAll(typeof(KillPatch)); }
        catch (Exception e) { Plugin.L.LogError($"VisitAPI: patch {nameof(RaidCompanion)}.{nameof(KillPatch)} failed, a companion's kills will not count as the player's: {e.GetBaseException().Message}"); }
    }

    /// 这一局这位同伴已经在场上、活着（已经刷过的就不刷第二个）。按刷它的条目的 `as` 认
    internal static bool IsHere(string name)
    {
        try
        {
            var alive = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.AllAlivePlayersList : null;
            if (alive == null) return false;
            foreach (var p in alive)
                if (p != null && p.IsAI && labels.TryGetValue(p.ProfileId ?? "", out var label) && p.HealthController?.IsAlive == true
                    && string.Equals(label, name, StringComparison.Ordinal)) return true;
        }
        catch { }
        return false;
    }

    /// 这位同伴要不要领票换装：借原版兵种的（`role` 写名字）要；兵种写数字编号的是模组登记的自定义兵种，样子由那个模组定、服务端直接按它生成，不领票、也不改名
    internal static bool Dressed(StorySpawns.Entry e) =>
        e?.As != null && !(e.Role?.Length > 0 && e.Role.All(char.IsAsciiDigit));

    /// 出图 / 进新的一局（TalkSpawns.Clear）。队友那一套的名单由 EscortRaid 自己清；还在等的大脑装回去（出图时兵多半在销毁，装不回去也不要紧）
    public static void Clear()
    {
        credit.Clear();
        labels.Clear();
        foreach (var w in waiting) Thaw(w);
        waiting.Clear();
    }

    static void Warn(string key, string message) => Shared.WarnOnce("RaidCompanion." + key, message);

    // ───────────────────────── 领票 ─────────────────────────

    /// 生成档案之前领票（StorySpawns 在刷兵器就绪、马上要生成时调；票 2 分钟有效）
    public static Task<string> Ticket(string name) =>
        Task.Run(() => RequestHandler.PostJson("/visitapi/companion/ticket", JsonSerializer.Serialize(new { name })));

    /// 领票的回包：领到了记一条；没领到照样生成（Built 会认出不是同伴）
    public static void TicketDone(StorySpawns.Entry e, Task<string> t)
    {
        try
        {
            if (!t.IsCompleted) { Plugin.L.LogWarning($"VisitAPI: companion {e.As}: the server did not answer the ticket in time; generating anyway."); return; }
            if (t.IsFaulted) { Plugin.L.LogWarning($"VisitAPI: companion {e.As}: could not get a ticket ({t.Exception?.GetBaseException().Message}); generating anyway."); return; }
            using var doc = JsonDocument.Parse(t.Result ?? "{}");
            var d = doc.RootElement;
            if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("data", out var inner)) d = inner;
            var ok = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            if (ok) Plugin.L.LogInfo($"VisitAPI: companion {e.As}: ticket taken, the server dresses the next {e.Role} as her.");
            else Plugin.L.LogWarning($"VisitAPI: companion {e.As}: the server refused the ticket ({t.Result}); she will look like a plain {e.Role}.");
        }
        catch (Exception ex) { Plugin.L.LogWarning($"VisitAPI: companion {e.As}: could not read the ticket answer: {ex.GetBaseException().Message}"); }
    }

    // ───────────────────────── 认人、到了 ─────────────────────────

    /// 档案生成好了（StorySpawns）：领了票的核对名字（对不上 = 多半拿了缓存里的旧档案，记警告、改名照样用）；登记成自己人、记下哪些击杀算玩家的、记下是哪条刷的
    public static void Built(StorySpawns.Entry e, Il2CppSystem.Collections.Generic.List<Profile> profiles)
    {
        if (profiles == null) return;
        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            if (p?.Info == null) continue;
            if (Dressed(e) && !string.Equals(p.Info.Nickname, e.As, StringComparison.Ordinal))
            {
                Warn("dress " + e.As, $"companion {e.As}: the profile came back as '{p.Info.Nickname}', not dressed by the server "
                    + $"(taken from the game's profile cache?); renamed, but her look, health and weapon are a plain {e.Role}'s this raid.");
                p.Info.Nickname = e.As;
            }
            EscortRaid.Enlist(p.Id);
            credit[p.Id] = new HashSet<string>(e.CreditKills, StringComparer.OrdinalIgnoreCase);
            labels[p.Id] = e.As;
        }
    }

    /// 到了（StorySpawns 的激活回调）。对话框还开着就先站在刷出来的地方，对话关了再交给 AI 队友那一套跟着玩家走（Tick）。
    /// 这期间同伴已经是对玩家友好的自己人（建组时按档案认的），只是「你的敌人就是它的敌人」要等跟上以后才生效。
    public static void Arrived(StorySpawns.Entry e, BotOwner bot, Player who)
    {
        try
        {
            var id = bot?.Profile?.Id;
            if (id == null || !credit.ContainsKey(id)) return;
            var at = bot.Position;
            Plugin.L.LogInfo($"VisitAPI: companion {e.As} arrived at ({at.x:0.##}, {at.y:0.##}, {at.z:0.##}), difficulty {bot.Profile?.Info?.Settings?.BotDifficulty}, {Hp(bot.GetPlayer)}.");
            if (!Room.InDialog(who)) { Follow(e, bot, who, "right away"); return; }
            StorySpawns.Hold(bot);
            var w = new Wait { E = e, Bot = bot, Who = who, Since = Time.unscaledTime };
            Freeze(w);
            waiting.Add(w);
            Plugin.L.LogInfo($"VisitAPI: companion {e.As} waits where she spawned until the dialogue closes (own AI {(w.Agent != null ? "paused" : "not up yet")}).");
        }
        catch (Exception ex) { Warn("arrived", $"companion {e.As} arrived but could not be set up: {ex.GetBaseException().Message}"); }
    }

    /// 带路的同伴到了（StorySpawns 的激活回调；条目写了 `lead`）：同 AI 队友登记、交给 EscortFollow 并告诉它这一只是带路的
    /// （等 lead.done 的目标打勾、对话关了以后沿路线走在前面，见 EscortLead.cs）。到之前对话就开着也不要紧，EscortFollow 自己等对话关
    public static void Lead(StorySpawns.Entry e, BotOwner bot, Player who)
    {
        try
        {
            var id = bot?.Profile?.Id;
            if (id == null || !credit.ContainsKey(id)) return;
            var at = bot.Position;
            Plugin.L.LogInfo($"VisitAPI: companion {e.As} (guide) arrived at ({at.x:0.##}, {at.y:0.##}, {at.z:0.##}), {Hp(bot.GetPlayer)}.");
            EscortRaid.Join(bot, who);
            if (!EscortFollow.SetLead(bot, e)) Warn("lead " + e.Id, $"companion {e.As}: could not hand her the route; she follows the player instead.");
        }
        catch (Exception ex) { Warn("lead", $"companion {e.As} (guide) arrived but could not be set up: {ex.GetBaseException().Message}"); }
    }

    /// 同伴要离开地图了（StoryLeave 调）：还在「等对话关」的就不等了，大脑装回去、从等的名单里拿掉
    internal static void Forget(BotOwner bot)
    {
        var i = waiting.FindIndex(w => w.Bot != null && bot != null && w.Bot.Pointer == bot.Pointer);
        if (i < 0) return;
        Thaw(waiting[i]);
        waiting.RemoveAt(i);
    }

    /// RaidWatcher 战局里 0.25 秒一次：等着的同伴站住、看着玩家；对话关了、看见敌人（或等太久）就开始跟
    public static void Tick()
    {
        if (waiting.Count == 0) return;
        var me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
        for (var i = waiting.Count - 1; i >= 0; i--)
        {
            var w = waiting[i];
            if (w.Bot == null || w.Bot.IsDead) { waiting.RemoveAt(i); continue; }
            var why = !Room.InDialog(w.Who) ? "the dialogue closed" : Time.unscaledTime - w.Since >= WaitMax ? $"after waiting {WaitMax:0} s"
                : NpcTalk.SawEnemy(w.Bot, out var seen) ? seen : null;
            if (why == null) { Stay(w, w.Who ?? me); continue; }
            waiting.RemoveAt(i);
            Thaw(w);
            Follow(w.E, w.Bot, w.Who, why);
        }
    }

    /// 等着时：大脑没摘到就再摘（刚激活那一下还没起来），停步、看着玩家的头
    static void Stay(Wait w, Player me)
    {
        try
        {
            if (w.Agent == null) Freeze(w);
            if (w.Agent != null && me != null) w.Bot.Steering.LookToPoint(NpcTalk.Head(me));
        }
        catch (Exception e) { Warn("stay", $"companion {w.E.As} could not keep still while waiting: {e.GetBaseException().Message}"); }
    }

    /// 站住（做法同 NpcTalk / EscortFollow 的「摘大脑」）：停步、收冲刺、枪口放低。视觉 / 记忆摘了照样更新，所以看见敌人照样判得出来。
    /// ⚠️ 只叫暂停巡逻停不住 BOSS 兵，必须摘大脑
    static void Freeze(Wait w)
    {
        try
        {
            var a = w.Bot.Brain?.Agent;
            var c = a?._aiCoreController;
            if (a == null || c == null) return;
            c._listAgents.Remove(a);
            w.Agent = a;
            w.Ctrl = c;
            w.Bot.StopMove();
            w.Bot.Sprint(false);
            w.Bot.GetPlayer?.MovementContext?.SetPatrol(true);
        }
        catch (Exception e) { Warn("freeze", $"companion {w.E.As} could not be held still while waiting: {e.GetBaseException().Message}"); }
    }

    /// ⚠️ 装回大脑、端枪（交给 EscortFollow 之前：它自己从「大脑在跑」开始管，接手时再摘）。先从待删单里去掉再加回运行名单
    static void Thaw(Wait w)
    {
        if (w.Agent == null) return;
        try
        {
            w.Ctrl._listToDel.Remove(w.Agent);
            w.Ctrl._listAgents.Add(w.Agent);   // 运行名单是 HashSet，已经在里面也不会加第二份
            if (!w.Bot.IsDead) w.Bot.GetPlayer?.MovementContext?.SetPatrol(false);
        }
        catch (Exception e) { Warn("thaw", $"companion {w.E.As} could not get her own AI back: {e.GetBaseException().Message}"); }
        w.Agent = null;
        w.Ctrl = null;
    }

    /// 接手一只已经在场的兵当同伴（对话里叫它跟上、对话关了以后 StoryPerch 调）：照 Built 登记，再交给 AI 队友那一套跟到撤离。
    /// 它刷出来时没登记（趴着时对玩家中立、按 F 能聊），所以这里补；敌我由 EscortRaid.Join 当场重算
    internal static void Adopt(StorySpawns.Entry e, BotOwner bot, Player who)
    {
        var id = bot?.Profile?.Id;
        if (id == null) return;
        EscortRaid.Enlist(id);
        credit[id] = new HashSet<string>(e.CreditKills, StringComparer.OrdinalIgnoreCase);
        labels[id] = e.As ?? bot.Profile?.Info?.Nickname ?? "companion";
        Follow(e, bot, who, "the player asked her to come along");
    }

    /// 同伴跟着的人倒下 / 撤离了：还活着的同伴接下来跟谁（联机；这张图上还在做要她的那一步的人）；没有 = null
    internal static Player NextOwner(List<BotOwner> escorts, GameWorld world)
    {
        foreach (var b in escorts)
            if (Shared.Alive(b) && labels.TryGetValue(b.Profile?.Id ?? "", out var name) && StorySpawns.NextFor(name, world) is { } p) return p;
        return null;
    }

    static void Follow(StorySpawns.Entry e, BotOwner bot, Player who, string why)
    {
        try
        {
            EscortRaid.Join(bot, who);
            var roles = credit.TryGetValue(bot.Profile.Id, out var r) ? r : new HashSet<string>();
            Plugin.L.LogInfo($"VisitAPI: companion {e.As} follows the player until extraction ({why})"
                + (roles.Count > 0 ? $"; her kills of {string.Join(", ", roles)} count as the player's." : "."));
        }
        catch (Exception ex) { Warn("follow", $"companion {e.As} could not start following: {ex.GetBaseException().Message}"); }
    }

    /// 战局里的对话屏开着。读不到当关着 —— 宁可马上跟，别让同伴一直站着。StoryPerch 也用
    internal static bool DialogOpen() => DialogOpen(false);

    /// 战局里的对话屏开着；读不到时回 whenUnknown（NpcTalk 当开着，同伴当关着）
    internal static bool DialogOpen(bool whenUnknown)
    {
        try
        {
            var dialog = MonoBehaviourSingleton<EFT.UI.CommonUI>.Instance?.TraderDialogScreen;
            return dialog != null && dialog.gameObject.activeInHierarchy;
        }
        catch { return whenUnknown; }
    }

    // ───────────────────────── 击杀算玩家的 ─────────────────────────

    /// 死的那一刻原生按「最后打它的人」记击杀（Player.OnDead → OnBeenKilledByAggressor，里面凶手的 StatisticsManager.OnEnemyKill 记击杀、任务计数）。
    /// 凶手是我们的同伴、死的是它 creditKills 里的兵种 → 换成玩家。「最后打它的人」本身不改（击杀提示、他那一组的反应照原样）。
    [HarmonyPatch(typeof(LocalPlayer), nameof(LocalPlayer.OnBeenKilledByAggressor))]
    static class KillPatch
    {
        /// 这一次死亡换过凶手（后缀据此核对玩家那条击杀记录带没带上武器）
        static IntPtr credited;

        static void Prefix(LocalPlayer __instance, ref IPlayer aggressor, EFT.Ballistics.DamageInfo damageInfo, EBodyPart bodyPart, EDamageType lethalDamageType)
        {
            credited = IntPtr.Zero;
            if (StorySpawns.AnyCreditPlayer && CreditStory(__instance, ref aggressor, damageInfo, bodyPart)) return;   // 剧情刷兵 creditPlayer
            if (credit.Count == 0) return;
            Died(__instance, aggressor, bodyPart, lethalDamageType);
            if (aggressor == null) return;
            try
            {
                if (!credit.TryGetValue(aggressor.ProfileId ?? "", out var roles) || roles.Count == 0) return;
                var role = __instance.Profile?.Info?.Settings?.Role.ToString();
                if (role == null || !roles.Contains(role)) return;
                TellKill("companion", __instance, role, aggressor, bodyPart);
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                var me = world?.MainPlayer;
                if (!Room.Here(me) || !StorySpawns.Takes(role, true, world)) return;
                var gun = FillWeapon(damageInfo, aggressor);
                aggressor = me;
                credited = __instance.Pointer;
                Plugin.L.LogInfo($"VisitAPI: companion killed {__instance.Profile?.Info?.Nickname} ({role}); the kill counts as the player's{gun}.");
            }
            catch (Exception e) { Warn("kill", "could not credit a companion's kill to the player: " + e.GetBaseException().Message); }
        }

        /// 死的是剧情刷兵条目写了 `creditPlayer` 的兵，凶手不是玩家（别的 AI、摔死、自己的雷……）→ 换成玩家，任务的击杀目标照样算。
        /// 伤害没带武器就补上玩家手里的（同 FillWeapon）。返回 true = 这一下处理过了
        static bool CreditStory(LocalPlayer victim, ref IPlayer aggressor, EFT.Ballistics.DamageInfo damageInfo, EBodyPart bodyPart)
        {
            try
            {
                if (!StorySpawns.CreditsPlayer(victim.ProfileId)) return false;
                var role = victim.Profile?.Info?.Settings?.Role.ToString() ?? "";
                TellKill("story", victim, role, aggressor, bodyPart);
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                var me = world?.MainPlayer;
                if (!Room.Here(me) || !StorySpawns.Takes(role, false, world)) return true;
                if (aggressor != null && aggressor.ProfileId == me.ProfileId) return true;
                var who = aggressor == null ? "nobody" : aggressor.Profile?.Info?.Nickname ?? "?";
                var gun = FillWeapon(damageInfo, me);
                aggressor = me;
                credited = victim.Pointer;
                Plugin.L.LogInfo($"VisitAPI: story bot {victim.Profile?.Info?.Nickname} was killed by {who}; the kill counts as the player's{gun}.");
            }
            catch (Exception e) { Warn("story-kill", "could not credit a story bot's death to the player: " + e.GetBaseException().Message); }
            return true;
        }

        /// 核对（只记日志）：玩家最新一条击杀记录（原生 OnEnemyKill 第一行记的，武器 = 这一下伤害的武器）带没带上武器。没带 = 补的武器没传进原生，任务计数照样跳过
        static void Postfix(LocalPlayer __instance)
        {
            if (credited == IntPtr.Zero || __instance == null || __instance.Pointer != credited) return;
            credited = IntPtr.Zero;
            try
            {
                var victims = Singleton<GameWorld>.Instance?.MainPlayer?.Profile?.EftStats?.Victims;
                if (victims == null || victims.Count == 0)
                {
                    Plugin.L.LogWarning("VisitAPI: a companion's credited kill left no kill record on the player; quest kill objectives will not count it.");
                    return;
                }
                var last = victims[victims.Count - 1];
                if (string.IsNullOrEmpty(last.Weapon))
                    Plugin.L.LogWarning($"VisitAPI: the credited kill of {last.Name} was recorded without a weapon; quest kill objectives will not count it.");
                else Plugin.L.LogInfo($"VisitAPI: the credited kill of {last.Name} was recorded with weapon {last.Weapon}; quest kill objectives can count it.");
            }
            catch (Exception e) { Warn("victims", "could not check a companion's credited kill record: " + e.GetBaseException().Message); }
        }
    }

    /// 这个人是同伴，而且这个兵种她打死了算玩家的（StoryKeep 联机时用）
    internal static bool Credits(IPlayer by, string role) =>
        role != null && credit.TryGetValue(by?.ProfileId ?? "", out var roles) && roles.Contains(role);

    /// 房主：这一只要算给正在做这一步的队友。how = companion（同伴打死的）/ story（creditPlayer 的兵，谁打死都算）
    static void TellKill(string how, Player victim, string role, IPlayer by, EBodyPart part) =>
        Room.Tell("kill", $"{how}\t{victim.ProfileId}\t{role}\t{by?.ProfileId}\t{(int)part}");

    /// 客机：房主说这一只要算（TellKill 那几个字段）。自己也在做这一步就补一次原生的击杀计数（照 FIKA 给队友补击杀的写法，每个目标名各问一遍）；自己打死的原生已经算过了
    internal static void CountKill(string[] f)
    {
        var world = Singleton<GameWorld>.Instance;
        var me = world?.MainPlayer;
        if (f.Length < 5 || !Room.Here(me) || f[3] == me.ProfileId || !StorySpawns.Takes(f[2], f[0] == "companion", world)) return;
        var victim = world.GetEverExistedPlayerByProfileId(f[1]);
        var gun = GunOf(world.GetEverExistedPlayerByProfileId(f[3])) ?? GunOf(me);
        if (victim == null || gun == null) { Warn("count", $"a {f[2]} killed for this player's quest could not be counted ({(gun == null ? "no weapon" : "its body is gone")})."); return; }
        var its = victim.HealthController;
        var mine = me.HealthController;
        var distance = Vector3.Distance(me.Position, victim.Position);
        foreach (var target in Targets(victim, f[2]))
            me.QuestController.CheckKillConditionCounter(target, f[1], victim.Inventory.EquippedInSlotsTemplateIds, gun, (EBodyPart)int.Parse(f[4]), me.Location, distance, f[2],
                me.CurrentHour, its.BodyPartEffects, mine.BodyPartEffects, victim.TriggerZones, mine.ActiveBuffsNames(), its.ActiveBuffsNames());
        Plugin.L.LogInfo($"VisitAPI: {victim.Profile?.Info?.Nickname} ({f[2]}) was killed for this step of the story; counted for this player's quests too.");
    }

    /// 任务的击杀目标里怎么称呼他（和原生一样：PMC 兵种按阵营，其余都是 Savage）
    static string[] Targets(Player victim, string role) =>
        role == "pmcBEAR" || role != "pmcUSEC" && victim.Side == EPlayerSide.Bear ? new[] { "Bear", "AnyPmc", "Enemy", "Any" }
        : role == "pmcUSEC" || victim.Side == EPlayerSide.Usec ? new[] { "Usec", "AnyPmc", "Enemy", "Any" }
        : new[] { "Savage", "Bot", "Any" };

    /// 手里拿着的，手里没有就拿主武器槽那把
    static EFT.InventoryLogic.Item GunOf(Player p) =>
        p == null ? null : p.HandsController?.Item ?? p.Equipment?.GetSlot(EFT.InventoryLogic.EquipmentSlot.FirstPrimaryWeapon)?.ContainedItem;

    /// ⚠️ 原生任务计数碰到「武器」是空的就整条跳过（ConditionalController.CheckHitConditionCounter：weapon == null → 不算）。
    /// 同伴主枪打出的子弹原生不带武器，击杀记到了玩家名下、任务却不打勾。所以伤害的武器为空时补上它手里的枪（手里没有就拿主武器槽那把）；不空的不动
    static string FillWeapon(EFT.Ballistics.DamageInfo d, IPlayer companion)
    {
        try
        {
            if (d == null || d.Weapon != null) return "";
            var item = GunOf(Singleton<GameWorld>.Instance?.GetAlivePlayerByProfileID(companion.ProfileId));
            if (item == null) return " (the hit carries no weapon and none was found on her; quest kill objectives will not count it)";
            d.Weapon = item;
            return $" (the hit carried no weapon; filled in hers, {item.TemplateId})";
        }
        catch (Exception e)
        {
            Warn("gun", "could not fill in the weapon of a companion's kill: " + e.GetBaseException().Message);
            return "";
        }
    }

    /// 同伴自己死了记一条日志：谁打的、打在哪、什么伤
    static void Died(LocalPlayer victim, IPlayer aggressor, EBodyPart part, EDamageType type)
    {
        try
        {
            if (!credit.ContainsKey(victim.ProfileId ?? "")) return;
            var who = aggressor == null ? "nobody" : $"{aggressor.Profile?.Info?.Nickname} ({aggressor.Profile?.Info?.Settings?.Role})";
            Plugin.L.LogWarning($"VisitAPI: companion {victim.Profile?.Info?.Nickname} died: killed by {who}, lethal hit on {part} ({type}).");
        }
        catch (Exception e) { Warn("died", "could not describe a companion's death: " + e.GetBaseException().Message); }
    }

    /// 头 / 胸的血（现在 / 上限），到的时候记一条日志，核对服务端给的血量在游戏里生效了没有
    static string Hp(Player p)
    {
        try
        {
            var hc = p.HealthController;
            var head = hc.GetBodyPartHealth(EBodyPart.Head, false);
            var chest = hc.GetBodyPartHealth(EBodyPart.Chest, false);
            return $"head {head.Current:0}/{head.Maximum:0}, thorax {chest.Current:0}/{chest.Maximum:0}";
        }
        catch (Exception e) { return "health unreadable (" + e.GetBaseException().Message + ")"; }
    }
}
