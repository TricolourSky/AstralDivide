using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Diz.Skinning;
using EFT;
using EFT.Visual;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Events;
using NVector3 = System.Numerics.Vector3;
using Il2CppPart = Il2CppSystem.Collections.Generic.KeyValuePair<EFT.EBodyModelPart, EFT.ResourceKey>;

namespace AstralDivide.Client;

/// 新路线「保留 MMD 原比例」的转接层：衣服包带自己的骨架（塔科夫骨名、她自己的长短，有脚底标记 AD_LSole 等 = 新路线的包），换装时把蒙皮改绑到它自己的骨架，
/// 每帧按官方骨架摆好：58 根骨照抄官方的世界朝向和缩放（包里的静止朝向已按「对齐转角」做好）、胯按「腿 + 鞋跟」长度比例放、腿 / 手臂两节 IK（鞋底钉在官方鞋底上，
/// 手放大 HandScale 倍、15 个指节的中心对官方的；胳膊不够长时先送肩膀、再把胳膊匀着拉长一点）。物理链长在她自己的骨架上（不用 BoneGraft 挂），摆完骨接着算；混穿时上衣的胯接下装的、头的脖子接上衣的；第一人称手部包不走这里。
/// 每帧摆骨的算法在 KeepPose.cs，谁这一帧要算在 KeepSight.cs。
/// ⚠️ 摆骨在 Application.onBeforeRender 里（游戏所有 LateUpdate 之后、蒙皮之前）：游戏在 LateUpdate 之后才把官方的手挪到枪上，在 LateUpdate 里摆手会差几厘米。
static partial class KeepProp
{
    const string Mark = "AD_LSole";
    internal static bool Enabled = true;
    /// 第三人称手：整只手放大多少（她的手只有官方的七成，握不住握把；放大不超过 15%）
    internal static float HandScale = 1.15f;
    // 胳膊够不着时（她比官方矮，长枪的前握把常差 1～3 厘米，手停在握把后面）：伸到臂长的 ReachFull 成就算到头，肩膀（锁骨）最多往那边转 ShoulderMax 度，还差就把胳膊最多拉长 StretchMax 成
    const float ReachFull = 0.985f, ShoulderMax = 15f, StretchMax = 0.08f;
    internal static double LastMs, AvgMs;

    static readonly List<Live> lives = new();
    static UnityAction beforeRender;
    static bool tickFailed;

    // ───────────────────────── 换装 ─────────────────────────

