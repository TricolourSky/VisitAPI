using System;
using System.IO;
using System.Reflection;
using BepInEx.Unity.IL2CPP;

namespace VisitAPI.Client;

/// 联机的开关：装了 FIKA 才加载同一个文件夹里的 VisitAPI.Fika.dll，由它收发房间里的消息（见 Room）。没装 FIKA 什么都不做。
/// ⚠️ 那个 DLL 引用 Fika.Core，没装 FIKA 时一加载就出错，所以它不写 BepInPlugin（不让 BepInEx 自己加载），由这里按需加载。
static class FikaLink
{
    const string FikaGuid = "com.fika.core";
    const string Dll = "VisitAPI.Fika.dll";

    static bool tried;

    /// RaidWatcher 第一拍调一次（这时别的插件都加载完了）
    public static void Load()
    {
        if (tried) return;
        tried = true;
        if (!IL2CPPChainloader.Instance.Plugins.ContainsKey(FikaGuid)) return;
        var path = Path.Combine(Path.GetDirectoryName(typeof(FikaLink).Assembly.Location) ?? "", Dll);
        if (!File.Exists(path))
        {
            Plugin.L.LogWarning($"VisitAPI: FIKA is installed but {Dll} is missing next to VisitAPI.Client.dll; in co-op raids story bots only follow the host's quests and clients cannot talk to them.");
            return;
        }
        try
        {
            Assembly.LoadFrom(path).GetType("VisitAPI.Fika.Link", throwOnError: true).GetMethod("Start").Invoke(null, null);
            Plugin.L.LogInfo("VisitAPI: FIKA found, co-op story support is on.");
        }
        catch (Exception e) { Plugin.L.LogWarning($"VisitAPI: {Dll} could not start (made for another FIKA version?); co-op raids fall back to the host's quests only: {e.GetBaseException().Message}"); }
    }
}
