using System.Collections.Generic;
using SemanticVersioning;
using SPTarkov.Server.Core.Models.Spt.Mod;

namespace AstralDivide;

public record ModMetadata : IModMetadata
{
    /// ⚠️ GUID 是模组的身份证（别的模组声明依赖时写的就是它），沿用 4.1 版的值，不要改。
    /// Forge 规定它必须和客户端 BepInPlugin 的 GUID、上传时填的 GUID 三者相同。
    public string ModGuid { get; init; } = "com.tricoloursky.astraldivide";
    public string Name { get; init; } = "AstralDivide";
    public string Author { get; init; } = "TricolourSky";
    public List<string>? Contributors { get; init; }

    /// 改版本号时三处一起改：这里、两个 csproj 的 Version、客户端 Plugin 的 BepInPlugin。
    public Version Version { get; init; } = new("1.0.0");
    public Range SptVersion { get; init; } = new("~5.0.0");

    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }

    /// ⚠️ 故意是空的：别声明 `com.wtt.commonlib`（WTT-CommonLib 没有 5.0 版，服装 / 头部注入是自己做的）。
    /// 声明了却没装，服务端会直接报「缺依赖」拒绝加载 —— 比跑到一半崩更难查。
    public Dictionary<string, Range>? ModDependencies { get; init; }

    public string? Url { get; init; } = "https://github.com/TricolourSky/AstralDivide";

    /// 代码 GPL-3.0（上 Forge 要公开源码）。图片和模型另有归属。
    public string License { get; init; } = "GPL-3.0";
}
