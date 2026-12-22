using System;
using System.Collections.Generic;
using System.IO;
using EFT;
using EFT.HealthSystem;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using Il2CppPart = Il2CppSystem.Collections.Generic.KeyValuePair<EFT.EBodyModelPart, EFT.ResourceKey>;

namespace AstralDivide.Client;

/// 我们的头一穿上就会眨眼、人死了闭眼（照 4.1.6 的 BlinkPatch / MmdBlink；游戏本体只有灯塔商人会眨眼）：头部包里带着 MMD 表情键，这里自己驱动。
/// 一张名单（一个身体一张脸）由一个常驻脚本每帧过一遍（不给每个头挂脚本：少往游戏里注入组件，头销毁了也不会留下没人管的脚本）；进了战局每张脸再带一套伤情表情（RaidFace）。
/// 不进名单的：原版的头（每刷一个 bot 都会换一次头，按包名先筛掉）、头像卡片的身体（会拍到半闭眼的卡片）、头上找不到眨眼表情键的。
static class BlinkPatch
{
    /// 身体 → 它头上的那张脸
    static readonly Dictionary<nint, MmdBlink> faces = new();
    static readonly List<nint> gone = new();
    static readonly HashSet<string> told = new();
    static bool attached;

    public static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.SetSkin)),
                postfix: new HarmonyMethod(typeof(BlinkPatch), nameof(SetSkinPostfix)));
            harmony.Patch(AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.Dispose)),
                postfix: new HarmonyMethod(typeof(BlinkPatch), nameof(DisposePostfix)));
            Plugin.L.LogInfo("AstralDivide: hooked PlayerBody.SetSkin and Dispose (blink).");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not hook PlayerBody for blinking, heads will not blink: {e.GetBaseException().Message}");
            return;
        }
        Attach();
    }

    /// 挂每帧的驱动（插件加载时调一次）
    static void Attach()
    {
        if (attached) return;
        attached = true;
        try
        {
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<FaceTicker>()) ClassInjector.RegisterTypeInIl2Cpp<FaceTicker>();
            var go = new GameObject();
            go.name = "AstralDivide faces";
            go.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<FaceTicker>();
        }
        catch (Exception e)
        {
            Plugin.L.LogError("AstralDivide: could not attach the face ticker, heads will not blink: " + e.GetBaseException().Message);
        }
    }

    /// 换头：这个身体上一张脸先摘掉；新头是我们的、带眨眼的表情键，就记进名单
    static void SetSkinPostfix(PlayerBody __instance, Il2CppPart part)
    {
        try
        {
            if (part.Key != EBodyModelPart.Head || FikaLink.Headless) return;
            Drop(__instance.Pointer);
            string key = Path.GetFileNameWithoutExtension(part.Value?.path ?? "");
            if (!BoneGraft.Ours(key) || IconBodies.Is(__instance)) return;
            if (!__instance.BodySkins.TryGetValue(part.Key, out var lodded) || lodded == null) return;
            string model = ModelOf(key), lidKey = MmdBlink.BlinkShape(model);
            var lid = new FaceMorphs(lodded, new[] { lidKey });
            var menu = MenuFace(lodded, model);
            var rest = RestEyes(model);
            if (lid.Has(0)) faces[__instance.Pointer] = new MmdBlink(lodded, lid, lidKey, menu.face, menu.keys, rest.keys, rest.values);
            Tell(model, lid.Has(0), menu.face, rest.keys != null);
        }
        catch (Exception e) { Once.Error("AstralDivide: setting up blinking for a head failed: " + e, "blink setup"); }
    }

    /// 这套的少前 2 待机脸平时闭着眼：眼睛那几路的键和值（战局里也一直按着）；不是 / 没有表情数据 = (null, null)
    static (string[] keys, float[] values) RestEyes(string model)
    {
        GF2FaceFile file = GF2FaceFile.Of(model);
        try
        {
            if (file != null && file.RestEyes(out string[] keys, out float[] values)) return (keys, values);
        }
        catch (Exception e) { Once.Warn($"AstralDivide: the {model} GF2 face data could not tell whether the eyes stay closed, they blink as usual: {e.GetBaseException().Message}", "gf2rest:" + model); }
        return (null, null);
    }

    /// 这套有少前 2 的表情数据（GF2FaceFile）：建一张菜单里用的少前 2 脸；头上一个键都找不到 = 没有
    static (GF2Face face, FaceMorphs keys) MenuFace(Component head, string model)
    {
        GF2FaceFile file = GF2FaceFile.Of(model);
        if (file == null) return (null, null);
        try
        {
            var face = new GF2Face(file, Environment.TickCount ^ head.Pointer.GetHashCode());
            var keys = new FaceMorphs(head, face.Morphs);
            for (int i = 0; i < face.Morphs.Length; i++)
                if (keys.Has(i)) return (face, keys);
        }
        catch (Exception e) { Once.Warn($"AstralDivide: the {model} GF2 face data could not be used, the head blinks the old way: {e.GetBaseException().Message}", "gf2face:" + model); }
        return (null, null);
    }

    /// 身体销毁：它的脸摘掉
    static void DisposePostfix(PlayerBody __instance)
    {
        try { Drop(__instance.Pointer); }
        catch (Exception e) { Once.Error("AstralDivide: removing a face failed: " + e.GetBaseException().Message, "blink dispose"); }
    }

    /// 摘掉一张脸（它订阅的受伤事件一起退订）
    static void Drop(nint body)
    {
        if (faces.Remove(body, out MmdBlink face)) face.Close();
    }

    /// 包名（basti_head、asteria_w_head）→ 模型名（basti、asteria_w）：去掉最后一个下划线之后那段
    static string ModelOf(string bundleKey)
    {
        int cut = bundleKey.LastIndexOf('_');
        return cut > 0 ? bundleKey.Substring(0, cut) : bundleKey;
    }

    /// 每套头第一次挂上时报一行（看日志就知道哪些头在眨眼、哪些在菜单里做少前 2 的表情、哪些平时闭着眼）
    static void Tell(string model, bool blinks, GF2Face menu, bool closed)
    {
        if (!told.Add(model)) return;
        string menus = menu != null ? $" and plays GF2 faces in menus ({menu.Morphs.Length} keys)" : "";
        if (!blinks) Plugin.L.LogWarning($"AstralDivide: the {model} head has no blink shape key, it will not blink.");
        else if (closed) Plugin.L.LogInfo($"AstralDivide: the {model} head keeps its eyes closed like its GF2 idle face{menus}.");
        else Plugin.L.LogInfo($"AstralDivide: the {model} head blinks{menus}.");
    }

    /// 每帧一次（FaceTicker）：名单里每张脸走一步；头已经销毁的摘掉
    internal static void Tick()
    {
        if (faces.Count == 0) return;
        float now = Time.time, dt = Time.deltaTime;
        foreach (KeyValuePair<nint, MmdBlink> kv in faces)
            if (!Step(kv.Value, now, dt)) gone.Add(kv.Key);
        if (gone.Count == 0) return;
        foreach (nint body in gone) Drop(body);
        gone.Clear();
    }

    /// 一张脸出错只摘它自己，别的脸照常眨
    static bool Step(MmdBlink face, float now, float dt)
    {
        try { return face.Tick(now, dt); }
        catch (Exception e)
        {
            Once.Error("AstralDivide: a face stopped blinking after an error: " + e, "blink tick");
            return false;
        }
    }
}

