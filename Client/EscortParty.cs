using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using ChatShared;
using Comfort.Common;
using EFT;
using EFT.UI;
using EFT.UI.Chat;
using EFT.UI.Matchmaker;
using HarmonyLib;
using JsonType;
using SPTushonka.Common.Http;
using InvitePanel = global::UI.Matchmaker.Group.FriendListInvitePlayerPanel;

namespace VisitAPI.Client;

/// 主菜单队伍栏里的 AI 队友：打开队伍栏时问服务端 /visitapi/escort/party，把下了单的干员作为行放进空位（只进显示名单，不进真正的队伍）；右键邀请 / 移出时改行并发 /order。
/// ⚠️ SPT 的组队路由是空壳，原生组队流程一点不碰：右键菜单挂各自的 ExecuteInteractionInternal（非泛型），不挂 SendInvite / RemovePlayerFromGroup（泛型基类、IL2CPP 共享代码，挂不了）。
/// ⚠️ 撤离时 SPT 用客户端那份档案变量整个覆盖服务端的，所以服务端回的变量要照抄进本地档案，否则订单会被改回去。
/// ⚠️ 网络请求在后台线程发，回包在 RaidWatcher 每帧的 Tick（主线程）里处理：IL2CPP 对象只能在主线程碰。好友名单只在登录时拉一次，缺干员就重拉。
static class EscortParty
{
    sealed class Member
    {
        public string Aid, Id, Nick;
    }

    const int AidBase = 9900000;
    const int Max = 4;

    /// aid → 干员（服务端名单，只有解锁了的）
    static readonly Dictionary<string, Member> ops = new();
    /// aid → 队伍栏上的那一行
    static readonly Dictionary<string, RaidPlayer> rows = new();
    /// 服务端记着的「下了哪几个单」（aid），队伍栏打开时照它补行
    static readonly List<string> picked = new();
    static int max;

    static BaseGroupPanel panel;
    static SocialNetwork social;
    static InvitePanel invitePanel;

    static Task<string> partyTask;
    static bool partyRestore;
    static Task<string> orderTask;
    static bool orderAgain;
    static Il2CppSystem.Threading.Tasks.Task<Result<ChatContacts>> friendsTask;

    /// 挂队伍栏、邀请窗、右键菜单、好友菜单的补丁。
    public static void Apply(Harmony harmony)
    {
        foreach (var t in new[] { typeof(PanelShowPatch), typeof(InviteWindowPatch), typeof(GroupActivePatch), typeof(GroupInteractivePatch),
                                  typeof(GroupExecutePatch), typeof(FriendActivePatch), typeof(FriendInteractivePatch), typeof(FriendExecutePatch) })
            Shared.Patch(harmony, t, "AI teammates may not show in the group panel");
    }

    /// RaidWatcher 每帧调：后台请求回来了就在主线程收尾。
    public static void Tick()
    {
        if (partyTask != null && partyTask.IsCompleted) FinishParty();
        if (orderTask != null && orderTask.IsCompleted) FinishOrder();
        if (friendsTask != null && friendsTask.IsCompleted) FinishFriends();
    }

    /// 9900001～9900004 是干员（服务端名单还没回来也认，免得落到原生的邀请流程里）。
    static bool IsOurs(string aid) => int.TryParse(aid, out var a) && a > AidBase && a <= AidBase + Max;

    static void Warn(string key, string message) => Shared.WarnOnce("EscortParty." + key, message);

    // ───────────────────────── 问服务端：名单和订单 ─────────────────────────

    /// restore = 回包后照订单把行补进队伍栏（队伍栏刚打开时）；正在问的话等这一次的回包。
    static void RequestParty(bool restore)
    {
        partyRestore |= restore;
        if (partyTask != null) return;
        partyTask = Task.Run(() => RequestHandler.GetJson("/visitapi/escort/party"));
    }

    static void FinishParty()
    {
        var t = partyTask;
        var restore = partyRestore;
        partyTask = null;
        partyRestore = false;
        try { Read(t.Result); }
        catch (Exception e)
        {
            Warn("party", "could not read the AI teammate party from the server: " + e.GetBaseException().Message);
            return;
        }
        if (restore) Restore();
        RefreshFriends();
    }

