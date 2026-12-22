using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace AstralDivide.Client;

/// 少前 2 渲染接游戏的光：战局相机打光前后各把相机目标拷一份（_GF2LightPre / _GF2LightPost），着色器两份相减 = 这一帧游戏的灯照到她每个像素的光
/// （打光前最后由 GF2Render 补画一遍白色不反光的她，_GF2PreWhite）。只在延迟渲染、HDR、这一帧要画她的战局相机上拷；别的相机 _GF2LightOn = 0，着色器照旧。
/// 着色器怎么用由 Mode（_GF2GameLight）定：0 不用 / 1 太阳照旧按少前 2 算、叠上别的灯（默认）/ 2 直接光全用游戏的 / 8～10 调试画面。
/// ⚠️ 打光后那份要排在打光后那几道的最前面：游戏的「环境光」（Custom Ambient，少前 2 自己算环境光，带上就加了两遍）和「环境高光」（只给第一人称的枪加）都不能进拷贝。
static class GF2Light
{
    /// 着色器用游戏的光的方式（见类注释，默认 1）
    internal static float Mode = 1f;

    const string BeforeName = "AstralDivide GF2 light before", AfterName = "AstralDivide GF2 light after";
    const float OrderEvery = 1f;                            // 每隔几秒查一次打光后那几道的先后

    static class Id
    {
        public static readonly int GameLight = Shader.PropertyToID("_GF2GameLight");
        public static readonly int LightOn = Shader.PropertyToID("_GF2LightOn");
        public static readonly int LightPre = Shader.PropertyToID("_GF2LightPre");
        public static readonly int LightPost = Shader.PropertyToID("_GF2LightPost");

        static Id() { }
    }

    /// 一台相机的两份命令缓冲（打光前 / 打光后）和两张拷贝
    sealed class Rec
    {
        public Camera Cam;
        public CommandBuffer Before, After;
        public RenderTexture Pre, Post;
        public float NextOrder;
    }

    static readonly Dictionary<IntPtr, Rec> recs = new();
    static RenderTargetIdentifier cameraTarget;
    static RenderTextureFormat format;
    static bool prepared;

    /// 每台相机画之前：设模式；这台相机要拷就重录两份命令缓冲（打光前先用 white 补画白色的她，再拷相机目标、设成全局）、_GF2LightOn = 1，不拷就清空、= 0
    internal static void Record(Camera cam, bool want, Action<CommandBuffer> white)
    {
        Shader.SetGlobalFloat(Id.GameLight, Mode);
        var on = want && Mode > 0.5f && cam.allowHDR;
        Shader.SetGlobalFloat(Id.LightOn, on ? 1f : 0f);
        recs.TryGetValue(cam.Pointer, out var rec);
        if (!on)
        {
            rec?.Before.Clear();
            rec?.After.Clear();
            return;
        }
        rec = Ensure(cam, rec);
        KeepOrder(rec);
        rec.Before.Clear();
        white(rec.Before);
        Copy(rec.Before, rec.Pre, Id.LightPre);
        rec.After.Clear();
        Copy(rec.After, rec.Post, Id.LightPost);
    }

    /// 每秒一次：打光后那几道排成「我们的拷贝 → 游戏的几道（先后不变）」；不对就把游戏的几道按原来的先后摘下挂到最后（Unity 只能往后挂）
    static void KeepOrder(Rec rec)
    {
        if (Time.unscaledTime < rec.NextOrder) return;
        rec.NextOrder = Time.unscaledTime + OrderEvery;
        var list = rec.Cam.GetCommandBuffers(CameraEvent.AfterLighting);
        int ours = -1;
        for (int i = 0; i < list.Length && ours < 0; i++)
            if (list[i].name == AfterName) ours = i;    // 按名字认：取出来的每次都是新包的壳，指针对不上
        if (ours <= 0) return;
        foreach (var c in list)
            if (c.name != AfterName) MoveLast(rec.Cam, c);
    }

