using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using UnityEngine;
using UnityEngine.Rendering;

namespace AstralDivide.Client;

/// 少前 2 渲染里「按相机分」的事（照 4.1.6 的 GF2Cameras）：① 哪台相机算战局相机：只有战局里的主视角和瞄具相机（塔科夫的 ShadowMaskExtractor 也只认这两台），
/// 其它相机（主菜单、角色页、选人、加载画面、背包预览）都用展示灯光；藏身处也算「其它」（那里没有太阳和天空光，战局那套只剩房间光、又平又亮）；② 太阳的屏幕阴影给半透明件（游戏不给半透明的东西算，屋里头纱和衣服上的字像在发光）：
/// 照 ShadowMaskExtractor，命令缓冲挂在天空系统的太阳上，每台战局相机画之前录成「当场拷进这台相机自己的图 → 设成全局 → 标记 1」，别的相机录成空的。
/// ⚠️ 不能按「有没有 GameWorld」判战局相机：加载地图时 GameWorld 已经建好、画面上还是预览面板；1.3 上进过一次藏身处以后，回到菜单 GameWorld 也一直在。
static class GF2Cameras
{
    static class Id
    {
        public static readonly int SunMask = Shader.PropertyToID("_GF2SunMask");
        public static readonly int SunMaskOn = Shader.PropertyToID("_GF2SunMaskOn");

        static Id() { }
    }

    /// 一台战局相机自己的那张太阳阴影图
    sealed class MaskRec
    {
        public Camera Cam;
        public RenderTexture RT;
        public RenderTargetIdentifier Target;
    }

    /// 这一帧的战局主视角 / 瞄具相机（没有就是 0）。按指针比：同一台相机在游戏那边只有一个对象
    static IntPtr main, optic;
    /// 藏身处的主视角 / 瞄具相机：不算战局相机，另外记着（枪要照拿在手里的亮度画）
    static IntPtr homeMain, homeOptic;
    static readonly Dictionary<IntPtr, MaskRec> masks = new();
    static CommandBuffer maskCb;
    static Light maskLight;             // 现在挂着命令缓冲的那盏太阳
    static IntPtr maskLightPtr;
    static RenderTargetIdentifier currentActive;
    static RenderTextureFormat maskFormat;
    static bool formatKnown;
    static IntPtr worldPtr;             // 上次认过的 GameWorld
    static float nextWorldCheck;        // 下一次重新认的时间（1 秒一次，防同一个地址换了个世界）
    static bool hideout;

    /// 有没有 GameWorld（战局或藏身处加载着）
    public static bool InWorld { get; private set; }

    /// 这一帧有没有战局相机（在战局里；藏身处不算）
    public static bool HasRaid => main != IntPtr.Zero;

    // ───────────────────────── 哪台是战局相机 ─────────────────────────

    /// 每帧一次：记下这一帧的战局相机是哪两台（藏身处里一台都不认 → 照展示灯光画）
    public static void NewFrame()
    {
        main = optic = homeMain = homeOptic = IntPtr.Zero;
        InWorld = Singleton<GameWorld>.Instantiated;
        if (!InWorld || !CameraManager.Exist) return;
        var manager = CameraManager.Instance;
        var view = PointerOf(manager.Camera);
        var scope = manager.OpticCameraManager;
        var glass = scope == null ? IntPtr.Zero : PointerOf(scope.Camera);
        if (InHideout()) (homeMain, homeOptic) = (view, glass);
        else (main, optic) = (view, glass);
    }

    /// 这台相机画的是战局（主视角或瞄具）
    public static bool IsRaid(Camera cam) => IsOne(cam, main, optic);

    /// 这台相机画的是藏身处（主视角或瞄具）
    public static bool IsHome(Camera cam) => IsOne(cam, homeMain, homeOptic);

    static bool IsOne(Camera cam, IntPtr view, IntPtr glass)
    {
        var p = cam.Pointer;
        return (view != IntPtr.Zero && p == view) || (glass != IntPtr.Zero && p == glass);
    }

    /// 现在加载着的世界是不是藏身处：换了 GameWorld 当场重认，另外 1 秒认一次。
    /// ⚠️ 按地点名字认：装了 FIKA，藏身处的世界是 ClientLocalGameWorld（不是 HideoutGameWorld），只看类型会当成战局
    static bool InHideout()
    {
        var world = Singleton<GameWorld>.Instance;
        var p = world == null ? IntPtr.Zero : world.Pointer;
        if (p == worldPtr && Time.unscaledTime < nextWorldCheck) return hideout;
        worldPtr = p;
        var place = world == null ? null : world.LocationId;
        nextWorldCheck = string.IsNullOrEmpty(place) ? 0f : Time.unscaledTime + 1f;     // 名字还没写上：下一帧接着认
        hideout = world != null && ((place ?? "").IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0 || world.TryCast<HideoutGameWorld>() != null);
        return hideout;
    }

