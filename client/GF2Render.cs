using System;
using System.Collections.Generic;
using System.IO;
using Comfort.Common;
using EFT;
using EFT.Visual;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Il2CppPart = Il2CppSystem.Collections.Generic.KeyValuePair<EFT.EBodyModelPart, EFT.ResourceKey>;

namespace AstralDivide.Client;

/// 少前 2 渲染（照 4.1.6 的 GF2Render 在 1.3 上重写）：衣服包里的着色器（GF2/Uber 等）自己只画主体那一遍，其余由插件每帧喂数据、在相机上挂命令缓冲补画：
/// 头骨矩阵、头发影子 → 脸重画 → 透过刘海看眼睛三遍特殊 Pass、补写 G-buffer、光照前先写深度；按相机设灯（战局：太阳 + 塔科夫的环境光；菜单：展示灯光）、切半透明件的队列。
/// 场上一个少前 2 的渲染器都不剩时全部摘掉、什么都不做。材质的 _GF2Special：1 = 头发，2 = 脸。
/// 少前 2 的枪和配件（GF2Gun 登记）也走这里补画：没有头骨、没有特殊 Pass，着色器是它自己那支。
static class GF2Render
{
    // 固定值，要调就改这里
    const float Reflection = 0f, Ambient = 2f, MainLight = 1f, AddLight = 1f;               // 环境反射 / 环境光 / 主光 / 附加光源
    const float IndoorShade = 0f, OutlineBias = 0.5f, AreaScale = 1f;                        // 室内阴影亮度 / 描边深度后推 / 屋内灯光
    const float MenuWhite = 0.05f, MenuAmbient = 1f, MenuAdd = 0.03f, MenuFollow = 1f;       // 菜单：白光 / 环境光倍数 / 塔科夫展示灯（只照 3%，不然少前 2 的色阶一下打满）/ 跟随场景光
    // 展示主光在相机坐标里的方向（右 / 上 / 前，指向光）、展示环境光（线性）：都取自少前 2 指挥中心
    const float LightRight = -0.173f, LightUp = 0.457f, LightForward = -0.873f;
    const float AmbientR = 0.030f, AmbientG = 0.045f, AmbientB = 0.056f;
    /// 云影 cookie 取哪个通道（同 Unity 内置取 a）、UV 偏多少（同内置平行光 cookie：太阳在图中心 = 0.5）
    internal static Vector4 CookieChannel = GF2Probe.V4(0f, 0f, 0f, 1f);
    internal static float CookieOffset = 0.5f;
    /// 菜单 / 藏身处里枪的影棚灯：拿在手里、背在身上时压到几成（SORA 定 0.5，和人的明暗合得上）；单独展示的枪是 1。见 GF2Gun.cginc
    const float GunInHand = 0.5f;
    const string BodyBone = "Base HumanPelvis";
    const int MenuTransQueue = 3500;        // 菜单相机画半透明件用的队列
    const int MaxHeadTries = 10;            // 头骨连着这么多次（1 秒一次）找不到就不找了
    const string HeadBone = "Base HumanHead";
    const string EftProbe = "_MyGlobalReflectionProbe";     // 塔科夫的天空反射图

    static readonly HashSet<string> Shaders = new() { "GF2/Uber", "GF2/UberTrans", "GF2/Eye", "GF2/EyeBlend" };
    static readonly string[] GBufferPasses = { "GBUFFER", "GBUFFER_OUTLINE" };
    static readonly string[] DepthPrePasses = { "GBUFFERPRE" };         // 战局相机：光照前的深度 + G-buffer
    static readonly string[] DepthOnlyPasses = { "DEPTHONLY" };         // 菜单相机：只写深度

    /// shader 变量的编号。第一次用到时才向游戏要（插件加载那一刻不碰引擎）
    static class Id
    {
        public static readonly int SpaceOn = Shader.PropertyToID("_GF2SpaceOn");
        public static readonly int HeadW2O = Shader.PropertyToID("_GF2HeadW2O");
        public static readonly int SunDir = Shader.PropertyToID("_GF2SunDir");
        public static readonly int SunColor = Shader.PropertyToID("_GF2SunColor");
        public static readonly int EftAmbient = Shader.PropertyToID("_GF2EftAmbient");
        public static readonly int SunFallback = Shader.PropertyToID("_GF2SunFallback");
        public static readonly int Tune = Shader.PropertyToID("_GF2Tune");
        public static readonly int TuneOn = Shader.PropertyToID("_GF2TuneOn");
        public static readonly int IndoorShade = Shader.PropertyToID("_GF2IndoorShade");
        public static readonly int OutlineBias = Shader.PropertyToID("GlobalCharOutlineZBias");
        public static readonly int AreaAlbedo = Shader.PropertyToID("_GF2AreaAlbedo");
        public static readonly int MenuOn = Shader.PropertyToID("_GF2MenuOn");
        public static readonly int MenuAmbient = Shader.PropertyToID("_GF2MenuAmbient");
        public static readonly int MenuAdd = Shader.PropertyToID("_GF2MenuAdd");
        public static readonly int MenuFollow = Shader.PropertyToID("_GF2MenuFollow");
        public static readonly int MenuLight = Shader.PropertyToID("_GF2MenuLight");      // 旧的表情贴片 shader（GF2/Matcap）在读
        public static readonly int PreWhite = Shader.PropertyToID("_GF2PreWhite");       // 打光前补画的那一遍写白色（游戏的光，见 GF2Light）
        public static readonly int SunRaw = Shader.PropertyToID("_GF2SunRaw");           // 太阳本来的颜色 × 强度（着色器估太阳在延迟光照里的那份）
        public static readonly int SunCookie = Shader.PropertyToID("_GF2SunCookie");     // 太阳的云影 cookie 和「世界 → cookie UV」两行、取哪个通道
        public static readonly int SunCookieU = Shader.PropertyToID("_GF2SunCookieU");
        public static readonly int SunCookieV = Shader.PropertyToID("_GF2SunCookieV");
        public static readonly int SunCookieCh = Shader.PropertyToID("_GF2SunCookieCh");
        public static readonly int SunCookieOn = Shader.PropertyToID("_GF2SunCookieOn");
        public static readonly int GunDim = Shader.PropertyToID("_GF2GunDim");           // 枪的影棚灯压到几成（GunInHand）
        public static readonly int GunMip = Shader.PropertyToID("_GF2GunMip");           // 枪的贴图往清楚那边补几级（MipFix）
        public static readonly int GunNoLine = Shader.PropertyToID("_GF2GunNoLine");     // 枪不画描边：主视角里（SORA 定），菜单照画

