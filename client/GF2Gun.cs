using System;
using System.Collections.Generic;
using EFT.AssetsManager;
using HarmonyLib;
using UnityEngine;

namespace AstralDivide.Client;

/// 少前 2 专属武器的渲染：枪和配件每次从对象池拿出来时（战局里掏枪、地上的枪、图标、查看、改装都走这里），把用少前 2 着色器的渲染器登记给 GF2Render，
/// 之后和衣服走同一套补画。着色器 GF2/Gun_Icon 在 weapons/gf2_gun.bundle 里，游戏按 bundles.json 的依赖自己读，不用像衣服那样换着色器。
/// 灯光怎么用见着色器 GF2Gun.cginc：菜单类的相机照少前 2 官方武器图打光，战局相机吃游戏的光。
static class GF2Gun
{
    const string ShaderName = "GF2/Gun_Icon";

    /// 名字 → 是不是我们的枪 / 配件：开局一下子拿出来几千件东西，每种只认一次
    static readonly Dictionary<string, bool> known = new();

    internal static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(AssetPoolObject), nameof(AssetPoolObject.OnGetFromPool)),
                postfix: new HarmonyMethod(typeof(GF2Gun), nameof(TakenPostfix)));
            Plugin.L.LogInfo("AstralDivide: hooked AssetPoolObject.OnGetFromPool (GF2 guns).");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not hook AssetPoolObject.OnGetFromPool, GF2 guns keep only their basic shading: {e.GetBaseException().Message}");
        }
    }

    static void TakenPostfix(AssetPoolObject __instance)
    {
        try
        {
            if (FikaLink.Headless) return;
            var name = __instance.name;
            if (known.TryGetValue(name, out var ours) && !ours) return;
            var list = __instance.Renderers;
            if (list == null || list.Count == 0) return;
            var found = 0;
            for (var i = 0; i < list.Count; i++)
                if (Register(list[i])) found++;
            known[name] = found > 0;
            if (found > 0) Once.Info($"AstralDivide: GF2 gun render on {name} ({found} renderer(s)).", "gf2 gun " + name);
        }
        catch (Exception e) { Once.Error("AstralDivide: registering a GF2 gun failed (reported once): " + e, "gf2 gun"); }
    }

    /// 这个渲染器用的是枪的着色器就登记，返回是不是
    static bool Register(Renderer r)
    {
        var m = r == null ? null : r.sharedMaterial;
        var shader = m == null ? null : m.shader;
        if (shader == null || shader.name != ShaderName) return false;
        GF2Render.RegisterGun(r, m);
        return true;
    }
}
