using System;
using System.Collections.Generic;
using System.IO;
using EFT.Customization;
using HarmonyLib;
using UnityEngine;

namespace AstralDivide.Client;

/// 服装缩略图（照 4.1.6 的 ClothingIconPatch）：游戏给衣服生成图标时（ClothingIconCreator.GetIcon：把模型摆到镜头前拍一张），包路径认得出是我们哪一套的，
/// 就直接用 icons\ 里那张图，不拍了；商店列表、买衣服的弹窗、奖励预览都走这一个口子。图按「哈希 + 尺寸」分开缓存（解锁弹窗按图的原尺寸排版，塞 512 原图会撑爆），
/// 按 k 倍超采样出图（k ≤ 4、不超过原图分辨率）、pixelsPerUnit 也乘 k，排版量到的尺寸不变、不糊。
/// ⚠️ 贴图和图打上 HideAndDontSave（同 VisitAPI ChoiceWindow）：只有托管这边引用着，原生清内存时会被当成没人用的收掉。
static class ClothingIcons
{
    static readonly Dictionary<long, ClothingIcon> cache = new();
    static readonly HashSet<string> warned = new();
    static string dir;
    static string[] pngs;

    public static void Apply(HarmonyLib.Harmony harmony, string iconDir)
    {
        dir = iconDir;
        try
        {
            harmony.Patch(AccessTools.Method(typeof(ClothingIconCreator), nameof(ClothingIconCreator.GetIcon)),
                prefix: new HarmonyMethod(typeof(ClothingIcons), nameof(Prefix)));
            Plugin.L.LogInfo($"AstralDivide: hooked ClothingIconCreator.GetIcon ({Pngs().Length} icon(s)).");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not hook ClothingIconCreator.GetIcon, outfits keep the game's own icons: {e.GetBaseException().Message}");
        }
    }

    /// 是我们的衣服就用图，不让原生去拍；认不出或出错就交回原生
    static bool Prefix(CustomizationClothing clothing, IntVec2 textureSize, ref ClothingIcon __result)
    {
        try
        {
            var best = IconFor(clothing?.Prefab?.path);
            if (best == null) return true;
            var hash = IconsHash.GetClothingHash(clothing);
            var key = ((long)hash << 16) ^ (textureSize.X * 397) ^ textureSize.Y;
            if (!cache.TryGetValue(key, out var icon) || icon == null)
                cache[key] = icon = new ClothingIcon(hash, LoadScaled(best, textureSize.X, textureSize.Y));
            __result = icon;
            return false;
        }
        catch (Exception e)
        {
            if (warned.Add(e.GetType().Name)) Plugin.L.LogError($"AstralDivide: clothing icon failed, falling back to the game's own icon: {e}");
            return true;
        }
    }

    /// 这件衣服用哪张图：包路径以 clothing/<文件名>_ 开头（不分大小写）、而且文件名最长的那张（asteria_b / asteria_w 共用 asteria）；没有返回 null。
    /// 别的服装模组的包路径里碰巧带 sop、alva 这类短名不算
    static string IconFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string best = null;
        var bestLen = 0;
        var lower = path.ToLowerInvariant();
        foreach (var png in Pngs())
        {
            var key = Path.GetFileNameWithoutExtension(png).ToLowerInvariant();
            if (key.Length > bestLen && lower.StartsWith("clothing/" + key + "_", StringComparison.Ordinal))
            {
                best = png;
                bestLen = key.Length;
            }
        }
        return best;
    }

    static string[] Pngs() => pngs ??= Directory.Exists(dir) ? Directory.GetFiles(dir, "*.png") : Array.Empty<string>();

    /// 按 k 倍超采样把图缩到 w×h（mip 链 + 三线性：大图降采样走 mip，单次双线性缩 4 倍会出马赛克）
    static Sprite LoadScaled(string file, int w, int h)
    {
        var src = new Texture2D(2, 2, TextureFormat.RGBA32, true);
        ImageConversion.LoadImage(src, File.ReadAllBytes(file));
        src.filterMode = FilterMode.Trilinear;
        var k = Mathf.Clamp(src.width / Mathf.Max(1, Mathf.Max(w, h)), 1, 4);
        int rw = w * k, rh = h * k;
        var rt = RenderTexture.GetTemporary(rw, rh, 0, RenderTextureFormat.ARGB32);
        var prev = RenderTexture.active;
        Graphics.Blit(src, rt);
        RenderTexture.active = rt;
        var dst = new Texture2D(rw, rh, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, rw, rh), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        UnityEngine.Object.Destroy(src);
        dst.filterMode = FilterMode.Trilinear;
        dst.hideFlags = HideFlags.HideAndDontSave;
        var sprite = Sprite.Create(dst, new Rect(0, 0, rw, rh), new Vector2(0.5f, 0.5f), 100f * k);
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return sprite;
    }
}
