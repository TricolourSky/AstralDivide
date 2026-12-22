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
using Il2CppPart = Il2CppSystem.Collections.Generic.KeyValuePair<EFT.EBodyModelPart, EFT.ResourceKey>;

namespace AstralDivide.Client;

/// 新路线「保留 MMD 原比例」的转接层：衣服包带自己的骨架（塔科夫骨名、她自己的长短，有脚底标记 AD_LSole 等 = 新路线的包），换装时把蒙皮改绑到它自己的骨架，
/// 每帧按官方骨架摆好：58 根骨照抄官方的世界朝向和缩放（包里的静止朝向已按「对齐转角」做好）、胯按「腿 + 鞋跟」长度比例放、腿 / 手臂两节 IK（鞋底钉在官方鞋底上，
/// 手放大 HandScale 倍、15 个指节的中心对官方的）。物理链长在她自己的骨架上（不用 BoneGraft 挂），摆完骨接着算；混穿时上衣的胯接下装的、头的脖子接上衣的；第一人称手部包不走这里。
/// ⚠️ 摆骨在 Application.onBeforeRender 里（游戏所有 LateUpdate 之后、蒙皮之前）：游戏在 LateUpdate 之后才把官方的手挪到枪上，在 LateUpdate 里摆手会差几厘米。
static class KeepProp
{
    const string Mark = "AD_LSole";
    internal static bool Enabled = true;
    /// 第三人称手：整只手放大多少（她的手只有官方的七成，握不住握把；放大不超过 15%）
    internal static float HandScale = 1.15f;
    internal static double LastMs, AvgMs;

    static readonly List<Live> lives = new();
    static UnityAction beforeRender;
    static bool tickFailed;

    /// 一条腿：她的 / 官方的 大腿根、膝、踝、（脚趾）；鞋底偏移（脚骨里的局部坐标：她的 / 官方的「脚踝 → 脚踝正下方地面」）
    sealed class Leg
    {
        public Transform Hip, Knee, Foot, OffHip, OffKnee, OffFoot;
        public Vector3 SoleC, SoleO;
        public (Transform Own, Transform Off)[] Ends;
    }

    /// 一条手臂：她的 / 官方的 大臂、肘、手腕；Ends = 手掌 + 15 个指节（[0] 是手掌）
    sealed class Arm
    {
        public Transform Upper, Fore, Palm, OffUpper, OffFore, OffPalm;
        public (Transform Own, Transform Off)[] Ends;
    }