    /// 摘下再挂回打光后的最后
    static void MoveLast(Camera cam, CommandBuffer cb)
    {
        cam.RemoveCommandBuffer(CameraEvent.AfterLighting, cb);
        cam.AddCommandBuffer(CameraEvent.AfterLighting, cb);
    }

    /// 把相机目标拷进 rt、设成全局，渲染目标换回相机目标
    static void Copy(CommandBuffer cb, RenderTexture rt, int id)
    {
        cb.Blit(cameraTarget, rt);
        cb.SetGlobalTexture(id, rt);
        cb.SetRenderTarget(cameraTarget);
    }

    /// 这台相机的记录：第一次建命令缓冲、挂到打光前后；屏幕大小变了重建两张拷贝
    static Rec Ensure(Camera cam, Rec rec)
    {
        Prepare();
        if (rec == null)
        {
            rec = new Rec { Cam = cam, Before = new CommandBuffer(), After = new CommandBuffer() };
            rec.Before.name = BeforeName;
            rec.After.name = AfterName;
            cam.AddCommandBuffer(CameraEvent.BeforeLighting, rec.Before);
            cam.AddCommandBuffer(CameraEvent.AfterLighting, rec.After);
            recs[cam.Pointer] = rec;
        }
        int w = Math.Max(cam.pixelWidth, 1), h = Math.Max(cam.pixelHeight, 1);
        if (rec.Pre == null || rec.Pre.width != w || rec.Pre.height != h)
        {
            FreeTextures(rec);
            rec.Pre = NewTexture(w, h, BeforeName);
            rec.Post = NewTexture(w, h, AfterName);
        }
        return rec;
    }

    /// 只准备一次：相机目标的标识、拷贝的格式（半精度浮点。⚠️ 别换回 11/11/10 浮点省显存：它尾数只有 6 / 6 / 5 位，
    /// 她身后有很亮的灯 / 霓虹时前后两张各自取整再相减，那几处的光变成 0，亮东西的形状会印到她身上）
    static void Prepare()
    {
        if (prepared) return;
        cameraTarget = BuiltinRenderTextureType.CameraTarget;
        format = RenderTextureFormat.ARGBHalf;
        prepared = true;
    }

    /// 打上 HideAndDontSave：只有插件这边引用着的贴图，游戏清内存时会被当成没人用的收掉（同 GF2Cameras）
    static RenderTexture NewTexture(int w, int h, string name)
    {
        var rt = new RenderTexture(w, h, 0, format);
        rt.name = name;
        rt.hideFlags = HideFlags.HideAndDontSave;
        return rt;
    }

    static void FreeTextures(Rec rec)
    {
        if (rec.Pre != null) UnityEngine.Object.Destroy(rec.Pre);
        if (rec.Post != null) UnityEngine.Object.Destroy(rec.Post);
        rec.Pre = rec.Post = null;
    }

    static void Release(Rec rec)
    {
        if (rec.Cam != null)
        {
            rec.Cam.RemoveCommandBuffer(CameraEvent.BeforeLighting, rec.Before);
            rec.Cam.RemoveCommandBuffer(CameraEvent.AfterLighting, rec.After);
        }
        rec.Before.Release();
        rec.After.Release();
        FreeTextures(rec);
    }

    /// 清掉已经销毁的相机（命令缓冲、拷贝一起释放）
    internal static void Cleanup()
    {
        List<IntPtr> dead = null;
        foreach (var kv in recs)
            if (kv.Value.Cam == null) (dead ??= new()).Add(kv.Key);
        if (dead == null) return;
        foreach (var key in dead)
        {
            Release(recs[key]);
            recs.Remove(key);
        }
    }

    /// 场上没有少前 2 的渲染器了：全部摘掉、释放，标记清 0
    internal static void Idle()
    {
        foreach (var rec in recs.Values) Release(rec);
        recs.Clear();
        if (prepared) Shader.SetGlobalFloat(Id.LightOn, 0f);
    }
}