    /// 读回包 { max, picked: [aid], members: [{ aid, id, nick }] }。
    static void Read(string json)
    {
        ops.Clear();
        picked.Clear();
        max = 0;
        if (string.IsNullOrEmpty(json)) return;
        using var doc = JsonDocument.Parse(json);
        var d = Data(doc.RootElement);
        if (d.ValueKind != JsonValueKind.Object) return;
        if (d.TryGetProperty("max", out var m) && m.ValueKind == JsonValueKind.Number) max = Math.Clamp(m.GetInt32(), 0, Max);
        if (d.TryGetProperty("members", out var ms) && ms.ValueKind == JsonValueKind.Array)
            foreach (var x in ms.EnumerateArray())
            {
                var aid = Str(x, "aid");
                if (aid != null) ops[aid] = new Member { Aid = aid, Id = Str(x, "id"), Nick = Str(x, "nick") ?? aid };
            }
        if (d.TryGetProperty("picked", out var ps) && ps.ValueKind == JsonValueKind.Array)
            foreach (var x in ps.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) picked.Add(x.GetString());
    }

    static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : root;

    static string Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ───────────────────────── 队伍栏上的行 ─────────────────────────

    /// 队伍栏刚打开、名单回来了：先认领栏里已有的行，再照服务端的订单补行。
    static void Restore()
    {
        rows.Clear();
        if (panel == null || max <= 0) return;
        Adopt();
        foreach (var aid in picked)
            if (rows.Count < max) AddRow(aid);
        Plugin.L.LogInfo($"VisitAPI: group panel shows {rows.Count}/{max} AI teammate(s).");
    }

    /// 同一个队伍栏再打开时上次放的行可能还在：认领回来，不重复加。
    static void Adopt()
    {
        var list = panel._visibleGroupPlayers;
        if (list == null) return;
        for (var i = 0; i < list.Count; i++)
        {
            var p = list[i];
            if (p != null && IsOurs(p.AccountId)) rows[p.AccountId] = p;
        }
    }

    static bool AddRow(string aid)
    {
        if (panel == null || rows.ContainsKey(aid) || !ops.TryGetValue(aid, out var m)) return false;
        var info = new PlayerInfo
        {
            Nickname = m.Nick, Side = EPlayerSide.Savage, Level = 30,
            MemberCategory = EMemberCategory.Default, SelectedMemberCategory = EMemberCategory.Default
        };
        var row = new RaidPlayer(new GroupPlayer { AccountId = m.Aid, Id = m.Id, IsReady = true, Info = info });
        rows[aid] = row;
        panel.AddVisibleGroupPlayers(row);
        return true;
    }

    static bool DropRow(string aid)
    {
        if (!rows.Remove(aid, out var row)) return false;
        panel?.RemoveVisibleGroupPlayers(row);
        return true;
    }

    static void Invite(string aid)
    {
        if (rows.Count >= max) { Plugin.L.LogInfo($"VisitAPI: invite ignored, the group panel already has {rows.Count}/{max} AI teammates."); return; }
        if (AddRow(aid)) SendOrder();
    }

    static void Remove(string aid)
    {
        if (DropRow(aid)) SendOrder();
    }

    // ───────────────────────── 订单 ─────────────────────────

    /// 订单 = 栏上是哪几个；正在发的话，等它回来再按最新的栏发一次。
    static void SendOrder()
    {
        if (orderTask != null) { orderAgain = true; return; }
        var body = "{\"members\":[" + string.Join(",", rows.Keys.Select(a => "\"" + a + "\"")) + "]}";
        orderTask = Task.Run(() => RequestHandler.PostJson("/visitapi/escort/order", body));
    }

    static void FinishOrder()
    {
        var t = orderTask;
        orderTask = null;
        try { Mirror(t.Result); }
        catch (Exception e) { Warn("order", "the AI teammate order may not have reached the server: " + e.GetBaseException().Message); }
        if (!orderAgain) return;
        orderAgain = false;
        SendOrder();
    }

    /// 服务端回 { vars: { 变量id: 值 } }：照抄进本地档案，撤离合并时才不会把订单改回去。
    static void Mirror(string json)
    {
        var done = CopyVars(json, Shared.MenuVariables());
        Plugin.L.LogInfo($"VisitAPI: AI teammate order saved ({rows.Count} in the group panel; local variables {done}).");
    }

