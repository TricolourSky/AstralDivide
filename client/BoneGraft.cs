using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Diz.Skinning;
using EFT;
using HarmonyLib;
using UnityEngine;
using Il2CppPart = Il2CppSystem.Collections.Generic.KeyValuePair<EFT.EBodyModelPart, EFT.ResourceKey>;
using Il2CppBones = Il2CppSystem.Collections.Generic.Dictionary<string, UnityEngine.Transform>;

namespace AstralDivide.Client;

/// 少前 2 服装 / 头部在 1.3 上能穿（照 4.1.6 的 SkeletonPatch + AttachPatch）。补骨头（Skin.ApplySkin 前缀）：原版换装按网格的骨名表去角色的骨架字典里查骨，
/// 查不到直接报错、这件不显示，少前 2 的 MMD 物理骨（头发、裙摆、飘带）就从衣服自己的模型层级里按骨名末段找来补进字典。挂骨（PlayerBody.SetSkin 后缀）：
/// 照 physics\<模型>_<部位>.json（只读 attachTo 和 bones）把每条链的根挂到角色会动的同名骨上；有物理配置的部位挂完交给物理，没有的链是硬的。
/// ⚠️ 同一副骨架的同一部位换下一件之前，把上一件补进字典的骨名删掉、挂出去的链销毁：不删的话新衣服会绑到旧衣服的骨上（「脏字典」）。
static class BoneGraft
{
    sealed class ChainFile
    {
        public List<Chain> chains { get; set; }
    }

    sealed class Chain
    {
        public string attachTo { get; set; }
        public List<string> bones { get; set; }
    }

    /// 一副骨架上一个部位的记录：补进字典的骨名、挂出去的链根
    sealed class Record
    {
        public readonly List<string> Names = new();
        public readonly List<Transform> Roots = new();
    }

    /// 量好、还没挂的一条链：链根、要挂到的骨、链根相对它的静止位姿
    sealed class Plan
    {
        public Transform Root, Attach;
        public Vector3 Pos;
        public Quaternion Rot;
    }

    /// 包名（basti_upper）→ 这个部位的链
    static readonly Dictionary<string, List<Chain>> chains = new(StringComparer.OrdinalIgnoreCase);
    /// 骨架 → 部位 → 记录
    static readonly Dictionary<IntPtr, Dictionary<EBodyModelPart, Record>> records = new();
    /// 骨架 → 我们补进去的所有骨名（不在换装里补的也算；每次 ApplySkin 前把已经销毁的清掉）
    static readonly Dictionary<IntPtr, HashSet<string>> injected = new();
    /// 正在换装的骨架和记录（SetSkin 前缀开、后缀收），这期间补的骨名记进去
    static IntPtr busySkeleton;
    static Record busy;
    static readonly HashSet<string> warned = new();

    // ───────────────────────── 启动 ─────────────────────────