    public static void Apply(Harmony harmony)
    {
        Patch(harmony, AccessTools.Method(typeof(Skin), nameof(Skin.ApplySkin)), null, nameof(ApplySkinPostfix));
        Patch(harmony, AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.SetSkin)), nameof(SetSkinPrefix), nameof(SetSkinPostfix));
        Patch(harmony, AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.Dispose)), nameof(DisposePrefix), null);
    }

    static void Patch(Harmony harmony, System.Reflection.MethodBase target, string prefix, string postfix)
    {
        try
        {
            harmony.Patch(target, prefix: prefix == null ? null : new HarmonyMethod(typeof(KeepProp), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(KeepProp), postfix));
            Plugin.L.LogInfo($"AstralDivide: hooked {target?.DeclaringType?.Name}.{target?.Name} (keep-proportion outfits).");
        }
        catch (Exception e) { Plugin.L.LogError($"AstralDivide: could not hook {target?.Name} for keep-proportion outfits: {e.GetBaseException().Message}"); }
    }

    /// 游戏按骨名把网格绑到官方骨架之后：新路线的包改绑到它自己的骨架（游戏换 LOD / 重绑也会走这里）
    static void ApplySkinPostfix(Skin __instance)
    {
        try
        {
            if (FikaLink.Headless) return;
            var lodded = __instance.GetComponentInParent<LoddedSkin>(true);
            if (lodded == null) return;
            var own = Lookup(lodded.transform);
            if (!own.ContainsKey(Mark)) return;
            var smr = __instance.GetComponent<SkinnedMeshRenderer>();
            if (smr == null) return;
            int moved = Rebind(smr, own);
            Once.Info($"AstralDivide: keep-proportion outfit {lodded.name}: skin rebound to its own skeleton ({moved} bones).", "kp rebind " + lodded.name);
        }
        catch (Exception e) { Once.Error("AstralDivide: rebinding a keep-proportion outfit failed: " + e, "kp rebind"); }
    }

    static int Rebind(SkinnedMeshRenderer smr, Dictionary<string, Transform> own)
    {
        var bones = smr.bones;
        var fresh = new Il2CppReferenceArray<Transform>(bones.Length);
        int moved = 0;
        for (int i = 0; i < bones.Length; i++)
        {
            var b = bones[i];
            fresh[i] = b != null && own.TryGetValue(b.name, out var t) ? t : b;
            if (fresh[i] != b) moved++;
        }
        smr.bones = fresh;
        if (smr.rootBone != null && own.TryGetValue(smr.rootBone.name, out var root)) smr.rootBone = root;
        return moved;
    }

    static void SetSkinPrefix(Il2CppPart part, Skeleton skeleton)
    {
        try { if (skeleton != null) Remove(skeleton.Pointer, part.Key); }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion SetSkin prefix failed: " + e, "kp setskin pre"); }
    }

    /// 换上一个部位：是新路线的包就量好静止数据、登记每帧摆骨；有物理配置的，静止时量拟合、摆好骨后建物理（挂点 / 碰撞体用她自己的骨）
    static void SetSkinPostfix(PlayerBody __instance, Il2CppPart part, Skeleton skeleton)
    {
        try
        {
            if (skeleton == null || FikaLink.Headless || !__instance.BodySkins.TryGetValue(part.Key, out var lodded) || lodded == null) return;
            var own = Lookup(lodded.transform);
            if (!own.ContainsKey(Mark)) return;
            var bundle = Path.GetFileNameWithoutExtension(part.Value?.path ?? "");
            var sim = SimLive.Prepare(bundle, own);
            var live = Build(skeleton, part.Key, lodded.name, own);
            if (live == null) return;
            live.Drives = SimLive.Drives(sim, own);
            live.LegFixes = LegFix.Build(bundle, own);       // 骨架还是静止姿势：量静止膝弯
            live.Skins = Skins(lodded.transform);
            live.Who = WhoOf(skeleton.Pointer) ?? new Who();
            lives.Add(live);
            lives.Sort((a, b) => Order(a.Part).CompareTo(Order(b.Part)));
            AttachRenderHook();
            Solve(live);
            SimLive.Activate(sim, skeleton, part.Key, own, late: true);
            Once.Info($"AstralDivide: keep-proportion outfit {lodded.name} on ({live.Pairs.Length} bones, legs x{live.K:0.000}).", "kp on " + lodded.name);
        }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion SetSkin postfix failed: " + e, "kp setskin"); }
    }

    /// 这件衣服的所有网格（每档 LOD 一张）
    static Drawn[] Skins(Transform outfit)
    {
        var all = outfit.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        var list = new Drawn[all.Length];
        for (int i = 0; i < list.Length; i++) list[i] = new Drawn(all[i]);
        return list;
    }

    /// 这件衣服是新路线的包（自带会动的骨架，BoneGraft 不用把链挂到官方骨上）
    internal static bool OwnSkeleton(Transform outfit) => outfit != null && Lookup(outfit).ContainsKey(Mark);

    static void DisposePrefix(PlayerBody __instance)
    {
        try
        {
            if (__instance.SkeletonRootJoint != null) RemoveAll(__instance.SkeletonRootJoint.Pointer);
            if (__instance.SkeletonHands != null) RemoveAll(__instance.SkeletonHands.Pointer);
        }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion Dispose failed: " + e, "kp dispose"); }
    }

    static void Remove(IntPtr skeleton, EBodyModelPart part) => lives.RemoveAll(l => l.Skeleton == skeleton && l.Part == part);

    static void RemoveAll(IntPtr skeleton) => lives.RemoveAll(l => l.Skeleton == skeleton);

    // ───────────────────────── 量静止数据 ─────────────────────────

    /// 她的骨架还在静止姿势（刚实例化）：配对 58 根骨、量胯 / 腿 / 手要用的偏移；官方骨只取局部关系（动画不改骨的局部位置）
    static Live Build(Skeleton skeleton, EBodyModelPart part, string key, Dictionary<string, Transform> own)
    {
        var off = LeafIndex(skeleton);
        var pairs = new List<(Transform, Transform, int)>();
        foreach (var kv in own)     // 不要 FBX 加的 _end 叶子骨：官方骨架字典里那几根是别的衣服补进去的，不是官方骨
            if (kv.Key.StartsWith("Base Human", StringComparison.Ordinal) && !kv.Key.EndsWith("_end", StringComparison.Ordinal)
                && off.TryGetValue(kv.Key, out var o) && o != null)
                pairs.Add((kv.Value, o, Depth(kv.Value)));
        pairs.Sort((a, b) => a.Item3.CompareTo(b.Item3));
        if (!Get(own, "Base HumanPelvis", out Transform pelvis) || !Get(off, "Base HumanPelvis", out Transform offPelvis)
            || !Get(own, "Base HumanNeck", out Transform neck) || !Get(off, "Base HumanNeck", out Transform offNeck)) return null;
        var live = new Live { Skeleton = skeleton.Pointer, Part = part, Key = key, Pelvis = new(pelvis), OffPelvis = new(offPelvis), Neck = new(neck), OffNeck = new(offNeck) };
        live.Pairs = pairs.ConvertAll(p => (new Bone(p.Item1), new Bone(p.Item2))).ToArray();
        live.Legs = new[] { MakeLeg("L", own, off), MakeLeg("R", own, off) };
        live.Arms = new[] { MakeArm("L", own, off), MakeArm("R", own, off) };
        if (Array.Exists(live.Legs, l => l == null) || Array.Exists(live.Arms, a => a == null)) return null;
        foreach (var a in live.Arms) a.Below = Array.FindAll(live.Pairs, p => p.Own.T != a.Collar.T && p.Own.T.IsChildOf(a.Collar.T));
        live.HipMid = Calc.Turn(Calc.Inverse(live.Pelvis.Rot), (live.Legs[0].Hip.Pos + live.Legs[1].Hip.Pos) * 0.5f - live.Pelvis.Pos);
        live.K = LegRatio(live.Legs);
        return live;
    }

    static Leg MakeLeg(string s, Dictionary<string, Transform> own, Dictionary<string, Transform> off)
    {
        string h = "Base Human" + s;
        var l = new Leg();
        if (!Get(own, h + "Thigh1", out l.Hip) || !Get(own, h + "Calf", out l.Knee) || !Get(own, h + "Foot", out l.Foot)
            || !Get(off, h + "Thigh1", out l.OffHip) || !Get(off, h + "Calf", out l.OffKnee) || !Get(off, h + "Foot", out l.OffFoot)
            || !own.TryGetValue("AD_" + s + "Sole", out var sole) || !own.TryGetValue("AD_" + s + "SoleRef", out var soleRef)) return null;
        var inv = Calc.Inverse(l.Foot.Rot);
        l.SoleC = Calc.Turn(inv, new Bone(sole).Pos - l.Foot.Pos);
        l.SoleO = Calc.Turn(inv, new Bone(soleRef).Pos - l.Foot.Pos);
        l.Ends = Ends(own, off, h + "Foot", h + "Toe");
        return l;
    }

    static Arm MakeArm(string s, Dictionary<string, Transform> own, Dictionary<string, Transform> off)
    {
        string h = "Base Human" + s;
        var a = new Arm();
        if (!Get(own, h + "Upperarm", out a.Upper) || !Get(own, h + "Forearm1", out a.Fore) || !Get(own, h + "Palm", out a.Palm)
            || !Get(off, h + "Upperarm", out a.OffUpper) || !Get(off, h + "Forearm1", out a.OffFore) || !Get(off, h + "Palm", out a.OffPalm)) return null;
        a.Collar = new(a.Upper.T.parent);
        var links = new List<(Bone, NVector3)>();
        for (var t = a.Palm.T; t != a.Upper.T; t = t.parent)
        {
            if (t == null) { links.Clear(); break; }      // 骨架不是「大臂 → 前臂 → 手腕」一串：不拉长，别的照旧
            links.Insert(0, (new Bone(t), new Bone(t).Local));
        }
        a.Links = links.ToArray();
        var names = new List<string> { h + "Palm" };
        for (int d = 1; d <= 5; d++)
            for (int j = 1; j <= 3; j++) names.Add($"{h}Digit{d}{j}");
        a.Ends = Ends(own, off, names.ToArray());
        return a;
    }

    /// 胯的比例 = （她的腿长 + 她的脚踝离地）/（官方的腿长 + 官方的脚踝离地）
    static float LegRatio(Leg[] legs)
    {
        float c = 0, o = 0;
        foreach (var l in legs)
        {
            c += Calc.Len(l.Knee.Pos - l.Hip.Pos) + Calc.Len(l.Foot.Pos - l.Knee.Pos) + Calc.Len(l.SoleC);
            o += Calc.Len(l.OffKnee.Pos - l.OffHip.Pos) + Calc.Len(l.OffFoot.Pos - l.OffKnee.Pos) + Calc.Len(l.SoleO);
        }
        return o > 1e-4f ? c / o : 1f;
    }

    static (Bone, Bone)[] Ends(Dictionary<string, Transform> own, Dictionary<string, Transform> off, params string[] names)
    {
        var list = new List<(Bone, Bone)>();
        foreach (var n in names)
            if (Get(own, n, out Bone a) && Get(off, n, out Bone b)) list.Add((a, b));
        return list.ToArray();
    }

    // ───────────────────────── 每帧 ─────────────────────────

    /// 第一次有新路线衣服时挂「渲染前」回调（委托存在静态字段里，免得被回收）
    static void AttachRenderHook()
    {
        if (beforeRender != null) return;
        try
        {
            beforeRender = DelegateSupport.ConvertDelegate<UnityAction>(new Action(BeforeRender));
            Application.add_onBeforeRender(beforeRender);
        }
        catch (Exception e) { Plugin.L.LogError("AstralDivide: could not hook Application.onBeforeRender, keep-proportion outfits will not follow the body: " + e.GetBaseException().Message); }
    }

    static void BeforeRender()
    {
        try { Tick(); }
        catch (Exception e)
        {
            if (!tickFailed) Plugin.L.LogError("AstralDivide: keep-proportion tick failed (logged once): " + e);
            tickFailed = true;
        }
    }

    /// 每帧一次（渲染前回调里）：定谁要算 → 摆骨 → 新路线衣服的物理（要读摆好的骨，在 LateUpdate 里算会慢一拍）
    internal static void Tick()
    {
        if (!Enabled || lives.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        DropDead();
        float dt = Time.deltaTime;
        Look(dt);
        foreach (var l in lives) if (l.Who.Now) Solve(l);       // 按 下装 → 上衣 → 头 的顺序（混穿时后面的接前面的）
        LastMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        AvgMs += (LastMs - AvgMs) * 0.02;
        try { SimLive.Tick(dt, late: true); }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion physics tick failed (logged once): " + e, "kp physics"); }
    }

    /// 骨已经没了的衣服拆掉，它的物理一起拆（看不见的人那边不是每帧查，别留着）
    static void DropDead()
    {
        for (int i = lives.Count - 1; i >= 0; i--)
        {
            var l = lives[i];
            if (l.Pelvis.Alive && l.OffPelvis.Alive) continue;
            lives.RemoveAt(i);
            SimLive.Remove(l.Skeleton, l.Part);
        }
    }

    /// 头像卡片拍照前：root 底下的新路线衣服先摆好（再算头发）
    internal static void SolveUnder(Transform root)
    {
        if (root == null) return;
        foreach (var l in lives)
            if (l.Pelvis.Alive && l.Pelvis.T.IsChildOf(root)) Solve(l);
    }

    // ───────────────────────── 工具 ─────────────────────────

    /// 每帧摆骨的先后：下装 → 上衣 → 头（其余在最后）
    static int Order(EBodyModelPart part) => part == EBodyModelPart.Feet ? 0 : part == EBodyModelPart.Body ? 1 : part == EBodyModelPart.Head ? 2 : 3;

    static bool Get(Dictionary<string, Transform> map, string name, out Transform t) => map.TryGetValue(name, out t) && t != null;

    static bool Get(Dictionary<string, Transform> map, string name, out Bone b)
    {
        var ok = Get(map, name, out Transform t);
        b = ok ? new(t) : default;
        return ok;
    }

    static int Depth(Transform t)
    {
        int n = 0;
        for (var p = t.parent; p != null; p = p.parent) n++;
        return n;
    }

    /// 官方骨架字典按骨名末段索引（同名取先出现的 = 角色自己的骨）
    static Dictionary<string, Transform> LeafIndex(Skeleton skeleton)
    {
        var map = new Dictionary<string, Transform>();
        foreach (var kv in skeleton.Bones)
            map.TryAdd(kv.Key.Substring(kv.Key.LastIndexOf('/') + 1), kv.Value);
        return map;
    }

    /// 衣服模型层级里所有节点按名字索引（同名取先序遍历先遇到的）
    static Dictionary<string, Transform> Lookup(Transform root)
    {
        var map = new Dictionary<string, Transform>();
        Collect(root, map);
        return map;
    }

    static void Collect(Transform node, Dictionary<string, Transform> map)
    {
        map.TryAdd(node.name, node);
        for (int i = 0; i < node.childCount; i++) Collect(node.GetChild(i), map);
    }

    /// 现在有哪些新路线的衣服在摆（调试看）
    internal static string Describe()
    {
        var parts = new List<string>();
        foreach (var l in lives) parts.Add($"{l.Key}@{l.Part} x{l.K:0.000}{(l.Who.Seen ? "" : " (unseen)")}");
        return $"enabled {Enabled}, direct {Bone.Direct}, hand x{HandScale:0.00} (fingers centred), {lives.Count} live, last {LastMs:0.000} ms, avg {AvgMs:0.000} ms, skip unseen {SkipUnseen} (did {Did}, rested {Rested}); " + string.Join("; ", parts);
    }
}