        static Id() { }
    }

    /// 要补画的一遍：材质、第几个子网格、第几个 Pass
    sealed class Draw
    {
        public Material Mat;
        public int Sub, Pass;
    }

    /// 头发 / 脸的三遍特殊 Pass（没有的是 -1）
    sealed class Special
    {
        public Material Mat;
        public int Sub, Kind, HairShadow, FaceShadow, HairTransE;
    }

    /// 一个用少前 2 shader 的渲染器。Skin = 衣服的蒙皮渲染器（同一个），枪和配件是 null
    sealed class Entry
    {
        public Renderer Renderer;
        public SkinnedMeshRenderer Skin;
        public GameObject Go;
        public Transform Head;
        public List<Special> Specials;
        public List<Draw> GBuffer, DepthPre, DepthOnly;
        public float NextHeadSearch, NextHeld;
        public int HeadTries;
        public bool Held;       // 枪在人身上（Held 函数，0.25 秒看一次）
    }

    /// 一台相机上挂的命令缓冲：不透明物体画完之后的 / G-buffer 写完时的（延迟渲染的相机才有）
    sealed class CamRec
    {
        public Camera Cam;
        public CommandBuffer After, Pre;
    }

    /// 一个半透明材质和它在包里的队列
    sealed class TransRec
    {
        public Material Mat;
        public int Queue;
    }

    static readonly List<Entry> entries = new();
    static readonly List<Entry> drawn = new();                      // 这台相机这次会画的（每台相机算一次，几处录制共用）
    static readonly float[] planes = new float[24];                 // 这台相机视锥的 6 个面（每面 a b c d，点在面里 = ax + by + cz + d ≥ 0）
    static float nextMine;                  // 下一次找「真人玩家身上的衣服」的时间（1 秒一次）
    static readonly Dictionary<IntPtr, CamRec> cams = new();
    static readonly Dictionary<IntPtr, TransRec> transQueues = new();
    static readonly HashSet<string> errors = new();
    static MaterialPropertyBlock block;
    static Il2CppStructArray<RenderTargetIdentifier> gbufferHdr, gbufferLdr;
    static RenderTargetIdentifier cameraTarget;
    static Vector4 tune, menuAmbient, sunDir, sunRaw;
    static Color menuColor, sunColor;
    /// 转成游戏那边的回调，一直存着（被回收了游戏会调到空地址；摘的时候也要用同一个）
    static Camera.CameraCallback onPreCull;
    static readonly Action<CommandBuffer> drawWhite = RecordWhite;     // 给 GF2Light 打光前补画白色用（存着，免得每帧新建）
    static int transState = -1;             // 半透明材质现在是哪一套：1 战局 / 0 菜单 / -1 要重设
    static int frame = -1;                  // 本帧帧号
    static bool hooked, announced, sunOn, eftAmbient;
    static bool gunHeld;                    // 这台相机里有没有拿在手里 / 背在身上的枪（CollectDrawn 算）

    // ───────────────────────── 启动 / 换装登记 ─────────────────────────