/// 一张脸的眨眼 + 死后闭眼（数值照 4.1.6）：随机隔 2.5～6 秒眨一次（闭 0.06 秒 → 停 0.04 秒 → 睁 0.1 秒），人一死 0.3 秒内闭上（FIKA 里被救起来才再睁开）。
/// 菜单里（没有 Player）有少前 2 表情数据的整张脸归 GF2Face（まばたき 归 0），没有的只眨眼；找到 Player（战局或藏身处）之后伤情、眨眼、死后闭眼都归 RaidFace，
/// 少前 2 那张也交给它当「平时那张」（和菜单一样，受伤时淡掉）。少前 2 待机脸平时闭着眼的（克莱妲）：菜单以外也一直闭着（按住那几路眼睛、不眨眼，受伤表情照旧）。
sealed class MmdBlink
{
    const float CloseTime = 0.06f, Hold = 0.04f, Open = 0.10f;
    const float DeathClose = 0.3f;

    readonly Component head;            // 头部模型的根（从它往上找 Player）
    readonly FaceMorphs lid;            // 眨眼那一个形态键
    RaidFace raid;                      // 战局表情；头上缺它要的键就是 null
    GF2Face menu;                       // 菜单里的少前 2 脸（这套有表情数据才有）；找到 Player 就交给战局表情接着用 / 清掉
    FaceMorphs menuKeys;                // 它要写的那些键
    Player player;
    IHealthController health;
    float nextLook, nextBlink;
    float phase = -1f;                  // 这一次眨眼进行到第几秒；-1 = 没在眨
    float weight;
    bool dead;
    readonly FaceMorphs rest;           // 平时闭着眼的脸：眼睛那几路一直按着；没有 = null
    readonly float[] restValues;
    readonly bool[] restByRaid;         // 这几路归战局表情按（它自己的键）