    public static void LoadChains(string dir)
    {
        if (!Directory.Exists(dir))
        {
            Plugin.L.LogWarning($"AstralDivide: no physics folder at {dir}; outfits will show but hair and skirts will not follow the body.");
            return;
        }
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            var name = Path.GetFileName(file);
            try
            {
                var list = JsonSerializer.Deserialize<ChainFile>(File.ReadAllText(file), options)?.chains ?? new();
                list.RemoveAll(c => c == null || string.IsNullOrEmpty(c.attachTo) || c.bones == null);
                foreach (var c in list) c.bones.RemoveAll(string.IsNullOrEmpty);
                list.RemoveAll(c => c.bones.Count == 0);
                chains[Path.GetFileNameWithoutExtension(file)] = list;
            }
            catch (Exception e) { Plugin.L.LogError($"AstralDivide: could not read chain config {name}: {e.Message}"); }
        }
        Plugin.L.LogInfo($"AstralDivide: {chains.Count} chain config(s) loaded.");
    }

    public static void Apply(Harmony harmony)
    {
        Hook(harmony, AccessTools.Method(typeof(Skin), nameof(Skin.ApplySkin)), nameof(ApplySkinPrefix), null);
        Hook(harmony, AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.SetSkin)), nameof(SetSkinPrefix), nameof(SetSkinPostfix));
        Hook(harmony, AccessTools.Method(typeof(PlayerBody), nameof(PlayerBody.Dispose)), null, nameof(DisposePostfix));
    }

    /// 这个包是我们的（有它的链配置）。key = 包名，不带路径和扩展名（basti_head）
    public static bool Ours(string key) => !string.IsNullOrEmpty(key) && chains.ContainsKey(key);

    static void Hook(Harmony harmony, MethodBase target, string prefix, string postfix)
    {
        var where = $"{target?.DeclaringType?.Name}.{target?.Name}";
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(BoneGraft), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(BoneGraft), postfix));
            Plugin.L.LogInfo($"AstralDivide: hooked {where}.");
        }
        catch (Exception e) { Plugin.L.LogError($"AstralDivide: could not hook {where}, custom outfits may not show: {e.GetBaseException().Message}"); }
    }

    // ───────────────────────── 补骨头 ─────────────────────────

    /// 网格要的骨在骨架字典里没有的，从这件衣服自己的模型层级里按骨名末段找来补上
    static void ApplySkinPrefix(Skin __instance)
    {
        try
        {
            var skeleton = __instance._skeleton;
            var paths = __instance._bonePaths;
            var bones = skeleton?.Bones;
            if (bones == null || paths == null) return;
            var mine = Injected(skeleton);
            Purge(bones, mine);
            Dictionary<string, Transform> lookup = null;
            for (var i = 0; i <= paths.Length; i++)
            {
                var name = i < paths.Length ? paths[i] : __instance._rootBonePath;
                if (string.IsNullOrEmpty(name) || bones.ContainsKey(name)) continue;
                lookup ??= Lookup(__instance.transform.root);
                if (!lookup.TryGetValue(Leaf(name), out var t))
                {
                    WarnOnce($"AstralDivide: bone {name} is in neither the skeleton nor the outfit, not injected.");
                    continue;
                }
                bones[name] = t;
                mine.Add(name);
                if (busy != null && busySkeleton == skeleton.Pointer) busy.Names.Add(name);
            }
        }
        catch (Exception e) { ErrorOnce("ApplySkin", e); }
    }

    /// 我们补过、但对应的骨已经随旧衣服销毁了的骨名，从字典里删掉（不然新衣服查到的是一根死骨）
    static void Purge(Il2CppBones bones, HashSet<string> mine)
    {
        if (mine.Count == 0) return;
        List<string> dead = null;
        foreach (var name in mine)
            if (!bones.TryGetValue(name, out var t) || t == null) (dead ??= new()).Add(name);
        if (dead == null) return;
        foreach (var name in dead)
        {
            bones.Remove(name);
            mine.Remove(name);
        }
    }

    // ───────────────────────── 换装：挂骨 ─────────────────────────

    /// 换装前：这副骨架这个部位上一件的骨名删掉、挂出去的链销毁；开一份新记录，接下来 ApplySkin 补的骨名记进去
    static void SetSkinPrefix(Il2CppPart part, Skeleton skeleton)
    {
        busy = null;
        try
        {
            if (skeleton == null) return;
            Forget(skeleton, part.Key);
            busySkeleton = skeleton.Pointer;
            busy = new Record();
        }
        catch (Exception e) { ErrorOnce("SetSkin prefix", e); }
    }

    /// 换装后：照这件衣服的链配置把链根挂到角色会动的骨上，记录存起来
    static void SetSkinPostfix(PlayerBody __instance, Il2CppPart part, Skeleton skeleton)
    {
        var rec = busy;
        busy = null;
        try
        {
            if (rec == null || skeleton == null || skeleton.Pointer != busySkeleton) return;
            var key = Path.GetFileNameWithoutExtension(part.Value?.path ?? "");
            if (key.Length > 0 && chains.TryGetValue(key, out var list)
                && __instance.BodySkins.TryGetValue(part.Key, out var lodded) && lodded != null
                && !KeepProp.OwnSkeleton(lodded.transform))        // 新路线的包：链长在它自己会动的骨架上，不挂（物理由 KeepProp 摆完骨后建）
                Graft(skeleton, lodded.transform, list, rec, key, part.Key);
            if (rec.Names.Count > 0 || rec.Roots.Count > 0) Remember(skeleton, part.Key, rec);
        }
        catch (Exception e) { ErrorOnce("SetSkin postfix", e); }
    }

    /// 两步走，顺序不能换：先在衣服的静止骨架上全部量完（新物理要的也在这时量）→ 再挂（一挂上骨就跟着动画跑了，再量就把那一瞬间的姿势烘死了）→ 建物理
    static void Graft(Skeleton skeleton, Transform outfit, List<Chain> list, Record rec, string key, EBodyModelPart part)
    {
        var leaf = LeafIndex(skeleton);
        var rest = Lookup(outfit);
        var sim = SimLive.Prepare(key, rest);
        var used = new HashSet<string>();
        var plans = new List<Plan>();
        foreach (var chain in list)
        {
            var plan = Measure(chain, leaf, rest, used);
            if (plan == null) continue;
            plans.Add(plan);
            foreach (var n in chain.bones) used.Add(n);
        }
        foreach (var p in plans)
        {
            p.Root.SetParent(p.Attach, false);
            p.Root.localPosition = p.Pos;
            p.Root.localRotation = p.Rot;
            rec.Roots.Add(p.Root);
        }
        SimLive.Activate(sim, skeleton, part, leaf);
    }

    /// 一条链：骨都找得到、是一条直系链、挂点两边都有，就量出链根相对挂点的静止位姿；不行返回 null（整条不挂，报一次原因）
    static Plan Measure(Chain chain, Dictionary<string, Transform> leaf, Dictionary<string, Transform> rest, HashSet<string> used)
    {
        foreach (var n in chain.bones)
            if (used.Contains(n)) return Skip($"bone {n} already belongs to another chain, chain on {chain.attachTo} rejected");
        if (!leaf.TryGetValue(chain.attachTo, out var attach) || attach == null) return Skip($"attachTo bone {chain.attachTo} not found, chain skipped");
        if (!rest.TryGetValue(chain.attachTo, out var node) || node == null) return Skip($"no node named {chain.attachTo} in the outfit, chain skipped");
        var bones = new Transform[chain.bones.Count];
        for (var i = 0; i < bones.Length; i++)
        {
            if (!leaf.TryGetValue(chain.bones[i], out bones[i]) || bones[i] == null) rest.TryGetValue(chain.bones[i], out bones[i]);
            if (bones[i] == null) return Skip($"chain bone {chain.bones[i]} not found, chain skipped");
            if (i > 0 && bones[i].parent != bones[i - 1]) return Skip($"chain bone {chain.bones[i]} is not a direct child of {chain.bones[i - 1]}, chain rejected");
        }
        return new Plan
        {
            Root = bones[0],
            Attach = attach,
            Pos = node.InverseTransformPoint(bones[0].position),
            Rot = Quaternion.Inverse(node.rotation) * bones[0].rotation,
        };
    }

    // ───────────────────────── 记录 ─────────────────────────

    static void Remember(Skeleton skeleton, EBodyModelPart part, Record rec)
    {
        if (!records.TryGetValue(skeleton.Pointer, out var parts)) records[skeleton.Pointer] = parts = new();
        parts[part] = rec;
    }

    /// 这副骨架这个部位的旧记录：骨名从字典删掉、挂出去的链销毁
    static void Forget(Skeleton skeleton, EBodyModelPart part)
    {
        SimLive.Remove(skeleton.Pointer, part);
        if (!records.TryGetValue(skeleton.Pointer, out var parts) || !parts.Remove(part, out var rec)) return;
        Clear(skeleton, rec);
        if (parts.Count == 0) records.Remove(skeleton.Pointer);
    }

    static void Clear(Skeleton skeleton, Record rec)
    {
        var bones = skeleton.Bones;
        var mine = Injected(skeleton);
        foreach (var name in rec.Names)
        {
            bones?.Remove(name);
            mine.Remove(name);
        }
        foreach (var root in rec.Roots)
            if (root != null) UnityEngine.Object.DestroyImmediate(root.gameObject);
    }

    /// 角色销毁：两副骨架（身体、第一人称手）的记录全清
    static void DisposePostfix(PlayerBody __instance)
    {
        try
        {
            IconBodies.Gone(__instance);
            ForgetAll(__instance.SkeletonRootJoint);
            ForgetAll(__instance.SkeletonHands);
        }
        catch (Exception e) { ErrorOnce("Dispose", e); }
    }

    static void ForgetAll(Skeleton skeleton)
    {
        if (skeleton == null) return;
        SimLive.RemoveAll(skeleton.Pointer);
        if (records.Remove(skeleton.Pointer, out var parts))
            foreach (var rec in parts.Values) Clear(skeleton, rec);
        injected.Remove(skeleton.Pointer);
    }

    static HashSet<string> Injected(Skeleton skeleton)
    {
        if (!injected.TryGetValue(skeleton.Pointer, out var set)) injected[skeleton.Pointer] = set = new();
        return set;
    }

    // ───────────────────────── 工具 ─────────────────────────

    /// 骨架字典的键是全路径（Root_Joint/Base HumanPelvis/…），按最后一段索引；同名取先出现的（角色自己的骨在前）
    static Dictionary<string, Transform> LeafIndex(Skeleton skeleton)
    {
        var map = new Dictionary<string, Transform>();
        foreach (var kv in skeleton.Bones)
            map.TryAdd(Leaf(kv.Key), kv.Value);
        return map;
    }

    /// 一个模型层级里所有节点按名字索引（同名取先序遍历先遇到的，同 4.1）
    static Dictionary<string, Transform> Lookup(Transform root)
    {
        var map = new Dictionary<string, Transform>();
        Collect(root, map);
        return map;
    }

    static void Collect(Transform node, Dictionary<string, Transform> map)
    {
        map.TryAdd(node.name, node);
        for (var i = 0; i < node.childCount; i++) Collect(node.GetChild(i), map);
    }

    static string Leaf(string path) => path.Substring(path.LastIndexOf('/') + 1);

    static Plan Skip(string why)
    {
        WarnOnce("AstralDivide: " + why + ".");
        return null;
    }

    static void WarnOnce(string message)
    {
        if (warned.Add(message)) Plugin.L.LogWarning(message);
    }

    static void ErrorOnce(string where, Exception e)
    {
        if (warned.Add(where + ":" + e.GetType().Name)) Plugin.L.LogError($"AstralDivide: {where} failed: {e}");
    }
}
