using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace AstralDivide.Client;

/// 少前 2 着色器小包：插件目录下的 gf2_shaders.bundle（Unity 6 打的 GF2/Uber、UberTrans、Eye、EyeBlend）。读进来以后，换装登记材质时
/// 把衣服包里自带的同名着色器换成包里的（渲染队列照原样），衣服包不用重打，改着色器只重打这一个包；没有这个文件、读不出来就照旧用衣服包自带的，报一句。
/// ⚠️ 1.3.5 上同步读包（AssetBundle.LoadFromFile）被裁掉了，只能异步：第一次有人调 Poll 时开始读，每帧推一步。
static class GF2Pack
{
    const string FileName = "gf2_shaders.bundle";

    static string path;
    static AssetBundleCreateRequest bundleRequest;
    static AssetBundleRequest shaderRequest;
    static AssetBundle bundle;
    static readonly Dictionary<string, Shader> shaders = new();
    static int state;           // 0 没开始 / 1 在读包 / 2 在读着色器 / 3 好了 / -1 不用了

    internal static bool Ready => state == 3;

    internal static void Init(string dir) => path = Path.Combine(dir, FileName);

    /// 每帧推一步读包；刚读完的那一帧返回 true（GF2Render 把已经登记的材质也换掉）
    internal static bool Poll()
    {
        try
        {
            if (state == 0) Begin();
            else if (state == 1 && bundleRequest.isDone) LoadShaders();
            else if (state == 2 && shaderRequest.isDone) return Collect();
        }
        catch (Exception e) { Fail(e.GetBaseException().Message); }
        return false;
    }

    static void Begin()
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Fail("no " + FileName + " next to the plugin");
            return;
        }
        bundleRequest = AssetBundle.LoadFromFileAsync(path);
        state = 1;
    }

    static void LoadShaders()
    {
        bundle = bundleRequest.assetBundle;
        if (bundle == null)
        {
            Fail("the bundle did not load (see the Unity errors above)");
            return;
        }
        shaderRequest = bundle.LoadAllAssetsAsync(Il2CppType.Of<Shader>());
        state = 2;
    }

    static bool Collect()
    {
        foreach (var o in shaderRequest.allAssets)
        {
            var s = o == null ? null : o.TryCast<Shader>();
            if (s == null || !s.isSupported) continue;
            s.hideFlags |= HideFlags.DontUnloadUnusedAsset;       // 游戏换场景时清没人用的资源，别把还没用上的着色器清掉
            shaders[s.name] = s;
        }
        if (shaders.Count == 0)
        {
            Fail("the bundle has no usable shader");
            return false;
        }
        state = 3;
        Plugin.L.LogInfo($"AstralDivide: GF2 shader pack loaded ({string.Join(", ", shaders.Keys)}); outfits use it from now on.");
        return true;
    }

    static void Fail(string why)
    {
        state = -1;
        Plugin.L.LogWarning($"AstralDivide: GF2 shader pack not used ({why}); outfits keep the shaders inside their own bundles.");
    }

    /// 把这个材质的着色器换成包里同名的（包还没好、包里没有、已经换过的不动）；渲染队列照原样
    internal static void Swap(Material m)
    {
        if (state != 3 || m == null) return;
        var old = m.shader;
        if (old == null || !shaders.TryGetValue(old.name, out var mine) || mine == null || old.Pointer == mine.Pointer) return;
        var queue = m.renderQueue;
        m.shader = mine;
        if (m.renderQueue != queue) m.renderQueue = queue;
    }
}