    static IntPtr PointerOf(Camera cam) => cam == null ? IntPtr.Zero : cam.Pointer;

    // ───────────────────────── 太阳的屏幕阴影 ─────────────────────────

    /// 太阳阴影的命令缓冲挂到天空系统的太阳上（有战局相机时才挂；换了灯就从旧的上摘下来）。每帧一次
    public static void HookSun(bool raid)
    {
        Light sun = null;
        if (raid && TODSkyProvider.IsAvailable)
        {
            var sky = TODSkyProvider.Instance;
            if (sky != null) sun = sky.LightObject;
        }
        var pointer = sun == null ? IntPtr.Zero : sun.Pointer;
        if (pointer == maskLightPtr) return;
        if (maskLight != null) maskLight.RemoveCommandBuffer(LightEvent.AfterScreenspaceMask, maskCb);
        maskLight = pointer == IntPtr.Zero ? null : sun;
        maskLightPtr = pointer;
        if (maskLight == null) return;
        if (maskCb == null)
        {
            maskCb = new CommandBuffer();
            maskCb.name = "AstralDivide GF2 sun shadow";
            currentActive = BuiltinRenderTextureType.CurrentActive;
        }
        maskLight.AddCommandBuffer(LightEvent.AfterScreenspaceMask, maskCb);
    }

    /// 每台相机画之前：先把标记清 0；战局相机把命令缓冲录成「当场拷进这台相机自己的图、设成全局、标记 1」，别的相机录成空的。
    /// 从没挂过太阳的话标记一直是 0，什么都不用做
    public static void RecordSun(Camera cam, bool raid)
    {
        if (maskCb == null) return;
        Shader.SetGlobalFloat(Id.SunMaskOn, 0f);
        maskCb.Clear();
        if (!raid || maskLightPtr == IntPtr.Zero) return;
        var rec = MaskFor(cam);
        maskCb.Blit(currentActive, rec.Target);
        maskCb.SetGlobalTexture(Id.SunMask, rec.Target);
        maskCb.SetGlobalFloat(Id.SunMaskOn, 1f);
    }

    /// 这台相机自己的一张屏幕大小的阴影图（大小变了就重建）。
    /// 打上 HideAndDontSave：只有插件这边引用着的贴图，游戏清内存时会被当成没人用的收掉
    static MaskRec MaskFor(Camera cam)
    {
        int w = Math.Max(cam.pixelWidth, 1), h = Math.Max(cam.pixelHeight, 1);
        if (masks.TryGetValue(cam.Pointer, out var rec) && rec.RT != null && rec.RT.width == w && rec.RT.height == h) return rec;
        if (rec != null && rec.RT != null) UnityEngine.Object.Destroy(rec.RT);
        if (!formatKnown)
        {
            maskFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8) ? RenderTextureFormat.R8 : RenderTextureFormat.ARGB32;
            formatKnown = true;
        }
        var rt = new RenderTexture(w, h, 0, maskFormat);
        rt.name = "AstralDivide GF2 sun shadow";
        rt.hideFlags = HideFlags.HideAndDontSave;
        return masks[cam.Pointer] = new MaskRec { Cam = cam, RT = rt, Target = rt };
    }

    /// 清掉已经销毁的相机（阴影图一起释放）
    public static void Cleanup()
    {
        List<IntPtr> dead = null;
        foreach (var kv in masks)
            if (kv.Value.Cam == null) (dead ??= new()).Add(kv.Key);
        if (dead == null) return;
        foreach (var key in dead)
        {
            Release(masks[key]);
            masks.Remove(key);
        }
    }

    /// 场上没有少前 2 的渲染器了：太阳上的命令缓冲摘掉、各相机的阴影图释放、标记清 0
    public static void Idle()
    {
        HookSun(false);
        foreach (var rec in masks.Values) Release(rec);
        masks.Clear();
        if (maskCb != null) Shader.SetGlobalFloat(Id.SunMaskOn, 0f);
    }

    static void Release(MaskRec rec)
    {
        if (rec.RT != null) UnityEngine.Object.Destroy(rec.RT);
    }
}
