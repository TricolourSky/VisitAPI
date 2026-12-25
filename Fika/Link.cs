using System;
using System.Collections.Generic;
using EFT.Interactive;
using Fika.Core.Main.Components;
using Fika.Core.Main.Utils;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using Fika.Core.Networking.LiteNetLib.Utils;
using HarmonyLib;
using VisitAPI.Client;

namespace VisitAPI.Fika;

/// 房间里来回的唯一一种包：谁发的（档案 id）、什么事、内容。写法见 VisitAPI.Client 的 Room
public struct StoryPacket : INetSerializable
{
    public string From, Kind, Body;

    public readonly void Serialize(NetDataWriter writer)
    {
        writer.Put(From);
        writer.Put(Kind);
        writer.Put(Body);
    }

    public void Deserialize(NetDataReader reader)
    {
        From = reader.GetString();
        Kind = reader.GetString();
        Body = reader.GetString();
    }
}

/// VisitAPI 和 FIKA 之间的那根线：FIKA 连上 / 断开房间时告诉 Room，替它收发 StoryPacket。剧情逻辑一行都不在这里。
/// ⚠️ 不写 BepInPlugin：没装 FIKA 时这个 DLL 加载不了，由 VisitAPI.Client 的 FikaLink 看着装没装再加载。
/// ⚠️ 对方没登记过的包，FIKA 收到会抛错：客机先给房主打招呼，房主只回打过招呼的人（peers）。
public static class Link
{
    static IFikaNetworkManager net;
    /// 房主：打过招呼的队友（档案 id → 他那条线）
    static readonly Dictionary<string, NetPeer> peers = new(StringComparer.Ordinal);

    /// FikaLink 加载完调一次
    public static void Start()
    {
        FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerCreatedEvent>(Created);
        FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerDestroyedEvent>(Destroyed);
        FikaEventDispatcher.SubscribeEvent<PeerDisconnectedEvent>(Lost);
        new Harmony("com.sora.visitapi.fika").PatchAll(typeof(ClaimPatch));
    }

    /// 房间连上了（建房 / 进房；转移地图时会再来一次）
    static void Created(FikaNetworkManagerCreatedEvent e)
    {
        net = e.Manager;
        net.RegisterPacket<StoryPacket, NetPeer>(Got);
        Room.Open(FikaBackendUtils.IsServer, FikaBackendUtils.IsHeadless, Send, Left, Downed);
    }

    static void Destroyed(FikaNetworkManagerDestroyedEvent e)
    {
        net = null;
        peers.Clear();
        Room.Close();
    }

    static void Lost(PeerDisconnectedEvent e)
    {
        foreach (var (id, peer) in new Dictionary<string, NetPeer>(peers))
        {
            if (peer != e.Peer) continue;
            peers.Remove(id);
            Room.Lost(id);
        }
    }

    static void Got(StoryPacket packet, NetPeer peer)
    {
        if (FikaBackendUtils.IsServer && !string.IsNullOrEmpty(packet.From)) peers[packet.From] = peer;
        Room.Receive(packet.From, packet.Kind, packet.Body);
    }

    /// 客机只能发给房主；房主发给一个人（to）或打过招呼的所有人
    static void Send(string to, string from, string kind, string body)
    {
        if (net == null) return;
        var packet = new StoryPacket { From = from, Kind = kind, Body = body };
        if (!FikaBackendUtils.IsServer) { net.SendData(ref packet, DeliveryMethod.ReliableOrdered); return; }
        foreach (var (id, peer) in peers)
            if (to == null || to == id) net.SendDataToPeer(ref packet, DeliveryMethod.ReliableOrdered, peer);
    }

    /// 这个人已经撤离了（撤离了的房主身子还留在图上）
    static bool Left(string profileId)
    {
        var room = net?.CoopHandler;
        if (room == null) return false;
        foreach (var id in room.ExtractedPlayers)
            if (room.Players.TryGetValue(id, out var p) && p != null && p.ProfileId == profileId) return true;
        return false;
    }

    /// 这个人倒在地上等人救
    static bool Downed(string profileId)
    {
        var room = net?.CoopHandler;
        if (room == null) return false;
        foreach (var p in room.HumanPlayers)
            if (p != null && p.ProfileId == profileId) return p.Downed;
        return false;
    }

    /// FIKA 里一个对话点一次只许一个人用：按 F 先占位，客机还要等房主批了再直接开对话。我们有两种点不是拿来开对话的 —— 按 F 做任务动作的、这一刻不该开的：
    /// 占了位，客机会把它们当对话打开，房主按过一次就一直占着。这两种不占位，照原样走我们自己的那一套
    [HarmonyPatch(typeof(DialogEntryOccupancy), nameof(DialogEntryOccupancy.TryStartDialog))]
    static class ClaimPatch
    {
        static bool Prefix(RaidDialogEntryPoint entryPoint, ref bool __result)
        {
            try { if (Room.NeedsClaim(entryPoint)) return true; }
            catch { return true; }
            __result = true;
            return false;
        }
    }
}