    public static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.SetSkin)),
                postfix: new HarmonyMethod(typeof(GF2Render), nameof(SetSkinPostfix)));
            Plugin.L.LogInfo("AstralDivide: hooked PlayerBody.SetSkin (GF2 render).");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not hook PlayerBody.SetSkin for the GF2 render, outfits keep the plain look: {e.GetBaseException().Message}");
        }
    }

    /// 换上一个部位：登记它里面用少前 2 shader 的渲染器，再把这一套的微调表套到材质上
    static void SetSkinPostfix(PlayerBody __instance, Il2CppPart part)
    {
        try
        {
            if (FikaLink.Headless || !__instance.BodySkins.TryGetValue(part.Key, out var lodded) || lodded == null) return;
            var mats = Register(lodded);
            if (mats.Count > 0) GF2Tune.OnSkin(Path.GetFileNameWithoutExtension(part.Value?.path ?? ""), mats);
        }
        catch (Exception e) { ErrorOnce("SetSkin", e); }
    }

    /// 登记一个部位里用少前 2 shader 的渲染器（同一个渲染器再登记就替换），返回这个部位的少前 2 材质（不重复）。
    /// 每个渲染器的材质表只取一次（每取一次游戏就复制一个数组）
    internal static List<Material> Register(LoddedSkin lodded)
    {
        var found = new List<Material>();
        var seen = new HashSet<IntPtr>();
        foreach (var r in lodded.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            var mats = Materials(r);
            var any = false;
            foreach (var m in mats)
            {
                if (!IsGF2(m)) continue;
                any = true;
                GF2Pack.Swap(m);
                if (seen.Add(m.Pointer)) found.Add(m);
            }
            if (any) AddEntry(r, r, mats);
        }
        if (entries.Count > 0) Hook();
        return found;
    }

    /// 登记枪 / 配件的一个渲染器（GF2Gun 从对象池那边交过来；同一个再登记就替换）
    internal static void RegisterGun(Renderer r, Material m)
    {
        AddEntry(r, null, new[] { m });
        Hook();
    }

    /// 着色器小包刚读完：已经登记的衣服材质也换成包里的，按新着色器重新登记（Pass 号以新着色器为准）
    static void SwapRegistered()
    {
        var renderers = new List<SkinnedMeshRenderer>();
        foreach (var e in entries)
            if (e.Skin != null) renderers.Add(e.Skin);
        foreach (var r in renderers)
        {
            var mats = Materials(r);
            foreach (var m in mats)
                if (IsGF2(m)) GF2Pack.Swap(m);
            AddEntry(r, r, mats);
        }
    }

    static Material[] Materials(Renderer r)
    {
        var shared = r.sharedMaterials;
        var mats = new Material[shared.Length];
        for (var i = 0; i < mats.Length; i++) mats[i] = shared[i];
        return mats;
    }

    static bool IsGF2(Material m)
    {
        if (m == null) return false;
        var shader = m.shader;
        return shader != null && Shaders.Contains(shader.name);
    }

    static void AddEntry(Renderer r, SkinnedMeshRenderer skin, Material[] mats)
    {
        entries.RemoveAll(e => e.Renderer == null || e.Renderer.Pointer == r.Pointer);
        entries.Add(new Entry
        {
            Renderer = r,
            Skin = skin,
            Go = r.gameObject,
            Head = skin == null ? null : FindBone(skin, HeadBone),
            Specials = CollectSpecials(mats),
            GBuffer = CollectPasses(mats, GBufferPasses, false, false),
            DepthPre = CollectPasses(mats, DepthPrePasses, true, false),
            DepthOnly = CollectPasses(mats, DepthOnlyPasses, true, true),
        });
        CollectTransQueues(mats);
    }

    static List<Special> CollectSpecials(Material[] mats)
    {
        var list = new List<Special>();
        for (var i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null || !m.HasProperty("_GF2Special")) continue;
            var kind = (int)MathF.Round(m.GetFloat("_GF2Special"));
            if (kind <= 0) continue;
            list.Add(new Special
            {
                Mat = m, Sub = i, Kind = kind,
                HairShadow = m.FindPass("HAIRSHADOW"), FaceShadow = m.FindPass("FACESHADOW"), HairTransE = m.FindPass("HAIRTRANSE"),
            });
        }
        return list;
    }

    /// 每个子网格的材质里有这几个名字的 Pass 就记下。
    /// skipMasked = 带模板遮罩的（刘海）不要：光照前的预写都这样；skipEyes = 眼睛也不要：菜单相机的纯深度预写这样
    static List<Draw> CollectPasses(Material[] mats, string[] names, bool skipMasked, bool skipEyes)
    {
        var list = new List<Draw>();
        for (var i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null || (skipMasked && StencilMasked(m)) || (skipEyes && IsEye(m))) continue;
            foreach (var name in names)
            {
                var pass = m.FindPass(name);
                if (pass >= 0) list.Add(new Draw { Mat = m, Sub = i, Pass = pass });
            }
        }
        return list;
    }

    /// 前向那一遍带模板比较的材质（刘海：「不等于眼睛的值」才画）在被挡的像素上实际不画，它的深度预写会把下面先画的眼睛、睫毛挡掉，所以不预写。
    /// 8（Always）和 0（Disabled）都是「总通过」，不算遮罩（维克托的脸材质填的是 8）
    static bool StencilMasked(Material m)
    {
        if (!m.HasProperty("_StencilComp")) return false;
        var comp = m.GetFloat("_StencilComp");
        return comp != 0f && comp != (float)CompareFunction.Always;
    }

    /// 菜单相机的纯深度预写不画眼睛：这些相机画进带透明通道的贴图再叠到界面上，虹膜预写会让眼白过不了深度测试、
    /// 写不进透明通道，界面就把眼睛那块当成透明（斜着看眼睛消失）。战局相机画到屏幕上，照写
    static bool IsEye(Material m)
    {
        var shader = m.shader;
        return shader != null && shader.name == "GF2/Eye";
    }

    // ───────────────────────── 半透明件的队列 ─────────────────────────

    /// 记下半透明材质（GF2/UberTrans）在包里的队列，每个材质第一次见到时记。
    /// 它已经是 3500 的话（可能是我们切过之后才复制出来的实例），按同名材质记下的算；都没有就是 3500
    static void CollectTransQueues(Material[] mats)
    {
        foreach (var m in mats)
        {
            if (m == null || transQueues.ContainsKey(m.Pointer)) continue;
            var shader = m.shader;
            if (shader == null || shader.name != "GF2/UberTrans") continue;
            var queue = m.renderQueue;
            if (queue == MenuTransQueue) queue = QueueOfSameName(m, queue);
            transQueues[m.Pointer] = new TransRec { Mat = m, Queue = queue };
            transState = -1;
        }
    }

    static int QueueOfSameName(Material m, int fallback)
    {
        var name = BaseName(m);
        foreach (var rec in transQueues.Values)
            if (rec.Mat != null && BaseName(rec.Mat) == name) return rec.Queue;
        return fallback;
    }

    /// 材质名去掉实例后缀（微调表也按它认材质）
    internal static string BaseName(Material m) => m.name.Replace(" (Instance)", "");

    /// 这台相机画之前把半透明件切到它该用的队列：战局相机用包里的（2450 上下，战局里要吃阴影），其它相机用 3500（不然头纱在空背景前发紫）
    static void SwitchTransQueues(bool raid)
    {
        var state = raid ? 1 : 0;
        if (state == transState) return;
        transState = state;
        foreach (var rec in transQueues.Values)
            if (rec.Mat != null) rec.Mat.renderQueue = raid ? rec.Queue : MenuTransQueue;
    }

    // ───────────────────────── 挂上 / 歇下 ─────────────────────────

    /// 有少前 2 的渲染器了：让游戏每台相机画之前叫我们一声
    static void Hook()
    {
        if (hooked) return;
        Prepare();
        onPreCull ??= DelegateSupport.ConvertDelegate<Camera.CameraCallback>(new Action<Camera>(OnPreCull));
        Camera.onPreCull = Camera.onPreCull + onPreCull;
        hooked = true;
        if (!announced) Plugin.L.LogInfo("AstralDivide: GF2 render is on (an outfit with GF2 shaders is in the scene).");
        announced = true;
    }

    /// 只用准备一次的东西：属性块、G-buffer 的绑法、不变的数值
    static void Prepare()
    {
        if (block != null) return;
        block = new MaterialPropertyBlock();
        // G-buffer 的绑法照塔科夫自己往里画东西时的（延迟贴花、水面）：HDR 时第四张是相机目标，深度用相机目标的
        gbufferHdr = Targets(BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2, BuiltinRenderTextureType.CameraTarget);
        gbufferLdr = Targets(BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2, BuiltinRenderTextureType.GBuffer3);
        cameraTarget = BuiltinRenderTextureType.CameraTarget;
        tune = new Vector4(Reflection, Ambient, MainLight, AddLight);
        menuAmbient = new Vector4(AmbientR * MenuAmbient, AmbientG * MenuAmbient, AmbientB * MenuAmbient, 1f);
        var white = ToGamma(MenuWhite);         // 白光 × 强度，转 gamma（shader 再转回线性）
        menuColor = new Color(white, white, white, 1f);
    }

    static Il2CppStructArray<RenderTargetIdentifier> Targets(params BuiltinRenderTextureType[] types)
    {
        var targets = new Il2CppStructArray<RenderTargetIdentifier>(types.Length);
        for (var i = 0; i < types.Length; i++) targets[i] = types[i];
        return targets;
    }

    /// 场上一个少前 2 的渲染器都不剩了（换下了衣服、人物被销毁）：相机上的命令缓冲、太阳上的阴影拷贝摘掉、释放，每帧的钩子也摘掉。
    /// 下次登记到渲染器时重新挂，命令缓冲按相机重新建
    static void Idle()
    {
        foreach (var rec in cams.Values) Release(rec);
        cams.Clear();
        GF2Cameras.Idle();
        GF2Light.Idle();
        GF2Probe.Clear();
        Camera.onPreCull = Camera.onPreCull - onPreCull;
        hooked = false;
        frame = -1;
    }

    static void Release(CamRec rec)
    {
        if (rec.Cam != null)
        {
            rec.Cam.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, rec.After);
            if (rec.Pre != null) rec.Cam.RemoveCommandBuffer(CameraEvent.AfterGBuffer, rec.Pre);
        }
        rec.After.Release();
        rec.Pre?.Release();
    }

    // ───────────────────────── 每帧 ─────────────────────────

    /// 每台相机画之前：本帧第一次先更新头骨矩阵、主光、环境光和全局数值；再按这台相机设灯（战局 / 展示）、太阳阴影，把它的命令缓冲重新录一遍
    static void OnPreCull(Camera cam)
    {
        try
        {
            if (cam.cameraType != CameraType.Game) return;
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                if (!NewFrame()) return;            // 场上没有少前 2 的渲染器了：整个歇下
            }
            if (entries.Count == 0) return;
            var raid = GF2Cameras.IsRaid(cam);
            SwitchTransQueues(raid);
            GF2Cameras.RecordSun(cam, raid);
            Shader.SetGlobalFloat(Id.MenuOn, raid ? 0f : 1f);
            Shader.SetGlobalFloat(Id.PreWhite, 0f);
            CollectDrawn(cam);
            var home = GF2Cameras.IsHome(cam);
            Shader.SetGlobalFloat(Id.GunDim, gunHeld || home ? GunInHand : 1f);
            Shader.SetGlobalFloat(Id.GunMip, raid || home ? MipFix(cam) : 0f);
            Shader.SetGlobalFloat(Id.GunNoLine, raid || home ? 1f : 0f);
            var deferred = cam.actualRenderingPath == RenderingPath.DeferredShading;
            GF2Light.Record(cam, raid && deferred && drawn.Count > 0, drawWhite);
            if (drawn.Count == 0 && !cams.ContainsKey(cam.Pointer)) return;     // 这台相机不画她，也没挂过东西
            var dir = raid ? RaidLight() : DisplayLight(cam);
            var color = raid ? sunColor : menuColor;
            var rec = RecFor(cam);
            rec.After.Clear();
            RecordSpecials(rec.After, dir, color);
            if (deferred) RecordGBuffer(rec.After, cam, raid);
            RecordPre(rec, cam, deferred, raid);
        }
        catch (Exception e) { ErrorOnce("the per-camera update", e); }
    }

    /// 本帧第一台相机：清掉已经销毁的渲染器（一个都不剩就整个歇下，返回 false）；有战局相机时更新主光、环境光开关；
    /// 更新头骨矩阵、真人玩家衣服的包围盒、全局数值；每 300 帧清一次已经销毁的相机 / 材质
    static bool NewFrame()
    {
        entries.RemoveAll(e => e.Renderer == null);
        if (entries.Count == 0)
        {
            Idle();
            return false;
        }
        if (GF2Pack.Poll()) SwapRegistered();
        GF2Cameras.NewFrame();
        var raid = GF2Cameras.HasRaid;
        if (raid) UpdateSun();
        else GF2Probe.Clear();
        GF2Cameras.HookSun(raid);
        eftAmbient = raid && EftAmbientLive();
        foreach (var e in entries) UpdateEntry(e);
        BoundHumans();
        ApplyTuning();
        if (Time.frameCount % 300 == 0) Prune();
        return true;
    }

    /// 一个渲染器每帧的属性块：头骨的「世界 → 本地」矩阵（脸上的阴影、鼻梁高光、描边颜色都在「头的坐标」里算，我们网格的根骨是骨盆）。
    /// 头骨没找到（换装那一刻骨可能还没接上），或者原来那根销毁了：1 秒找一次，连着 10 次找不到就不找了（第一人称那副手的骨架里没有头）
    static void UpdateEntry(Entry e)
    {
        if (e.Skin == null) return;         // 枪没有头骨
        if (e.Head == null)
        {
            if (e.HeadTries >= MaxHeadTries || Time.unscaledTime < e.NextHeadSearch) return;
            e.NextHeadSearch = Time.unscaledTime + 1f;
            e.Head = FindHead(e.Skin);
            e.HeadTries = e.Head == null ? e.HeadTries + 1 : 0;
            if (e.Head == null) return;
        }
        e.Renderer.GetPropertyBlock(block);
        block.SetFloat(Id.SpaceOn, 1f);
        block.SetMatrix(Id.HeadW2O, e.Head.worldToLocalMatrix);
        e.Renderer.SetPropertyBlock(block);
    }

    /// 真人玩家（自己 + FIKA 联机的队友）身上的衣服改成每帧按姿势算包围盒（包里的是站姿的，蹲下膝盖伸出去，低头时游戏会把整条腿剔掉）；AI 不管，1 秒看一次。
    /// ⚠️ FIKA 客机上看到的 AI，IsAI 是 false，所以另外看是不是玩家的档案
    static void BoundHumans()
    {
        if (Time.unscaledTime < nextMine || !Singleton<GameWorld>.Instantiated) return;
        nextMine = Time.unscaledTime + 1f;
        var world = Singleton<GameWorld>.Instance;
        Bound(world.MainPlayer);
        var alive = world.AllAlivePlayersList;
        for (var i = 0; alive != null && i < alive.Count; i++)
        {
            var p = alive[i];
            if (p != null && !p.IsYourPlayer && !p.IsAI && Human(p.Profile?.Info)) Bound(p);
        }
    }

    /// 玩家的档案（同 FIKA 的认法）：PMC 有注册时间，Scav 带着主角色的名字。装成玩家 Scav 的 AI 也带名字、会被认成真人 —— 它们不穿我们的衣服，认错了也没事
    static bool Human(ProfileInfo info) => info != null && (info.RegistrationDate > 0 || !string.IsNullOrEmpty(info.MainProfileNickname));

    static void Bound(Player player)
    {
        if (player == null || player.PlayerBody == null) return;
        var body = player.PlayerBody.transform;
        foreach (var e in entries)
            if (e.Skin != null && !e.Skin.updateWhenOffscreen && e.Skin.transform.IsChildOf(body)) e.Skin.updateWhenOffscreen = true;
    }

    /// 头骨：先在渲染器自己的骨里找；手部这类网格的骨里没有头，就从根骨往上一层层找，找到含头骨的那层为止（同一个角色的骨架，最多 6 层）
    static Transform FindHead(SkinnedMeshRenderer r)
    {
        var head = FindBone(r, HeadBone);
        var t = r.rootBone;
        for (var depth = 0; head == null && t != null && depth < 6; depth++, t = t.parent)
            head = FindChild(t, HeadBone);
        return head;
    }

    static Transform FindBone(SkinnedMeshRenderer r, string name)
    {
        var bones = r.bones;
        if (bones == null) return null;
        foreach (var bone in bones)
            if (bone != null && bone.name == name) return bone;
        return null;
    }

    /// 先自己、再一个个孩子往下找（同 4.1 的顺序）
    static Transform FindChild(Transform node, string name)
    {
        if (node.name == name) return node;
        for (var i = 0; i < node.childCount; i++)
        {
            var hit = FindChild(node.GetChild(i), name);
            if (hit != null) return hit;
        }
        return null;
    }

    /// 战局里的主光：天空系统的太阳（同 GF2Cameras.HookSun）；没有或没开才让 GF2Probe 去找场景里的灯、用最亮的平行光（藏身处不走这里，见 GF2Cameras）。
    /// 颜色只留亮度、换成白光（同主菜单）：1.3.5 新天空的太阳偏黄，少前 2 背光面也留六七成太阳色，会把整个人染黄
    /// ⚠️ 别用 RenderSettings.sun：EFT 1.3.5 上它是 interop 补出来的、一调就抛，战局里每帧把这一帧的更新打断
    static void UpdateSun()
    {
        var sun = SkySun();
        if (sun == null)
        {
            GF2Probe.Rescan();
            sun = GF2Probe.Brightest;
        }
        if (sun == null || !sun.isActiveAndEnabled)
        {
            sunDir = GF2Probe.V4(0f, 1f, 0f, 0f);
            sunColor = default;
            sunRaw = default;
            sunOn = false;
            Shader.SetGlobalFloat(Id.SunCookieOn, 0f);
            return;
        }
        UpdateCookie(sun);
        var forward = sun.transform.forward;
        sunDir = GF2Probe.V4(-forward.x, -forward.y, -forward.z, 0f);
        var c = sun.color;
        var intensity = sun.intensity;
        sunRaw = GF2Probe.V4(c.r * intensity, c.g * intensity, c.b * intensity, 1f);
        var white = ToGamma(Luminance(c.r * intensity, c.g * intensity, c.b * intensity));
        sunColor.r = sunColor.g = sunColor.b = white;
        sunColor.a = c.a * intensity;
        sunOn = white > 0.001f;
    }

    /// 天空系统的太阳：在而且开着才返回，不然 null
    static Light SkySun()
    {
        if (!TODSkyProvider.IsAvailable) return null;
        var sky = TODSkyProvider.Instance;
        var sun = sky == null ? null : sky.LightObject;
        return sun != null && sun.isActiveAndEnabled ? sun : null;
    }

    /// 太阳的云影（1.3.5 的太阳挂着 cookie「Cloud Shadows」，游戏的延迟光照乘它）给 shader：cookie、「世界 → cookie UV」两行
    /// （同 Unity 内置的平行光 cookie：光的本地 xy ÷ cookieSize + 0.5；灯不吃缩放，天空那盏太阳的缩放是 1000）、取哪个通道。没有 cookie 就关掉
    static void UpdateCookie(Light sun)
    {
        var cookie = sun.cookie;
        if (cookie == null || sun.type != LightType.Directional)
        {
            Shader.SetGlobalFloat(Id.SunCookieOn, 0f);
            return;
        }
        var t = sun.transform;
        Vector3 right = t.right, up = t.up, p = t.position;
        var inv = 1f / Math.Max(sun.cookieSize, 0.001f);
        Shader.SetGlobalTexture(Id.SunCookie, cookie);
        Shader.SetGlobalVector(Id.SunCookieU, GF2Probe.V4(right.x * inv, right.y * inv, right.z * inv, CookieOffset - (right.x * p.x + right.y * p.y + right.z * p.z) * inv));
        Shader.SetGlobalVector(Id.SunCookieV, GF2Probe.V4(up.x * inv, up.y * inv, up.z * inv, CookieOffset - (up.x * p.x + up.y * p.y + up.z * p.z) * inv));
        Shader.SetGlobalVector(Id.SunCookieCh, CookieChannel);
        Shader.SetGlobalFloat(Id.SunCookieOn, 1f);
    }

    /// gamma 颜色的亮度：转线性后按 Rec.709 加权，返回线性值（shader 按线性算光，白光转回 gamma 后亮度和原来的太阳一样）
    static float Luminance(float r, float g, float b) => 0.2126f * ToLinear(r) + 0.7152f * ToLinear(g) + 0.0722f * ToLinear(b);

    /// 塔科夫的环境光在不在：天空反射图在就在（1.3.5 起球谐由新渲染库写，AmbientLight.SetSH 没人调，不能靠挂它判断）
    static bool EftAmbientLive() => Shader.GetGlobalTexture(EftProbe) != null;

    /// 全局数值 → shader（每帧一次）
    static void ApplyTuning()
    {
        Shader.SetGlobalFloat(Id.TuneOn, 1f);
        Shader.SetGlobalVector(Id.Tune, tune);
        Shader.SetGlobalFloat(Id.IndoorShade, IndoorShade);
        Shader.SetGlobalFloat(Id.OutlineBias, OutlineBias);
        Shader.SetGlobalFloat(Id.MenuAdd, MenuAdd);
        Shader.SetGlobalFloat(Id.MenuFollow, MenuFollow);
        Shader.SetGlobalFloat(Id.MenuLight, GF2Cameras.InWorld ? 0f : 1f);
    }

    /// 相机、半透明材质已经销毁的，从表里清掉（命令缓冲、阴影图一起释放）
    static void Prune()
    {
        List<IntPtr> dead = null;
        foreach (var kv in cams)
            if (kv.Value.Cam == null) (dead ??= new()).Add(kv.Key);
        if (dead != null)
            foreach (var key in dead)
            {
                Release(cams[key]);
                cams.Remove(key);
            }
        dead = null;
        foreach (var kv in transQueues)
            if (kv.Value.Mat == null) (dead ??= new()).Add(kv.Key);
        if (dead != null)
            foreach (var key in dead) transQueues.Remove(key);
        GF2Cameras.Cleanup();
        GF2Light.Cleanup();
    }

    // ───────────────────────── 每台相机 ─────────────────────────

    /// 战局相机画她时的灯，立刻设成全局（她的主体那一遍在命令缓冲之前就画了）：主光 = 太阳，Unity 没给主光时 shader 用它兜底（太阳挂着云影 cookie，Unity 前向常不把它当她的主光）；
    /// 环境光 = 塔科夫的（它在更新时）。返回主光方向（指向光）
    static Vector4 RaidLight()
    {
        Shader.SetGlobalFloat(Id.EftAmbient, eftAmbient ? 1f : 0f);
        Shader.SetGlobalFloat(Id.SunFallback, sunOn ? 1f : 0f);
        Shader.SetGlobalVector(Id.SunDir, sunDir);
        Shader.SetGlobalColor(Id.SunColor, sunColor);
        Shader.SetGlobalVector(Id.SunRaw, sunRaw);
        return sunDir;
    }

    /// 菜单相机画她时的灯，立刻设成全局：主光 = 白光，方向跟着相机（左前上方）；环境光 = 少前 2 指挥中心的。
    /// 不用塔科夫的环境光（它的室内压暗图是战局主视角相机的，背包预览拿去读会读到主视角画面里的东西）、不用主光兜底。
    /// 返回主光方向（指向光）
    static Vector4 DisplayLight(Camera cam)
    {
        var t = cam.transform;
        Vector3 right = t.right, up = t.up, forward = t.forward;
        var x = right.x * LightRight + up.x * LightUp + forward.x * LightForward;
        var y = right.y * LightRight + up.y * LightUp + forward.y * LightForward;
        var z = right.z * LightRight + up.z * LightUp + forward.z * LightForward;
        var length = MathF.Sqrt(x * x + y * y + z * z);
        var dir = GF2Probe.V4(x / length, y / length, z / length, 0f);
        Shader.SetGlobalFloat(Id.EftAmbient, 0f);
        Shader.SetGlobalFloat(Id.SunFallback, 0f);
        Shader.SetGlobalVector(Id.SunDir, dir);
        Shader.SetGlobalColor(Id.SunColor, menuColor);
        Shader.SetGlobalVector(Id.MenuAmbient, menuAmbient);
        return dir;
    }

    /// 这台相机会画的：启用、激活、没被游戏强制不渲染（结局动画藏自己的身体）、不是只投影（第一人称时自己的头就是只投影）、在相机的层里、包围盒在视野里
    /// （游戏不画的我们也不补画，不然只剩白 / 透明的壳）。枪还要上一帧真的画出来过：太远时 LODGroup 整把不画，它自己的开关看不出来。
    /// 顺带认有没有在人身上的枪（刚出现、还没画过的那一帧也算，不然会亮一下）
    static void CollectDrawn(Camera cam)
    {
        drawn.Clear();
        gunHeld = false;
        var mask = cam.cullingMask;
        Frustum(cam);
        foreach (var e in entries)
        {
            var r = e.Renderer;
            if (r == null || !r.enabled || !e.Go.activeInHierarchy || r.forceRenderingOff || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly
                || (mask & (1 << e.Go.layer)) == 0 || !InView(r.bounds)) continue;
            if (e.Skin == null) gunHeld = gunHeld || Held(e);
            if (e.Skin != null || r.isVisible) drawn.Add(e);
        }
    }

    /// 主视角开着 DLSS / FSR 时先画小图再放大（相机比屏幕窄），显卡照小图挑贴图会偏糊：补到照屏幕大小挑（质量档 -0.58 级）；没开就是 0
    static float MipFix(Camera cam) => Math.Clamp(MathF.Log2(cam.pixelWidth / (float)Math.Max(Screen.width, 1)), -2f, 0f);

    /// 枪是不是在人身上（拿着、背着、插在枪套里）：往上一层层找有没有人的骨盆，最多 40 层，0.25 秒看一次
    static bool Held(Entry e)
    {
        if (Time.unscaledTime < e.NextHeld) return e.Held;
        e.NextHeld = Time.unscaledTime + 0.25f;
        e.Held = false;
        var t = e.Go.transform.parent;
        for (var i = 0; i < 40 && t != null && !e.Held; i++, t = t.parent) e.Held = t.name == BodyBone;
        return e.Held;
    }

    /// 这台相机视锥的 6 个面：「投影 × 视图」矩阵第 4 行加 / 减前三行（和 Unity 剔除用的同一个矩阵；1.3.5 上 cullingMatrix 被裁了）
    static void Frustum(Camera cam)
    {
        var m = cam.projectionMatrix * cam.worldToCameraMatrix;
        SetPlane(0, m.m30 + m.m00, m.m31 + m.m01, m.m32 + m.m02, m.m33 + m.m03);
        SetPlane(1, m.m30 - m.m00, m.m31 - m.m01, m.m32 - m.m02, m.m33 - m.m03);
        SetPlane(2, m.m30 + m.m10, m.m31 + m.m11, m.m32 + m.m12, m.m33 + m.m13);
        SetPlane(3, m.m30 - m.m10, m.m31 - m.m11, m.m32 - m.m12, m.m33 - m.m13);
        SetPlane(4, m.m30 + m.m20, m.m31 + m.m21, m.m32 + m.m22, m.m33 + m.m23);
        SetPlane(5, m.m30 - m.m20, m.m31 - m.m21, m.m32 - m.m22, m.m33 - m.m23);
    }

    /// 记下第 i 个面（a b c d）
    static void SetPlane(int i, float a, float b, float c, float d)
    {
        planes[i * 4] = a;
        planes[i * 4 + 1] = b;
        planes[i * 4 + 2] = c;
        planes[i * 4 + 3] = d;
    }

    /// 包围盒在不在视野里：有一个面让它最靠里的那个角都在外面 = 整个在视野外
    static bool InView(Bounds b)
    {
        Vector3 c = b.center, s = b.size;
        for (var i = 0; i < 24; i += 4)
        {
            float a = planes[i], bb = planes[i + 1], cc = planes[i + 2];
            var reach = 0.5f * (MathF.Abs(a) * s.x + MathF.Abs(bb) * s.y + MathF.Abs(cc) * s.z);
            if (a * c.x + bb * c.y + cc * c.z + planes[i + 3] + reach < 0f) return false;
        }
        return true;
    }

    static CamRec RecFor(Camera cam)
    {
        if (cams.TryGetValue(cam.Pointer, out var rec)) return rec;
        rec = new CamRec { Cam = cam, After = new CommandBuffer() };
        rec.After.name = "AstralDivide GF2";
        cam.AddCommandBuffer(CameraEvent.AfterForwardOpaque, rec.After);
        return cams[cam.Pointer] = rec;
    }

    /// 原版顺序：所有头发的头发影子 → 所有脸的脸重画 → 所有头发的透过刘海看眼睛（主光 = 这台相机的那盏）
    static void RecordSpecials(CommandBuffer cb, Vector4 dir, Color color)
    {
        cb.SetGlobalVector(Id.SunDir, dir);
        cb.SetGlobalColor(Id.SunColor, color);
        for (var step = 0; step < 3; step++)
            foreach (var e in drawn)
                foreach (var s in e.Specials)
                {
                    var pass = step == 0 && s.Kind == 1 ? s.HairShadow
                        : step == 1 && s.Kind == 2 ? s.FaceShadow
                        : step == 2 && s.Kind == 1 ? s.HairTransE : -1;
                    if (pass >= 0) cb.DrawRenderer(e.Renderer, s.Mat, s.Sub, pass);
                }
    }

    /// 补写 G-buffer（接在特殊那三遍后面；她走前向、不在 G-buffer 里，屏幕空间反射、去抖动会把她身后的东西算到她身上）：照塔科夫的绑法绑好 G-buffer，
    /// 画每个渲染器的 G-buffer Pass，画完换回相机目标（同一时刻后面别人的命令缓冲照常往相机目标上画）。漫反射色的倍数：战局相机 = 屋内灯光强度（塔科夫的面光源 / 灯管照她），别的相机 0
    static void RecordGBuffer(CommandBuffer cb, Camera cam, bool raid)
    {
        cb.SetGlobalFloat(Id.PreWhite, 0f);         // 这一遍照旧写她的颜色（游戏的面光源 / 灯管照着它给她加光）
        cb.SetGlobalFloat(Id.AreaAlbedo, raid ? AreaScale : 0f);
        cb.SetRenderTarget(cam.allowHDR ? gbufferHdr : gbufferLdr, cameraTarget);
        foreach (var e in drawn)
            foreach (var d in e.GBuffer) cb.DrawRenderer(e.Renderer, d.Mat, d.Sub, d.Pass);
        cb.SetRenderTarget(cameraTarget);
    }

    /// 游戏的光（GF2Light）：打光前最后把她按 G-buffer 那一遍再画一次白色不反光的（_GF2PreWhite 1），画完设回 0、换回相机目标。
    /// ⚠️ 不能只靠光照前那一遍：Unity 在 G-buffer 写完后把前向物体画进深度那一步会把她的漫反射涂成 0
    static void RecordWhite(CommandBuffer cb)
    {
        cb.SetGlobalFloat(Id.PreWhite, 1f);
        cb.SetRenderTarget(gbufferHdr, cameraTarget);
        foreach (var e in drawn)
            foreach (var d in e.GBuffer) cb.DrawRenderer(e.Renderer, d.Mat, d.Sub, d.Pass);
        cb.SetGlobalFloat(Id.PreWhite, 0f);
        cb.SetRenderTarget(cameraTarget);
    }

    /// 光照前先把她写进去：延迟渲染的相机写完 G-buffer 那一刻（描边壳、刘海不画）。
    /// 战局相机：按塔科夫的绑法画「深度 + 法线 + 漫反射色」那一遍，之后按深度算的室内压暗、太阳屏幕阴影、雾，和按法线算的门窗漏光就都按她自己算。
    /// 菜单相机：只写深度那一遍（身后的背包 / 枪套才会被挡住；一个颜色目标都不碰，也不用换渲染目标）—— ⚠️ 预览相机画的贴图很大（可达 6144×3456），
    /// 在上面一遍遍写 G-buffer 会掉帧。前向渲染的相机用不上，不挂；中途从延迟换成前向的，清空留着
    static void RecordPre(CamRec rec, Camera cam, bool deferred, bool raid)
    {
        if (rec.Pre == null)
        {
            if (!deferred) return;
            rec.Pre = new CommandBuffer();
            rec.Pre.name = "AstralDivide GF2 depth prewrite";
            cam.AddCommandBuffer(CameraEvent.AfterGBuffer, rec.Pre);
        }
        rec.Pre.Clear();
        if (!deferred) return;
        if (raid)
        {
            rec.Pre.SetGlobalFloat(Id.AreaAlbedo, AreaScale);       // 被半透明件挡住的地方，灯照的是这一遍写的漫反射色
            rec.Pre.SetRenderTarget(cam.allowHDR ? gbufferHdr : gbufferLdr, cameraTarget);
        }
        foreach (var e in drawn)
            foreach (var d in raid ? e.DepthPre : e.DepthOnly) rec.Pre.DrawRenderer(e.Renderer, d.Mat, d.Sub, d.Pass);
    }

    // ───────────────────────── 工具 ─────────────────────────

    /// shader 里「转线性」的反函数（大于 1 也走同一条曲线）
    static float ToGamma(float v) => v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;

    /// shader 里的「转线性」（GF2_ToLinear，大于 1 也走同一条曲线）
    static float ToLinear(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);

    /// 同一处的错只报一次（每帧都会走到，不能刷屏）
    static void ErrorOnce(string where, Exception e)
    {
        if (errors.Add(where)) Plugin.L.LogError($"AstralDivide: GF2 render failed in {where} (reported once): {e}");
    }
}