    /// 眨眼用哪个形态键：一般是「まばたき」。⚠️ 阿斯缇亚（W / B）的模型里两个名字对调了：
    /// 「まばたき」只动左眼、「ウィンク」才是双眼眨眼
    internal static string BlinkShape(string model) =>
        model != null && model.StartsWith("asteria", StringComparison.Ordinal) ? "ウィンク" : "まばたき";

    internal MmdBlink(Component head, FaceMorphs lid, string lidKey, GF2Face menu, FaceMorphs menuKeys, string[] restKeys, float[] restValues)
    {
        this.head = head;
        this.lid = lid;
        this.menu = menu;
        this.menuKeys = menuKeys;
        float now = Time.time;
        nextBlink = now + FaceBlink.NextGap();
        raid = RaidFace.Create(head, lidKey, menu, now);
        if (restKeys == null) return;
        rest = new FaceMorphs(head, restKeys);
        this.restValues = restValues;
        restByRaid = raid?.CloseEyes(restKeys, restValues) ?? new bool[restKeys.Length];
    }

    /// 这张脸从名单里摘掉了：战局表情退订受伤事件
    internal void Close() => raid?.Unbind();

    /// 每帧一次。返回 false = 头已经销毁，这张脸可以摘了
    internal bool Tick(float now, float dt)
    {
        if (!lid.Alive) return false;
        if (Alive(now) is bool alive) dead = !alive;      // FIKA 倒地也算不在了（闭眼），被救起来就睁开
        if (Menu(dt)) return true;
        float scripted = Raid(now, dt);
        if (rest != null) weight = HoldEyes();
        else if (scripted >= 0f) weight = Follow(scripted, now);
        else weight = dead ? MathF.Min(100f, weight + 100f / DeathClose * dt) : BlinkWeight(now, dt);
        lid.Set(0, weight);
        return true;
    }

    /// 平时闭着眼：眼睛那几路按住（战局表情在跑时它自己的键归它按），まばたき 一直 0
    float HoldEyes()
    {
        bool raidOn = raid != null && health != null;
        for (int i = 0; i < restValues.Length; i++)
            if (!raidOn || !restByRaid[i]) rest.Set(i, restValues[i]);
        return 0f;
    }

    /// 菜单里（还没找到 Player、没死）有少前 2 脸就它管、まばたき 归 0，返回 true；一找到 Player 菜单这头就撒手：
    /// 战局表情接着用它的就不动那些键，没人接（或它出错）就把它写过的键全归 0（之后照旧眨眼）
    bool Menu(float dt)
    {
        if (menu == null) return false;
        if (health == null && !dead)
        {
            try { menu.Tick(dt); }
            catch (Exception e)
            {
                Once.Error("AstralDivide: a GF2 menu face stopped after an error (plain blinking goes on): " + e, "gf2 face tick");
                DropMenu(true);
                return false;
            }
            lid.Set(0, 0f);                     // 先归 0 再写少前 2 的：眨眼键要是也在它的名单里（阿斯缇亚名字对调过），以它为准
            for (int i = 0; i < menu.Weights.Length; i++) menuKeys.Set(i, menu.Weights[i]);
            return true;
        }
        DropMenu(raid == null || !raid.HasBase);
        return false;
    }

    /// 菜单这头不再写少前 2 脸；zero = 把它写过的键全归 0
    void DropMenu(bool zero)
    {
        if (zero)
            for (int i = 0; i < menu.Weights.Length; i++) menuKeys.Set(i, 0f);
        menu = null;
        menuKeys = null;
    }

