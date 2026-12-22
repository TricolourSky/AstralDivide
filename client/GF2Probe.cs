using System;
using System.Diagnostics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AstralDivide.Client;

/// 战局里场景最亮的平行光（Brightest）：天空系统没有太阳时（藏身处这类），GF2Render 拿它当主光。只在天空没有太阳（或太阳没开）时才找：
/// 全场的灯每 2 秒重列一遍，分摊到很多帧里慢慢列（一帧最多看 256 盏），不会在某一帧顿一下；有太阳时不找，留着上一次的结果。
/// ⚠️ EFT 1.3.5 起 LightProbes.GetInterpolatedProbe、读 Light.renderMode 在 interop 里都是补出来的、一调就抛（游戏本体也没有别的接口），所以不取头骨处的探针：
/// 环境光交给 Unity 自己给这个物体插值的探针（shader 里 _GF2ProbeOn 一直是 0 → 用 unity_SH*）；「不重要」的点光 / 聚光照不到她（分不出哪盏不重要，全折进去会把重要的灯算两遍）。
static class GF2Probe
{
    const int Chunk = 256;                  // 重列时一帧最多看几盏灯

    static Il2CppArrayBase<Light> pending;  // 正在重列的那一批（列完清空）
    static Light best;
    static float bestIntensity, nextScan;
    static int cursor;
    static bool errorLogged;
    static readonly Stopwatch watch = new();

    /// 场景里最亮的、开着的平行光（上一次重列时的；没有 = null）
    internal static Light Brightest { get; private set; }

    /// 排查用：上一次重列一共多少盏灯、取全场灯那一下花了多少毫秒
    internal static int LastLights;
    internal static double LastFindMs;

    /// 战局里天空没有太阳时每帧调：到点了就取一遍全场的灯，之后每帧看一小段，看完换上新的最亮平行光，2 秒后再来
    internal static void Rescan()
    {
        try
        {
            if (pending == null)
            {
                if (Time.unscaledTime < nextScan) return;
                watch.Restart();
                pending = UnityEngine.Object.FindObjectsOfType<Light>();
                LastFindMs = watch.Elapsed.TotalMilliseconds;
                best = null;
                bestIntensity = 0f;
                cursor = 0;
            }
            var end = Math.Min(cursor + Chunk, pending.Length);
            for (; cursor < end; cursor++) Look(pending[cursor]);
            if (cursor >= pending.Length) Finish();
        }
        catch (Exception e)
        {
            pending = null;
            nextScan = Time.unscaledTime + 2f;
            if (!errorLogged) Plugin.L.LogError($"AstralDivide: GF2 light scan failed (reported once): {e}");
            errorLogged = true;
        }
    }

    /// 看一盏灯：开着的平行光记最亮的那盏
    static void Look(Light l)
    {
        if (l == null || l.type != LightType.Directional || !l.isActiveAndEnabled) return;
        var intensity = l.intensity;
        if (intensity <= bestIntensity) return;
        best = l;
        bestIntensity = intensity;
    }

    static void Finish()
    {
        LastLights = pending.Length;
        Brightest = best;
        pending = null;
        best = null;
        nextScan = Time.unscaledTime + 2f;
    }

    /// 不在战局了：放掉（留着会一直拽着已经卸掉的地图上的灯）
    internal static void Clear()
    {
        if (pending == null && Brightest == null) return;
        pending = null;
        best = null;
        Brightest = null;
        nextScan = 0f;
    }

    /// 直接填字段（不走游戏那边的构造函数，每帧要建好几个）
    internal static Vector4 V4(float x, float y, float z, float w)
    {
        Vector4 v = default;
        v.x = x;
        v.y = y;
        v.z = z;
        v.w = w;
        return v;
    }
}
