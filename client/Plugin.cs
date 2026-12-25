using System.IO;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;

namespace AstralDivide.Client;

/// AstralDivide 的客户端插件入口：读配置、挂各模块的补丁。模块：服装 / 头部能穿（BoneGraft）、自带骨架的衣服摆骨（KeepProp / LegFix）、
/// 服务页（TraderServices）、缩略图（ClothingIcons，icons\ 每套一张）、头像卡片（IconBodies）、眨眼 + 死后闭眼（BlinkPatch）、
/// 战局伤情表情（RaidFace / RaidMix）、待机表情（GF2Face，face\<模型>.json）、自定义兵种（CustomBots）、联机模组 FIKA 装没装都能跑（FikaLink）。
/// 头发和衣服的物理（SimLive 接游戏、SimCore 算、SimData / SimFit 读配置，sim\<模型>.json）、渲染（GF2Render / GF2Light / GF2Cameras / GF2Pack / GF2Probe / GF2Tune）。
/// ⚠️ GUID 和服务端 ModMetadata、4.1 客户端相同（Forge 规定三者一致）；版本和服务端 ModMetadata 一样。
[BepInPlugin("com.tricoloursky.astraldivide", "TricolourSky-AstralDivide", "1.0.0")]
[BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]      // 装了 FIKA 就排在它后面加载；没装照常加载
public sealed class Plugin : BasePlugin
{
    internal static ManualLogSource L;

    public override void Load()
    {
        L = Log;
        var dir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? "";
        FikaLink.Init();
        BoneGraft.LoadChains(Path.Combine(dir, "physics"));
        SimLive.Load(Path.Combine(dir, "sim"));
        var harmony = new HarmonyLib.Harmony("com.tricoloursky.astraldivide");
        BoneGraft.Apply(harmony);
        KeepProp.Apply(harmony);
        IconBodies.Apply(harmony);
        TraderServices.Apply(harmony);
        ClothingIcons.Apply(harmony, Path.Combine(dir, "icons"));
        GF2Tune.Init(Path.Combine(dir, "gf2"));
        LegFix.Init(Path.Combine(dir, "legfix"));
        GF2Pack.Init(dir);
        GF2Render.Apply(harmony);
        GF2Gun.Apply(harmony);
        L.LogInfo("AstralDivide: GF2 faces: " + GF2FaceFile.Load(Path.Combine(dir, "face"), out var unreadable) + ".");
        if (unreadable != null) L.LogWarning("AstralDivide: GF2 face file(s) unreadable, those heads blink the old way without the GF2 menu face: " + unreadable + ".");
        BlinkPatch.Apply(harmony);
        CustomBots.Apply(harmony);
        Voices.Register();
    }
}

/// 少前 2 语音包：游戏读声音时按名字查一张表（InGameBundles._phrasesPaths）找包，表里没有就不出声 → 开局把我们的加进去，不用打补丁。
/// 名字 = 外观表里那条声音的 Name / Prefab（服务端 db\CustomVoices\voices.json），包 = bundles.json 里的 key，加一个角色三处都要写。
static class Voices
{
    static readonly string[] Models =
    {
        "alva", "asteria", "basti", "cecilia", "clukay", "jiangyu", "koleda", "lenna", "lisbeth",
        "macqiato", "mityl", "nikketa", "ots14", "sop", "tololo", "vector", "welrod",
    };

    public static void Register()
    {
        foreach (var m in Models) EFT.InGameBundles._phrasesPaths["AD_" + m] = $"voices/{m}_voice.bundle";
        Plugin.L.LogInfo($"AstralDivide: {Models.Length} voice(s) registered.");
    }
}

/// 同一句提示一局游戏只报一次（换装、刷人会反复走同一段代码）
static class Once
{
    static readonly System.Collections.Generic.HashSet<string> seen = new();

    /// key：按它判「报过没有」（消息里带着每次都会变的数时用），不给就按消息本身
    public static void Warn(string message, string key = null)
    {
        if (seen.Add(key ?? message)) Plugin.L.LogWarning(message);
    }

    public static void Error(string message, string key = null)
    {
        if (seen.Add(key ?? message)) Plugin.L.LogError(message);
    }

    public static void Info(string message, string key = null)
    {
        if (seen.Add(key ?? message)) Plugin.L.LogInfo(message);
    }
}
