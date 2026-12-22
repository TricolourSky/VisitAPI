using System.Collections.Generic;
using SemanticVersioning;
using SPTarkov.Server.Core.Models.Spt.Mod;

namespace VisitAPI.Server;

public record ModMetadata : IModMetadata
{
    /// ⚠️ GUID 不要改：别的模组声明依赖时写的就是它；要和客户端 Plugin.Guid、SP MOD 页面上填的一样。
    public string ModGuid { get; init; } = "com.sora.visitapi";
    /// 只能用字母和数字（SP MOD 的规矩）；装的文件夹还叫 VisitAPI-Server。
    public string Name { get; init; } = "VisitAPI";
    public string Author { get; init; } = "TricolourSky";
    public List<string>? Contributors { get; init; }

    /// 内容包 pack.json 的 requires 按这个版本查（ContentPacks.Version 读的是程序集版本，csproj 的 Version 要同步写成一样）。
    public Version Version { get; init; } = new("1.4.0");
    public Range SptVersion { get; init; } = new("~5.0.0");

    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/TricolourSky/VisitAPI";
    public string License { get; init; } = "MIT";
}