    /// 把回包里的 vars 照抄进给的几份本地档案（空的跳过），回「id=值」清单写日志。队伍栏改单抄菜单档案；EscortRaid 进图清订单抄本局 + 菜单档案。
    internal static string CopyVars(string json, params ProfileVariablesStorage[] stores)
    {
        if (string.IsNullOrEmpty(json)) return "none";
        using var doc = JsonDocument.Parse(json);
        var d = Data(doc.RootElement);
        if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("vars", out var vars) || vars.ValueKind != JsonValueKind.Object) return "none";
        var targets = stores.Where(s => s != null).ToList();
        if (targets.Count == 0) { Warn("mirror-store", "no local profile to copy the AI teammate order into; it may revert after a raid."); return "none"; }
        var done = new List<string>();
        foreach (var v in vars.EnumerateObject())
        {
            if (v.Value.ValueKind != JsonValueKind.Number) continue;
            var value = v.Value.GetInt32();
            var ok = true;
            foreach (var s in targets) ok &= SetLocal(s, v.Name, value);
            if (ok) done.Add($"{v.Name}={value}");
        }
        return done.Count > 0 ? string.Join(", ", done) : "none";
    }

    static bool SetLocal(ProfileVariablesStorage store, string name, int value)
    {
        try
        {
            MongoID id = name;   // 字符串隐式转换（new MongoID(string) 要多引一个程序集）
            store.SetVariableValue(id, value);
            if (store.GetVariableValue(id) == value) return true;
            Warn("mirror-" + name, $"local profile did not keep variable {name}={value}; the AI teammate order may revert after a raid.");
        }
        catch (Exception e) { Warn("mirror-" + name, $"could not copy variable {name}={value} into the local profile ({e.GetBaseException().Message}); the AI teammate order may revert after a raid."); }
        return false;
    }

    // ───────────────────────── 好友名单（刚解锁不用重开游戏） ─────────────────────────

    /// 服务端名单里有、本地好友里没有的干员：照登录的路子（ISocial.GetFriendsList）重拉好友，补进 EftFriendsList 再重建合并名单。
    static void RefreshFriends()
    {
        if (social == null || ops.Count == 0 || friendsTask != null) return;
        var list = social.EftFriendsList;
        if (list == null || ops.Keys.All(aid => Has(list, aid))) return;
        var session = social._session;
        if (session == null) return;
        friendsTask = session.GetFriendsList();
    }

    static void FinishFriends()
    {
        var t = friendsTask;
        friendsTask = null;
        try
        {
            if (t.IsFaulted || t.IsCanceled) { Warn("friends", "refreshing the friends list failed; restart the game to see new AI teammates."); return; }
            var result = t.Result;
            var fresh = result != null && result.Succeed ? result.Value?.EftFriends : null;
            var list = social?.EftFriendsList;
            if (fresh == null || list == null) return;
            var added = new List<string>();
            foreach (var m in fresh)
                if (m != null && ops.ContainsKey(m.AccountId ?? "") && !Has(list, m.AccountId)) { list.Add(m); added.Add(m.AccountId); }
            if (added.Count == 0) return;
            social.RebuildCombinedFriendsList();
            if (invitePanel != null && invitePanel.gameObject.activeInHierarchy) invitePanel.RebuildFriendList();
            Plugin.L.LogInfo($"VisitAPI: friends list refreshed, added AI teammate(s) {string.Join(", ", added)}.");
        }
        catch (Exception e) { Warn("friends-apply", "could not apply the refreshed friends list: " + e.GetBaseException().Message); }
    }

    static bool Has(Diz.Binding.BindableList<UpdatableChatMember> list, string aid)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i]?.AccountId == aid) return true;
        return false;
    }

    // ───────────────────────── 补丁 ─────────────────────────

    /// 队伍栏打开：记下这个栏，问服务端，回包后照订单补行。⚠️ GroupPanel 自己另有一个 Show，两个都要挂；同一次打开跑两遍也只问一次。
    [HarmonyPatch]
    static class PanelShowPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BaseGroupPanel), nameof(BaseGroupPanel.Show));
            yield return AccessTools.DeclaredMethod(typeof(GroupPanel), nameof(GroupPanel.Show));
        }

        static void Postfix(BaseGroupPanel __instance, SocialNetwork socialNetwork)
        {
            try
            {
                panel = __instance;
                social = socialNetwork ?? social;
                RequestParty(true);
            }
            catch (Exception e) { Warn("panel", "could not show AI teammates in the group panel: " + e.GetBaseException().Message); }
        }
    }

    /// 点空位弹邀请窗：再问一次服务端，好友里缺干员就重拉。
    [HarmonyPatch(typeof(InvitePanel), nameof(InvitePanel.Show))]
    static class InviteWindowPatch
    {
        static void Postfix(InvitePanel __instance)
        {
            try { invitePanel = __instance; RequestParty(false); }
            catch (Exception e) { Warn("invite-window", "could not refresh AI teammates for the invite window: " + e.GetBaseException().Message); }
        }
    }

    /// 队伍栏 / 邀请窗的右键菜单：干员没进栏只给「邀请进队」（没满才给），进了栏只给「移出队伍」，别的按钮都关。
    [HarmonyPatch(typeof(RaidGroupContextInteractions), nameof(RaidGroupContextInteractions.IsActive))]
    static class GroupActivePatch
    {
        static bool Prefix(RaidGroupContextInteractions __instance, ERaidPlayerButton button, ref bool __result)
        {
            var aid = __instance?._selectedPlayer?.AccountId;
            if (!IsOurs(aid)) return true;
            __result = rows.ContainsKey(aid)
                ? button == ERaidPlayerButton.RemovePlayer
                : button == ERaidPlayerButton.InviteInGroup && panel != null && rows.Count < max;
            return false;
        }
    }

    /// 原生可能按队长 / 在线把按钮置灰；干员的按钮显示了就能点。
    [HarmonyPatch(typeof(RaidGroupContextInteractions), nameof(RaidGroupContextInteractions.IsInteractive))]
    static class GroupInteractivePatch
    {
        static bool Prefix(RaidGroupContextInteractions __instance, ref IResult __result)
        {
            if (!IsOurs(__instance?._selectedPlayer?.AccountId)) return true;
            __result = SuccessfulResult.New;
            return false;
        }
    }

    /// 点了按钮：干员的不走原生（会发空壳组队请求），自己改栏、发订单。
    [HarmonyPatch(typeof(RaidGroupContextInteractions), nameof(RaidGroupContextInteractions.ExecuteInteractionInternal))]
    static class GroupExecutePatch
    {
        static bool Prefix(RaidGroupContextInteractions __instance, ERaidPlayerButton interaction)
        {
            var aid = __instance?._selectedPlayer?.AccountId;
            if (!IsOurs(aid)) return true;
            try
            {
                if (interaction == ERaidPlayerButton.InviteInGroup) Invite(aid);
                else if (interaction == ERaidPlayerButton.RemovePlayer) Remove(aid);
            }
            catch (Exception e) { Warn("group-execute", $"AI teammate {interaction} failed: " + e.GetBaseException().Message); }
            return false;
        }
    }

    /// 好友名单里右键干员：只留「邀请进组」（没进栏、没满才给），其余按钮全关。
    [HarmonyPatch(typeof(ChatMemberContextInteractions), nameof(ChatMemberContextInteractions.IsActive))]
    static class FriendActivePatch
    {
        static bool Prefix(ChatMemberContextInteractions __instance, EFriendInteractionButton button, ref bool __result)
        {
            var aid = __instance?._selectedMember?.AccountId;
            if (!IsOurs(aid)) return true;
            __result = button == EFriendInteractionButton.InviteToGroupDialogue && !rows.ContainsKey(aid) && panel != null && rows.Count < max;
            return false;
        }
    }

    [HarmonyPatch(typeof(ChatMemberContextInteractions), nameof(ChatMemberContextInteractions.IsInteractive))]
    static class FriendInteractivePatch
    {
        static bool Prefix(ChatMemberContextInteractions __instance, ref IResult __result)
        {
            if (!IsOurs(__instance?._selectedMember?.AccountId)) return true;
            __result = SuccessfulResult.New;
            return false;
        }
    }

    [HarmonyPatch(typeof(ChatMemberContextInteractions), nameof(ChatMemberContextInteractions.ExecuteInteractionInternal))]
    static class FriendExecutePatch
    {
        static bool Prefix(ChatMemberContextInteractions __instance, EFriendInteractionButton interaction)
        {
            var aid = __instance?._selectedMember?.AccountId;
            if (!IsOurs(aid)) return true;
            try
            {
                if (interaction == EFriendInteractionButton.InviteToGroupDialogue) Invite(aid);
            }
            catch (Exception e) { Warn("friend-execute", "AI teammate invite from the friends list failed: " + e.GetBaseException().Message); }
            return false;
        }
    }
}