    /// 一个角色身上一件新路线的衣服（一个部位一份，各摆各的骨架）
    sealed class Live
    {
        public IntPtr Skeleton;
        public EBodyModelPart Part;
        public string Key;
        public Transform Pelvis, OffPelvis, Neck, OffNeck;
        public (Transform Own, Transform Off)[] Pairs;
        public Leg[] Legs;
        public Arm[] Arms;
        public Vector3 HipMid;
        public float K;
        public List<SimLive.BoneDrive> Drives;      // 物理配置里只跟位置的骨（摆完骨最后挪）
        public LegFix.Leg[] LegFixes;               // 少前 2 膝盖辅助骨（legfix\<包名>.json；没有表 = null）
    }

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
            lives.Add(live);
            lives.Sort((a, b) => Order(a.Part).CompareTo(Order(b.Part)));
            AttachRenderHook();
            Solve(live);
            SimLive.Activate(sim, skeleton, part.Key, own, late: true);
            Once.Info($"AstralDivide: keep-proportion outfit {lodded.name} on ({live.Pairs.Length} bones, legs x{live.K:0.000}).", "kp on " + lodded.name);
        }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion SetSkin postfix failed: " + e, "kp setskin"); }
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
        if (!Get(own, "Base HumanPelvis", out var pelvis) || !Get(off, "Base HumanPelvis", out var offPelvis)
            || !Get(own, "Base HumanNeck", out var neck) || !Get(off, "Base HumanNeck", out var offNeck)) return null;
        var live = new Live { Skeleton = skeleton.Pointer, Part = part, Key = key, Pelvis = pelvis, OffPelvis = offPelvis, Neck = neck, OffNeck = offNeck };
        live.Pairs = pairs.ConvertAll(p => (p.Item1, p.Item2)).ToArray();
        live.Legs = new[] { MakeLeg("L", own, off), MakeLeg("R", own, off) };
        live.Arms = new[] { MakeArm("L", own, off), MakeArm("R", own, off) };
        if (Array.Exists(live.Legs, l => l == null) || Array.Exists(live.Arms, a => a == null)) return null;
        live.HipMid = Quaternion.Inverse(pelvis.rotation) * ((live.Legs[0].Hip.position + live.Legs[1].Hip.position) * 0.5f - pelvis.position);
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
        var inv = Quaternion.Inverse(l.Foot.rotation);
        l.SoleC = inv * (sole.position - l.Foot.position);
        l.SoleO = inv * (soleRef.position - l.Foot.position);
        l.Ends = Ends(own, off, h + "Foot", h + "Toe");
        return l;
    }

    static Arm MakeArm(string s, Dictionary<string, Transform> own, Dictionary<string, Transform> off)
    {
        string h = "Base Human" + s;
        var a = new Arm();
        if (!Get(own, h + "Upperarm", out a.Upper) || !Get(own, h + "Forearm1", out a.Fore) || !Get(own, h + "Palm", out a.Palm)
            || !Get(off, h + "Upperarm", out a.OffUpper) || !Get(off, h + "Forearm1", out a.OffFore) || !Get(off, h + "Palm", out a.OffPalm)) return null;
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
            c += (l.Knee.position - l.Hip.position).magnitude + (l.Foot.position - l.Knee.position).magnitude + l.SoleC.magnitude;
            o += (l.OffKnee.position - l.OffHip.position).magnitude + (l.OffFoot.position - l.OffKnee.position).magnitude + l.SoleO.magnitude;
        }
        return o > 1e-4f ? c / o : 1f;
    }

    static (Transform, Transform)[] Ends(Dictionary<string, Transform> own, Dictionary<string, Transform> off, params string[] names)
    {
        var list = new List<(Transform, Transform)>();
        foreach (var n in names)
            if (Get(own, n, out var a) && Get(off, n, out var b)) list.Add((a, b));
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

    /// 每帧一次（渲染前回调里）：摆骨，再算新路线衣服的物理（要读摆好的骨，在 LateUpdate 里算会慢一拍）
    internal static void Tick()
    {
        if (!Enabled || lives.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        lives.RemoveAll(l => l.Pelvis == null || l.OffPelvis == null);
        foreach (var l in lives) Solve(l);       // 按 下装 → 上衣 → 头 的顺序（混穿时后面的接前面的）
        LastMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        AvgMs += (LastMs - AvgMs) * 0.02;
        try { SimLive.Tick(Time.deltaTime, late: true); }
        catch (Exception e) { Once.Error("AstralDivide: keep-proportion physics tick failed (logged once): " + e, "kp physics"); }
    }

    /// 头像卡片拍照前：root 底下的新路线衣服先摆好（再算头发）
    internal static void SolveUnder(Transform root)
    {
        if (root == null) return;
        foreach (var l in lives)
            if (l.Pelvis != null && l.Pelvis.IsChildOf(root)) Solve(l);
    }

    static void Solve(Live l)
    {
        Copy(l.Pairs);
        PlacePelvis(l);
        Anchor(l);
        foreach (var leg in l.Legs)
        {
            var target = OffSole(leg) - leg.OffFoot.rotation * leg.SoleC;
            TwoBone(leg.Hip, leg.Knee, leg.Foot, target, Pole(leg.OffHip.position, leg.OffKnee.position, leg.OffFoot.position));
            Copy(leg.Ends);
        }
        LegFix.Apply(l.LegFixes);       // 腿摆好了：膝盖辅助骨照膝弯摆
        foreach (var arm in l.Arms)
        {
            arm.Palm.localScale = arm.OffPalm.localScale * HandScale;      // 先放大手，指节位置才对
            TwoBone(arm.Upper, arm.Fore, arm.Palm, FitTarget(arm), Pole(arm.OffUpper.position, arm.OffFore.position, arm.OffPalm.position));
            Copy(arm.Ends);
            arm.Palm.localScale = arm.OffPalm.localScale * HandScale;
        }
        if (l.Drives != null)
            foreach (var d in l.Drives) d.Apply();
    }

    /// 手腕该在哪：让她 15 个指节的中心和官方 15 个指节的中心重合（在官方手掌坐标里、按这一帧的手形算）——
    /// 她的手指短，钉某一个点手指包不住按大手放的握把
    static Vector3 FitTarget(Arm arm)
    {
        var inv = Quaternion.Inverse(arm.OffPalm.rotation);
        var sum = Vector3.zero;
        for (int i = 1; i < arm.Ends.Length; i++)
        {
            var (own, off) = arm.Ends[i];
            sum += inv * (off.position - arm.OffPalm.position) - inv * (own.position - arm.Palm.position);
        }
        int n = arm.Ends.Length - 1;
        return n > 0 ? arm.OffPalm.position + arm.OffPalm.rotation * (sum / n) : arm.OffPalm.position;
    }

    /// 照抄世界朝向 + 局部缩放（游戏把官方骨缩成 0 来藏东西时她的也跟着藏）
    static void Copy((Transform Own, Transform Off)[] pairs)
    {
        foreach (var (own, off) in pairs)
        {
            own.rotation = off.rotation;
            own.localScale = off.localScale;
        }
    }

    /// 两只脚鞋底中点为基准，官方两胯中点的位置按腿长比例放大 → 她的两胯中点 → 她的胯骨位置
    static void PlacePelvis(Live l)
    {
        var sole = (OffSole(l.Legs[0]) + OffSole(l.Legs[1])) * 0.5f;
        var hips = (l.Legs[0].OffHip.position + l.Legs[1].OffHip.position) * 0.5f;
        l.Pelvis.position = sole + (hips - sole) * l.K - l.Pelvis.rotation * l.HipMid;
    }

    static Vector3 OffSole(Leg leg) => leg.OffFoot.position + leg.OffFoot.rotation * leg.SoleO;

    /// 混穿衔接：上衣的胯放到下装的胯上（下装不是新路线 = 官方的胯）；头整副平移到脖子对上上衣的脖子（上衣不是新路线 = 官方的脖子）。
    /// 同一套的三件骨架一样，挪动量是 0
    static void Anchor(Live l)
    {
        if (l.Part == EBodyModelPart.Body)
        {
            var feet = Find(l.Skeleton, EBodyModelPart.Feet);
            l.Pelvis.position = feet != null ? feet.Pelvis.position : l.OffPelvis.position;
        }
        else if (l.Part == EBodyModelPart.Head)
        {
            var body = Find(l.Skeleton, EBodyModelPart.Body);
            l.Pelvis.position += (body != null ? body.Neck.position : l.OffNeck.position) - l.Neck.position;
        }
    }

    static Live Find(IntPtr skeleton, EBodyModelPart part) => lives.Find(x => x.Skeleton == skeleton && x.Part == part && x.Pelvis != null);

    /// 每帧摆骨的先后：下装 → 上衣 → 头（其余在最后）
    static int Order(EBodyModelPart part) => part == EBodyModelPart.Feet ? 0 : part == EBodyModelPart.Body ? 1 : part == EBodyModelPart.Head ? 2 : 3;

    /// 肢体弯的方向：中间关节离「根 → 末端」连线往哪边偏
    static Vector3 Pole(Vector3 a, Vector3 b, Vector3 c)
    {
        var axis = c - a;
        return b - (a + Vector3.Project(b - a, axis));
    }

    /// 两节 IK：根骨转到让中间关节落在该在的地方，中间骨转到让末端落在目标（够不着就伸直指向目标）
    static void TwoBone(Transform a, Transform b, Transform c, Vector3 target, Vector3 pole)
    {
        Vector3 pa = a.position, pb = b.position, pc = c.position;
        float la = (pb - pa).magnitude, lb = (pc - pb).magnitude;
        var toT = target - pa;
        if (la < 1e-4f || lb < 1e-4f || toT.sqrMagnitude < 1e-8f) return;
        float d = Mathf.Clamp(toT.magnitude, Mathf.Abs(la - lb) + 1e-4f, la + lb - 1e-4f);
        var dir = toT.normalized;
        var side = Vector3.ProjectOnPlane(pole, dir);
        if (side.sqrMagnitude < 1e-8f) side = Vector3.ProjectOnPlane(pb - pa, dir);
        if (side.sqrMagnitude < 1e-8f) return;
        side.Normalize();
        float cos = Mathf.Clamp((la * la + d * d - lb * lb) / (2f * la * d), -1f, 1f);
        var mid = pa + dir * (la * cos) + side * (la * Mathf.Sqrt(1f - cos * cos));
        a.rotation = Quaternion.FromToRotation(pb - pa, mid - pa) * a.rotation;
        pb = b.position;
        b.rotation = Quaternion.FromToRotation(c.position - pb, pa + dir * d - pb) * b.rotation;
    }

    // ───────────────────────── 工具 ─────────────────────────

    static bool Get(Dictionary<string, Transform> map, string name, out Transform t) => map.TryGetValue(name, out t) && t != null;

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
        foreach (var l in lives) parts.Add($"{l.Key}@{l.Part} x{l.K:0.000}");
        return $"enabled {Enabled}, hand x{HandScale:0.00} (fingers centred), {lives.Count} live, last {LastMs:0.000} ms, avg {AvgMs:0.000} ms; " + string.Join("; ", parts);
    }
}