    /// 战局表情走一步，返回眨眼键该是多少；没有战局表情、还没找到人返回 -1（随机眨眼照常）。
    /// 它出错就把它停掉、报一次，这张脸退回普通的眨眼
    float Raid(float now, float dt)
    {
        if (raid == null || health == null) return -1f;
        try { return raid.Tick(health, dead, now, dt); }
        catch (Exception e)
        {
            Once.Error("AstralDivide: a raid face stopped after an error (plain blinking goes on): " + e, "raid face");
            raid.Unbind();
            raid = null;
            return -1f;
        }
    }

    /// 战局表情在管：眨眼键用它给的值，随机眨眼的计时往后推（它一交还不会马上补眨一下）
    float Follow(float value, float now)
    {
        phase = -1f;
        nextBlink = now + FaceBlink.NextGap();
        return value;
    }

    float BlinkWeight(float now, float dt)
    {
        if (phase < 0f)
        {
            if (now < nextBlink) return 0f;
            phase = 0f;
        }
        phase += dt;
        if (phase < CloseTime) return 100f * phase / CloseTime;
        if (phase < CloseTime + Hold) return 100f;
        if (phase < CloseTime + Hold + Open) return 100f * (1f - (phase - CloseTime - Hold) / Open);
        phase = -1f;
        nextBlink = now + FaceBlink.NextGap();
        return 0f;
    }

    /// 换头那一刻头还在服装模型里、没挂到玩家身上，找不到 Player，所以每秒找一次（菜单里的预览人物永远找不到）；
    /// 找到之后每帧只问一句「还活着吗」；还没找到人 = null（死没死保持原样）
    bool? Alive(float now)
    {
        if (now >= nextLook)
        {
            nextLook = now + 1f;
            player ??= head.GetComponentInParent(Il2CppType.Of<Player>(), false)?.TryCast<Player>();
            health = player?.HealthController;
        }
        return health?.IsAlive;
    }
}

/// 每帧驱动眨眼的常驻脚本。构造函数必须接指针并传给基类（Il2CppInterop 注入的 MonoBehaviour 就这个规矩）
public sealed class FaceTicker : MonoBehaviour
{
    public FaceTicker(IntPtr ptr) : base(ptr) { }

    static bool failed;

    public void Update()
    {
        try { BlinkPatch.Tick(); }
        catch (Exception e)
        {
            if (failed) return;
            failed = true;
            Plugin.L.LogError("AstralDivide: face tick failed (logged once): " + e);
        }
    }
}

/// 一组形态键（照 4.1.6 的 FaceMorphs）：按名字在头部的网格里找；Set 数值变了才写（第一次一定写）。
/// 找不到的名字那一路空着。头销毁之后，写 = 什么都不做。
sealed class FaceMorphs
{
    /// 一个网格上的一个形态键（包装对象留着）
    readonly struct Target
    {
        public readonly SkinnedMeshRenderer Renderer;
        public readonly int Index;

        public Target(SkinnedMeshRenderer renderer, int index)
        {
            Renderer = renderer;
            Index = index;
        }
    }

    readonly List<Target>[] targets;
    readonly float[] applied;

    /// head：头部模型的根（LoddedSkin）；names：每一路要找的形态键名字
    public FaceMorphs(Component head, string[] names)
    {
        targets = new List<Target>[names.Length];
        applied = new float[names.Length];
        for (int c = 0; c < names.Length; c++)
        {
            targets[c] = new List<Target>();
            applied[c] = -1f;                               // 还没写过：第一次 Set 一定写（同一个头重新挂上时，别信它上一次的值）
        }
        foreach (SkinnedMeshRenderer smr in head.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            Mesh mesh = smr.sharedMesh;
            for (int c = 0; mesh != null && c < names.Length; c++)
            {
                int index = mesh.GetBlendShapeIndex(names[c]);
                if (index >= 0) targets[c].Add(new Target(smr, index));
            }
        }
    }

    /// 这一路在头上找到形态键没有
    public bool Has(int c) => targets[c].Count > 0;

    /// 头还在（网格的渲染器没被销毁）
    public bool Alive
    {
        get
        {
            foreach (List<Target> list in targets)
                if (list.Count > 0) return Live(list[0]);
            return false;
        }
    }

    public void Set(int c, float weight)
    {
        float w = Math.Clamp(weight, 0f, 100f);
        if (MathF.Abs(w - applied[c]) < 0.01f) return;
        applied[c] = w;
        foreach (Target t in targets[c])
            if (Live(t)) t.Renderer.SetBlendShapeWeight(t.Index, w);
    }

    static bool Live(Target t) => t.Renderer != null;
}
