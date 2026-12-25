using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Comfort.Common;
using Diz.Skinning;
using EFT;
using EFT.CameraControl;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;

namespace AstralDivide.Client;

/// <summary>
/// 新物理在游戏里的那一半（计算在 <see cref="SimRig"/>）：插件加载时读 <c>sim\*.json</c>；
/// 换装挂骨前（<see cref="BoneGraft"/>）在衣服模型自带的静止骨架上量好拟合、躯干 / 部件碰撞体的位置，挂骨后建这一部位的物理；
/// 每帧（<see cref="SimTicker"/> 的 LateUpdate：动画摆完骨之后）读要用的身体骨、头下面的地面 → 算 → 写回每根骨的朝向；
/// 离战局相机 30 米外的停算（走近了回原形再算）；换装 / 角色销毁时拆。
/// ⚠️ 坐标一律以人物为原点：人在离世界原点几百米外时 float 只剩零点几毫米精度，直接用世界坐标算 / 写会抖、长头发会被舍入误差推着飞。
/// </summary>
static class SimLive
{
    const float CullRange = 30f;            // 离战局相机多远以内才算（主菜单、角色页不剔除）
    const float MaxFitRms = 0.01f;          // 拟合残差超过 1 厘米 = 骨对不上，这一部位不建物理
    const float Recenter = 32f;             // 人物离原点超过这么远就把原点挪过去
    const float GroundUp = 0.6f, GroundDown = 3f;               // 地面射线：从头 / 胯往上这么高开始、往下打这么远
    const float GroundOver = 0.15f;         // 打到的比那根骨还高这么多 = 头顶上的东西（搁板、桌面），不算地面
    const float GroundFlat = 0.85f;         // 家具 / 石头的面朝上那份不到这么多（陡过 32°）= 边角，当平的；地形照旧按坡算
    const float HairReach = 1.2f;           // 头离地面这么近以内头发才可能碰到，才细算那个面朝哪（站着走着不花这份钱）
    const int Terrain = 11;
    static readonly int GroundMask = (1 << Terrain) | (1 << 12);     // 地形（Terrain）+ 精细碰撞（HighPolyCollider：石头、地面）；不打玩家 / 受击碰撞体

    /// 总开关（关着时不算、不写，骨停在最后一帧的样子）
    internal static bool Enabled = true;
    /// 这一帧 / 平均每帧花了多少毫秒（Late = 新路线衣服那一份，在 KeepProp 摆完骨之后算）
    internal static double LastMs, AvgMs, LateMs, LateAvgMs;

    static readonly Dictionary<string, SimFile> files = new(StringComparer.OrdinalIgnoreCase);
    static readonly List<Live> lives = new();
    static readonly HashSet<string> said = new();
    static bool attached;

    /// 一个角色的一个部位：计算、要读的骨、要写的骨、原点
    sealed class Live
    {
        public IntPtr Skeleton;
        public EBodyModelPart Part;
        public string Key;
        public SimRig Rig;
        public NVector3 Origin;
        public Transform Head;      // 地面从哪根骨往下找：头发 = 头，衣服 = 胯
        public readonly List<(Transform T, SimBone B)> Reads = new();
        public readonly List<(SimChain C, Transform[] T)> Writes = new();
        public readonly List<PivotT> Pivots = new();    // 挂点能整片转开的链（只改显示）
        public bool Awake = true;
        public SimMeshDef MeshDef;  // 这一部位的网格互让配置里有别的部位的链（长发要被大衣顶在外面）：换装时在整副骨架里找
        public bool After;          // 这一帧要排在别的部位后面算（要读它们显示出来的样子）
        public bool Late;           // 新路线：骨由 KeepProp 在渲染前回调里摆，物理要接在它后面算（不在 LateUpdate 里）
        public KeepProp.Who Who;    // 新路线：穿在谁身上（看不见的人不是每帧算，和摆骨同进同退）
    }

    /// 一个能转的挂点：哪条链、挂点骨、转之前 / 写进去的本地朝向、这一帧转过没有
    sealed class PivotT
    {
        public SimChain C;
        public Transform T;
        public Quaternion Base, Wrote;
        public bool On;
    }

    /// 挂骨前量好的（静止骨架上的东西，一挂上就跟着动画跑了，量不准了）
    internal sealed class Pending
    {
        public string Key, Part;
        public SimFile File;
        public SimPartDef Def;
        public SimFit Fit;
        public Dictionary<string, Transform> Rest;
        public float RestScale = 1f;
        public Vector3[] LocalA, LocalB;    // 躯干胶囊两端 / 盒子中心（A）相对静止副本那根骨的局部坐标
        public NQuaternion[] LocalQ;        // 盒子朝向相对那根骨
        public readonly Dictionary<string, Vector3> TipLocal = new();      // 链根骨名 → 末端虚拟点在最后那根骨里的局部坐标
        public readonly Dictionary<string, (NVector3 P, NQuaternion R)> Ar = new();    // 链根骨名 → 静止时挂点相对胯的位姿（SimMesh.RestBody）
        public readonly Dictionary<string, NVector3> Up = new();           // 链根骨名 → 静止时「上」在它里面的方向（SimParams.hang）
        public readonly Dictionary<string, NQuaternion> Rel = new();       // 开了 hang 的链：「链根骨名|要跟的骨」→ 静止时那根骨相对挂点的朝向（新路线的静止副本就是角色身上这副，换装时已经摆过姿势，到时再量就把那一刻转着头当成正的了）
        public readonly List<(string Bone, string To, float W, Vector3 Home, Vector3 Local)> Drives = new();     // 只跟位置的骨：静止时的局部位置、在 To 里的位置
    }

    /// 只跟位置的一根骨（KeepProp 每帧摆完骨后挪）
    internal sealed class BoneDrive
    {
        public Bone Self, Parent, To;
        public NVector3 Home, Local;
        public float W;

        /// 从原处往「钉在 To 上时的位置」挪 W 成，朝向不动
        internal void Apply()
        {
            if (!Self.Alive || !Parent.Alive || !To.Alive) return;
            var home = Parent.Point(Home);
            Self.SetPos(home + (To.Point(Local) - home) * W);
        }
    }

    // ───────────────────────── 启动 ─────────────────────────

    /// 读 sim 文件夹里每套服装的配置（文件名 = 模型名）
    internal static void Load(string dir)
    {
        if (!Directory.Exists(dir))
        {
            Plugin.L.LogInfo($"AstralDivide: no sim folder at {dir}; outfits have no physics.");
            return;
        }
        foreach (string file in Directory.GetFiles(dir, "*.json"))
        {
            try { files[Path.GetFileNameWithoutExtension(file)] = SimFile.Read(file); }
            catch (Exception e) { Plugin.L.LogError($"AstralDivide: could not read physics config {Path.GetFileName(file)}: {e.Message}"); }
        }
        Plugin.L.LogInfo($"AstralDivide: physics configs loaded for {files.Count} outfit(s) ({string.Join(", ", files.Keys)}).");
    }

    // ───────────────────────── 换装 ─────────────────────────

    /// 挂骨前：这个包（basti_head）有物理配置就在静止骨架上量拟合（头发骨 PMX ↔ 衣服模型）、躯干 / 部件碰撞体相对静止副本那根骨的位置
    internal static Pending Prepare(string key, Dictionary<string, Transform> rest)
    {
        try
        {
            int cut = key.LastIndexOf('_');
            if (cut <= 0 || FikaLink.Headless || !files.TryGetValue(key.Substring(0, cut), out SimFile file)) return null;
            string part = key.Substring(cut + 1);
            if (!file.parts.TryGetValue(part, out SimPartDef def) || def?.chains == null || def.chains.Count == 0) return null;
            var p = new Pending { Key = key, Part = part, File = file, Def = def, Rest = rest };
            p.Fit = Fit(def.fit, rest);
            if (!p.Fit.Usable || p.Fit.Rms > MaxFitRms)
            {
                Say($"AstralDivide: {key}: the physics bones do not line up with the outfit (fit rms {p.Fit.Rms * 1000f:0.0} mm over {p.Fit.Count} bones); no physics for it.");
                return null;
            }
            BodyLocals(p);
            TipLocals(p);
            DriveLocals(p);
            UpLocals(p);
            return p;
        }
        catch (Exception e) { Once.Error($"AstralDivide: preparing physics for {key} failed: {e}", "simprep:" + key); return null; }
    }

    /// 头发骨在 PMX 里的位置 → 衣服模型静止骨架里同名骨的世界位置
    static SimFit Fit(SimFitDef def, Dictionary<string, Transform> rest)
    {
        var src = new List<NVector3>();
        var dst = new List<NVector3>();
        if (def?.bones != null && def.pmx != null)
            for (int i = 0; i < def.bones.Length && i < def.pmx.Length; i++)
            {
                if (!rest.TryGetValue(def.bones[i], out Transform t) || t == null || def.pmx[i] == null || def.pmx[i].Length < 3) continue;
                src.Add(V(def.pmx[i]));
                dst.Add(N(t.position));
            }
        return SimFit.Solve(src, dst);
    }

    /// 躯干胶囊 / 部件盒子：PMX 位置 → 拟合到静止骨架的世界坐标 → 相对静止副本那根骨的局部坐标（四肢的不用，按身体骨那一段放）
    static void BodyLocals(Pending p)
    {
        int n = p.File.colliders.Count;
        p.LocalA = new Vector3[n];
        p.LocalB = new Vector3[n];
        p.LocalQ = new NQuaternion[n];
        for (int k = 0; k < n; k++)
        {
            SimColDef c = p.File.colliders[k];
            if (c == null || c.Limb || !p.Rest.TryGetValue(c.bone ?? "", out Transform node) || node == null) continue;
            if (c.Box)
            {
                p.LocalA[k] = node.InverseTransformPoint(U(p.Fit.Apply(V(c.pmxC))));
                NQuaternion q = c.pmxQ != null && c.pmxQ.Length >= 4 ? new NQuaternion(c.pmxQ[0], c.pmxQ[1], c.pmxQ[2], c.pmxQ[3]) : NQuaternion.Identity;
                p.LocalQ[k] = NQuaternion.Normalize(NQuaternion.Inverse(N(node.rotation)) * p.Fit.Rot * q);
            }
            else if (c.pmxA != null && c.pmxB != null)
            {
                p.LocalA[k] = node.InverseTransformPoint(U(p.Fit.Apply(V(c.pmxA))));
                p.LocalB[k] = node.InverseTransformPoint(U(p.Fit.Apply(V(c.pmxB))));
            }
        }
        if (p.Def.chains.Count > 0 && p.Rest.TryGetValue(p.Def.chains[0].attach ?? "", out Transform head) && head != null)
            p.RestScale = MathF.Max(1e-4f, MathF.Abs(head.lossyScale.x));
    }

    /// 末端虚拟点：PMX 位置 → 拟合到静止骨架 → 最后那根骨的局部坐标
    static void TipLocals(Pending p)
    {
        foreach (SimChainDef d in p.Def.chains)
            if (d != null && d.HasTip && d.bones.Length > 0 && p.Rest.TryGetValue(d.bones[^1], out Transform last) && last != null)
                p.TipLocal[d.bones[0]] = last.InverseTransformPoint(U(p.Fit.Apply(V(d.tip))));
    }

    /// 每条链根骨里「上」朝哪（PMX 的上 → 拟合到静止骨架 → 链根骨的局部）、开了 hang 的链要跟的骨静止时的相对朝向；都要在摆姿势之前量
    static void UpLocals(Pending p)
    {
        NVector3 up = NVector3.Transform(NVector3.UnitY, p.Fit.Rot);
        if (p.Rest.TryGetValue("Base HumanPelvis", out Transform rp) && rp != null)
        {
            NQuaternion inv = NQuaternion.Inverse(N(rp.rotation));
            foreach (SimChainDef d in p.Def.chains)
                if (d?.bones != null && d.bones.Length > 0 && p.Rest.TryGetValue(d.attach ?? "", out Transform ra) && ra != null)
                    p.Ar[d.bones[0]] = (NVector3.Transform(N(ra.position) - N(rp.position), inv), NQuaternion.Normalize(inv * N(ra.rotation)));
        }
        foreach (SimChainDef d in p.Def.chains)
            if (d?.bones != null && d.bones.Length > 0 && p.Rest.TryGetValue(d.bones[0], out Transform t) && t != null)
            {
                p.Up[d.bones[0]] = NVector3.Normalize(NVector3.Transform(up, NQuaternion.Inverse(N(t.rotation))));
                if (d.follow == null || d.Own == null || !d.Own.ContainsKey("hang") || !p.Rest.TryGetValue(d.attach ?? "", out Transform ra) || ra == null) continue;
                foreach (SimFollowDef f in d.follow)
                    if (f?.bone != null && p.Rest.TryGetValue(f.bone, out Transform rf) && rf != null)
                        p.Rel[d.bones[0] + "|" + f.bone] = NQuaternion.Normalize(NQuaternion.Inverse(N(ra.rotation)) * N(rf.rotation));
            }
    }

    /// 只跟位置的骨：静止时它的局部位置、它在 to 里的位置（挂骨前量）；找不到的跳过、报一次
    static void DriveLocals(Pending p)
    {
        if (p.Def.drive == null) return;
        foreach (SimDriveDef d in p.Def.drive)
        {
            if (d != null && p.Rest.TryGetValue(d.bone ?? "", out Transform b) && b != null && b.parent != null
                && p.Rest.TryGetValue(d.to ?? "", out Transform to) && to != null)
                p.Drives.Add((d.bone, d.to, Math.Clamp(d.w, 0f, 1f), b.localPosition, to.InverseTransformPoint(b.position)));
            else
                Say($"AstralDivide: {p.Key}: drive {d?.bone} -> {d?.to} has a bone the outfit does not have; skipped.");
        }
    }

    /// 这件衣服只跟位置的骨（按配置顺序，先父后子；KeepProp 换装时取）；没有 = 空
    internal static List<BoneDrive> Drives(Pending p, Dictionary<string, Transform> leaf)
    {
        var list = new List<BoneDrive>();
        if (p == null) return list;
        foreach (var d in p.Drives)
            if (Bone(leaf, d.Bone) is Transform b && b.parent != null && Bone(leaf, d.To) is Transform to)
                list.Add(new BoneDrive { Self = new(b), Parent = new(b.parent), To = new(to), Home = N(d.Home), Local = N(d.Local), W = d.W });
        return list;
    }

    /// 链根骨是不是被「只跟位置」挪着（它自己或上面某根骨在 drive 里）
    static bool Driven(Pending p, Dictionary<string, Transform> leaf, Transform root)
    {
        foreach (var d in p.Drives)
            if (Bone(leaf, d.Bone) is Transform b && root.IsChildOf(b)) return true;
        return false;
    }

    /// 挂骨后：建这一部位的物理（链从挂好的骨量静止形状，碰撞体挂到角色真正会动的骨上）。之前这副骨架这个部位的先拆掉。
    /// late = 新路线：leaf 是衣服自己的骨架（她自己的长短），每帧由 KeepProp 摆完骨后调 Tick(dt, true)
    internal static void Activate(Pending p, Skeleton skeleton, EBodyModelPart part, Dictionary<string, Transform> leaf, bool late = false)
    {
        if (p == null || skeleton == null) return;
        try
        {
            Remove(skeleton.Pointer, part);
            if (!leaf.TryGetValue("Base HumanPelvis", out Transform pelvis) || pelvis == null) return;
            var live = new Live { Skeleton = skeleton.Pointer, Part = part, Key = p.Key, Rig = new SimRig(), Origin = Round(N(pelvis.position)), Late = late, Who = late ? KeepProp.WhoOf(skeleton.Pointer) : null };
            var bones = new Dictionary<IntPtr, SimBone>();
            SimBone Read(Transform t) => t == null ? null : bones.TryGetValue(t.Pointer, out SimBone b) ? b : Add(live, bones, t);
            live.Rig.Pelvis = Read(pelvis);
            live.Rig.Root = Read(pelvis.root);      // 角色根：局里跟着人走、角色页原地转身不动（Reads[0] 必须还是胯，Refresh / 远近判断用它）
            live.Head = part == EBodyModelPart.Head ? Bone(leaf, p.Def.chains[0].attach) : pelvis;
            float scaleFix = ScaleFix(p, leaf);
            Colliders(p, live, leaf, Read, scaleFix);
            if (!Chains(p, live, leaf, Read, scaleFix)) return;
            Refresh(live);
            live.Rig.MeasureThin();     // 埋在大腿里的节碰多细：按这一刻（骨刚读进来）量
            Relink(live.Skeleton, live);    // 先找好里层（ResetAll 要按原形记里层）
            live.Rig.ResetAll();
            lives.Add(live);
            Attach();
            Say($"AstralDivide: {p.Key}: physics on ({live.Writes.Count} chains, {live.Rig.Cols.Count} colliders, fit rms {p.Fit.Rms * 1000f:0.0} mm, {p.Fit.Scale * scaleFix:0.0000} m/unit).");
        }
        catch (Exception e) { Once.Error($"AstralDivide: building physics for {p.Key} failed: {e}", "simact:" + p.Key); }
    }

    static SimBone Add(Live live, Dictionary<IntPtr, SimBone> bones, Transform t)
    {
        var b = new SimBone();
        bones[t.Pointer] = b;
        live.Reads.Add((t, b));
        return b;
    }

    /// 角色骨架和衣服静止骨架的缩放差（按挂点那根骨量；一般是 1）
    static float ScaleFix(Pending p, Dictionary<string, Transform> leaf)
    {
        Transform live = Bone(leaf, p.Def.chains[0].attach);
        if (live == null) return 1f;
        float a = MathF.Abs(live.lossyScale.x);
        return a > 1e-4f ? a / p.RestScale : 1f;
    }

    /// 碰撞体：躯干胶囊 / 部件盒子挂在同名的角色骨上（局部坐标 × 角色骨的缩放），四肢胶囊放在角色骨那一段上；找不到骨的留着当摆设（Live = false）
    static void Colliders(Pending p, Live live, Dictionary<string, Transform> leaf, Func<Transform, SimBone> read, float scaleFix)
    {
        float unit = p.Fit.Scale * scaleFix;
        for (int k = 0; k < p.File.colliders.Count; k++)
        {
            SimColDef d = p.File.colliders[k];
            var col = new SimCol { Radius = (d?.radius ?? 0f) * unit, Soft = d?.soft ?? false };
            if (d != null) col.Mark(d.Limb, d.from, d.bone);       // 裙子模式：腿上的 / 躯干上的
            if (d != null && d.Limb)
            {
                col.From = read(Bone(leaf, d.from));
                col.To = read(Bone(leaf, d.to));
                col.T0 = d.t0;
                col.T1 = d.t1;
                if (col.From == null || col.To == null) col.From = col.To = null;
            }
            else if (d != null && Bone(leaf, d.bone) is Transform t)
            {
                float s = MathF.Abs(t.lossyScale.x);
                col.Bone = read(t);
                col.Box = d.Box;
                if (col.Box)
                {
                    col.LocalC = N(p.LocalA[k]) * s;
                    col.LocalQ = p.LocalQ[k];
                    col.Half = V(d.pmxHalf) * unit;
                }
                else
                {
                    col.LocalA = N(p.LocalA[k]) * s;
                    col.LocalB = N(p.LocalB[k]) * s;
                }
            }
            live.Rig.Cols.Add(col);
        }
    }

    static Transform Bone(Dictionary<string, Transform> leaf, string name) =>
        !string.IsNullOrEmpty(name) && leaf.TryGetValue(name, out Transform t) && t != null ? t : null;

    /// 链：骨已经挂好（静止关系），按现在的位姿量形状；顶层链挂在角色的挂点骨上，分叉的挂在父链那根骨上
    static bool Chains(Pending p, Live live, Dictionary<string, Transform> leaf, Func<Transform, SimBone> read, float scaleFix)
    {
        SimParams prm = (p.Def.Params ?? new SimParams()).Copy();
        prm.Clamp();
        Transform pel = Bone(leaf, "Base HumanPelvis");
        var anchors = new Dictionary<SimChain, Transform>();       // 顶层链的挂点骨
        foreach ((SimChainDef d, SimChain c) in SimBuild.Chains(p.Def, p.Fit.Scale * scaleFix, prm))
        {
            int real = d.bones.Length;
            var ts = new Transform[c.N];
            for (int i = 0; i < real; i++)
                if (!p.Rest.TryGetValue(c.Names[i], out ts[i]) || ts[i] == null) { ts = null; break; }
            if (ts == null || (d.HasTip && !p.TipLocal.ContainsKey(d.bones[0]))) continue;
            Transform refT = c.Parent == null ? Bone(leaf, d.attach) : live.Writes.Find(w => w.C == c.Parent).T?[c.ParentAt];
            if (refT == null) continue;
            if (c.Parent == null) c.Anchor = read(refT);
            if (c.Parent == null) anchors[c] = refT;
            if (c.Parent == null && Driven(p, leaf, ts[0])) c.RootBone = read(ts[0]);
            if (c.Parent == null && d.follow != null && d.follow.Count > 0) Follow(c, d, p, leaf, read);
            Pose(ts, live.Origin, out NVector3[] wp, out NQuaternion[] wr);
            if (d.HasTip)
            {
                Transform last = ts[real - 1];
                wp[real] = N(last.TransformPoint(p.TipLocal[d.bones[0]])) - live.Origin;
                wr[real] = wr[real - 1];
            }
            c.Init(wp, wr, N(refT.position) - live.Origin, N(refT.rotation));      // 站直的「上」按这一刻的姿势（角色页 / 开局都站着；⚠️ 别用衣服静止骨架，它在游戏里是横着放的，实测差 100°）
            if (p.Up.TryGetValue(d.bones[0], out NVector3 upHang)) c.SetUp(upHang);
            if (c.Parent == null && p.Ar.TryGetValue(d.bones[0], out var ar)) { c.HasAr = true; c.ArP = ar.P * scaleFix; c.ArR = ar.R; }
            c.Rig = live.Rig;
            if (pel != null) c.LayerFrame(N(pel.position) - live.Origin, N(pel.rotation));     // 当里层时方向按胯量（挂胸口的白裙）
            SimBuild.CheckHits(c, live.Rig.Cols.Count);
            live.Rig.Chains.Add(c);
            live.Writes.Add((c, ts));
        }
        SimBuild.MeasureLinks(live.Rig.Chains);     // 横着连：站好时的间距按这一刻（同上面量形状）
        live.Rig.Mesh = SimBuild.Mesh(p.Def.mesh, live.Rig.Chains);     // 衣服互穿（只改显示；没配 / 链不全 = null）
        if (live.Rig.Mesh == null) live.MeshDef = p.Def.mesh;           // 链不全 = 要别的部位的，Relink 里在整副骨架上找
        PivotAnchors(live, anchors);
        return live.Writes.Count > 0;
    }

    /// 配置里能整片转开的链（每一遍都看，W 的在第 3 遍），只认挂点是衣服自己的骨（不是角色身上的 Base Human 骨，别的东西也挂在那上面）、链根没被「只跟位置」挪着的
    static void PivotAnchors(Live live, Dictionary<SimChain, Transform> anchors)
    {
        for (SimMesh m = live.Rig.Mesh; m != null; m = m.Next)
        {
            if (m.Pivot == null) continue;
            var ok = new List<int>();
            foreach (int k in m.Pivot)
            {
                SimChain c = m.Chains[k];
                if (!anchors.TryGetValue(c, out Transform t) || t == null || t.name.StartsWith("Base Human") || c.RootBone != null) continue;
                ok.Add(k);
                live.Pivots.Add(new PivotT { C = c, T = t });
            }
            m.Pivot = ok.Count > 0 ? ok.ToArray() : null;
        }
    }

    /// 裙子跟大腿：要跟的角色骨（每帧读位姿）+ 衣服静止骨架里它相对挂点的朝向；静止骨架或角色身上找不到的那根不跟
    static void Follow(SimChain c, SimChainDef d, Pending p, Dictionary<string, Transform> leaf, Func<Transform, SimBone> read)
    {
        int n = d.follow.Count;
        c.Follow = new SimBone[n];
        c.FollowW = new float[n];
        c.FollowRel0 = new NQuaternion[n];
        if (!p.Rest.TryGetValue(d.attach ?? "", out Transform ra) || ra == null) return;
        for (int k = 0; k < n; k++)
        {
            SimFollowDef f = d.follow[k];
            if (f == null || !p.Rest.TryGetValue(f.bone ?? "", out Transform rf) || rf == null || Bone(leaf, f.bone) is not Transform t) continue;
            c.Follow[k] = read(t);
            c.FollowW[k] = Math.Clamp(f.w, 0f, 1f);
            c.FollowRel0[k] = p.Rel.TryGetValue(d.bones[0] + "|" + f.bone, out NQuaternion rel) ? rel : NQuaternion.Normalize(NQuaternion.Inverse(N(ra.rotation)) * N(rf.rotation));
        }
    }

    static void Pose(Transform[] ts, NVector3 origin, out NVector3[] wp, out NQuaternion[] wr)
    {
        wp = new NVector3[ts.Length];
        wr = new NQuaternion[ts.Length];
        for (int i = 0; i < ts.Length && ts[i] != null; i++)
        {
            wp[i] = N(ts[i].position) - origin;
            wr[i] = N(ts[i].rotation);
        }
    }

    /// 这副骨架这个部位的物理拆掉（换装前、换下来时）
    internal static void Remove(IntPtr skeleton, EBodyModelPart part)
    {
        if (lives.RemoveAll(l => l.Skeleton == skeleton && l.Part == part) > 0) Relink(skeleton);
    }

    /// 里层顶外层：同一副骨架上所有部位的链放在一起（extra = 正在建、还没进名单的那份），外层按名字找里层
    /// （编绳 / 徽章在上衣那份、百褶裙在下装那份）；部位换上 / 拆掉就重找
    static void Relink(IntPtr skeleton, Live extra = null)
    {
        var group = lives.FindAll(l => l.Skeleton == skeleton);
        if (extra != null) group.Add(extra);
        var pool = new List<SimChain>();
        foreach (Live l in group) pool.AddRange(l.Rig.Chains);
        foreach (Live l in group) SimBuild.ResolveLayers(l.Rig.Chains, pool);
        foreach (Live l in group) if (l.MeshDef != null) FarMesh(l, pool);
    }

    /// 长发被大衣顶在外面：互让的链在别的部位（上衣）那份物理里，整副骨架上找齐了才做；上衣换掉 / 拆掉就停
    static void FarMesh(Live l, List<SimChain> pool)
    {
        l.Rig.Mesh?.Off();
        l.Rig.Mesh = SimBuild.Mesh(l.MeshDef, pool);
        l.After = l.Rig.Mesh != null;
        l.Rig.World = l.Origin;
        l.Rig.Mesh?.Init(l.Rig);
    }

    /// 这副骨架的物理全拆（角色销毁）
    internal static void RemoveAll(IntPtr skeleton) => lives.RemoveAll(l => l.Skeleton == skeleton);

    // ───────────────────────── 每帧 ─────────────────────────

    /// 挂每帧的驱动（第一次有物理时）
    static void Attach()
    {
        if (attached) return;
        attached = true;
        try
        {
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<SimTicker>()) ClassInjector.RegisterTypeInIl2Cpp<SimTicker>();
            var go = new GameObject("AstralDivide physics");
            go.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<SimTicker>();
        }
        catch (Exception e) { Plugin.L.LogError("AstralDivide: could not attach the physics ticker, hair will not move: " + e.GetBaseException().Message); }
    }

    /// 每帧一次（动画摆完骨之后）：剔除远的 → 读骨、地面 → 算 → 写骨。late = false 是 LateUpdate 那一遍（老路线），true 是 KeepProp 摆完骨那一遍（新路线）
    internal static void Tick(float dt, bool late)
    {
        if (!Enabled || lives.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        bool measurable = RaidCamera(out Vector3 cam);
        for (int turn = 0; turn < 2; turn++)        // 要读别的部位显示的（After）放第二轮
        for (int i = lives.Count - 1; i >= 0; i--)
        {
            Live l = lives[i];
            if (l.Late != late || l.After != (turn == 1)) continue;
            if (l.Who != null && !l.Who.Now) continue;      // 看不见的人这一帧歇着（骨也没摆）
            if (!Alive(l)) { lives.RemoveAt(i); Relink(l.Skeleton); i = Math.Min(i, lives.Count); continue; }
            if (!Near(l, measurable, cam)) continue;
            Refresh(l);
            Ground(l);
            l.Rig.Tick(l.Who?.Dt ?? dt);
            Write(l);
        }
        double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        if (late)
        {
            LateMs = ms;
            LateAvgMs += (ms - LateAvgMs) * 0.02;
        }
        else
        {
            LastMs = ms;
            AvgMs += (ms - AvgMs) * 0.02;
        }
    }

    /// 骨还在（换装 / 销毁会把链连同骨一起拆掉，正常情况 Remove 已经先拆了物理，这里兜底）
    static bool Alive(Live l)
    {
        foreach ((SimChain _, Transform[] ts) in l.Writes)
            if (ts[0] == null) return false;
        return l.Reads.Count > 0 && l.Reads[0].T != null;
    }

    /// 离战局相机 30 米以内才算；走远了停、走回来先回原形
    static bool Near(Live l, bool measurable, Vector3 cam)
    {
        bool near = !measurable || (l.Reads[0].T.position - cam).sqrMagnitude < CullRange * CullRange;
        if (near && !l.Awake)
        {
            Refresh(l);
            l.Rig.ResetAll();
        }
        l.Awake = near;
        return near;
    }

    static bool RaidCamera(out Vector3 position)
    {
        position = default;
        if (!Singleton<GameWorld>.Instantiated || !CameraManager.Exist) return false;
        Camera cam = CameraManager.Instance.Camera;
        if (cam == null) return false;
        position = cam.transform.position;
        return true;
    }

    /// 读这一部位要用的身体骨（挂点、碰撞体、胯），换成以人物为原点；人走远了先把原点挪过去
    static void Refresh(Live l)
    {
        Unpivot(l);
        NVector3 pelvis = N(l.Reads[0].T.position) - l.Origin;
        if (pelvis.LengthSquared() > Recenter * Recenter)
        {
            NVector3 d = Round(pelvis);
            l.Origin += d;
            l.Rig.Shift(d);
        }
        l.Rig.World = l.Origin;
        foreach ((Transform t, SimBone b) in l.Reads)
        {
            b.Ok = t != null;
            if (!b.Ok) continue;
            b.P = N(t.position) - l.Origin;
            b.R = N(t.rotation);
        }
    }

    /// 身子底下的面（地形、石头、家具）当平面给头发 / 衣服碰；打不到就不碰。
    /// 头发从头往下找、衣服从胯往下找（以前衣服从第一条链挂的那根骨找：OTs-14 是右前臂，躺下时手伸到搁板下面，搁板成了「地面」、把胸口顶上去）
    static void Ground(Live l)
    {
        l.Rig.GroundOn = false;
        if (l.Head == null) return;
        Vector3 from = l.Head.position;
        float reach = l.Part == EBodyModelPart.Head ? HairReach : 0f;
        if (!Under(from, reach, out Vector3 p, out Vector3 n, out bool soil)) return;
        l.Rig.GroundOn = true;
        l.Rig.GroundP = N(p) - l.Origin;
        l.Rig.GroundN = from.y - p.y < reach ? HairGround(p, n, soil, l.Reads[0].T.position) : NVector3.Normalize(N(n));
    }

    /// 从这一点往下找面：先从上方 60 厘米开始（头陷进石头一点也找得到），打到的比这一点还高 GroundOver = 头顶上的东西，再从这一点自己往下找；家具 / 石头的边角当平的。
    /// soil = 是地形：要进两趟引擎才知道，面太陡或者离这一点不到 reach 米（用得着）才问
    static bool Under(Vector3 from, float reach, out Vector3 p, out Vector3 n, out bool soil)
    {
        p = n = default;
        soil = false;
        if (!Physics.Raycast(from + Vector3.up * GroundUp, Vector3.down, out RaycastHit hit, GroundUp + GroundDown, GroundMask, QueryTriggerInteraction.Ignore)) return false;
        if (hit.point.y > from.y + GroundOver && !Physics.Raycast(from, Vector3.down, out hit, GroundDown, GroundMask, QueryTriggerInteraction.Ignore)) return false;
        p = hit.point;
        n = hit.normal;
        bool steep = n.y < GroundFlat;
        soil = (steep || from.y - p.y < reach) && hit.collider.gameObject.layer == Terrain;
        if (steep && !soil) n = Vector3.up;
        return true;
    }

    /// 头发碰的面朝哪：家具 / 石头先当平的（面上每块小三角朝向不一样，照它来一呼吸就换一块，头发跟着掀），地形照它自己的坡；躺 / 趴着再连上胯下面那一点
    static NVector3 HairGround(Vector3 p, Vector3 n, bool soil, Vector3 hip)
    {
        NVector3 own = soil ? NVector3.Normalize(N(n)) : NVector3.UnitY;
        float dx = hip.x - p.x, dz = hip.z - p.z;
        if (dx * dx + dz * dz <= SimRig.LieFrom * SimRig.LieFrom || !Under(hip, 0f, out Vector3 q, out _, out _)) return own;
        return SimRig.LieGround(N(p), own, N(q));
    }

    /// 写回：每根骨只写朝向（骨长不变，位置跟着父骨走 —— 写世界位置会把舍入误差一节节累加成抖）；分叉的链根挂在头上，另写位置
    static void Write(Live l)
    {
        Pivot(l);
        foreach ((SimChain c, Transform[] ts) in l.Writes)
        {
            if (!c.Live) continue;
            bool sh = c.Shown;      // 衣服互穿：这一帧显示的和物理不一样（被里层顶出去 / 父链被顶出去）
            if ((c.Parent != null || c.RootFree) && ts[0] != null) ts[0].position = U((sh ? c.ShowX[0] : c.X[0]) + l.Origin);
            for (int i = 0; i < c.N; i++)
            {
                Transform t = ts[i];
                if (t == null) break;
                t.rotation = U(sh ? c.ShowR[i] : c.Rot[i]);
            }
        }
    }

    /// 这一帧要整片转开的挂点先写（链上的骨写的是世界朝向，挂点后写会把它们带歪）；记下写之前 / 写进去的本地朝向，下一帧读骨前还原
    static void Pivot(Live l)
    {
        foreach (PivotT p in l.Pivots)
        {
            if (p.T == null || !p.C.Live || !p.C.PivOn || p.C.Anchor == null) continue;
            p.Base = p.T.localRotation;
            p.T.rotation = U(NQuaternion.Normalize(p.C.PivR * p.C.Anchor.R));
            p.Wrote = p.T.localRotation;
            p.On = true;
        }
    }

    /// 读骨前：上一帧转过的挂点，没被别人动过就还原成转之前的本地朝向（物理读的永远是没转的挂点；KeepProp / 动画都不碰这根衣服骨，不还原就越转越歪）
    static void Unpivot(Live l)
    {
        foreach (PivotT p in l.Pivots)
        {
            if (!p.On) continue;
            p.On = false;
            if (p.T != null && p.T.localRotation == p.Wrote) p.T.localRotation = p.Base;
        }
    }

    /// 头像卡片拍照前：root 底下的物理按这一刻的姿势从原形一口气算 seconds 秒、写回骨（头发垂好再拍）
    internal static void Settle(Transform root, float seconds)
    {
        if (root == null || lives.Count == 0) return;
        int steps = Math.Clamp((int)(seconds * 60f), 1, 600), n = 0;
        for (int turn = 0; turn < 2; turn++)
        foreach (Live l in lives)
        {
            if (l.After != (turn == 1) || !Alive(l) || !l.Reads[0].T.IsChildOf(root)) continue;
            Refresh(l);
            l.Rig.GroundOn = false;
            l.Rig.ResetAll();
            for (int i = 0; i < steps; i++) l.Rig.Tick(1f / 60f);
            Write(l);
            n++;
        }
        if (n > 0) Say($"AstralDivide: head cards: hair settled ({seconds:0.#} s) before the photo.");
    }

    // ───────────────────────── 调试 ─────────────────────────

    /// 现场换手感（调试用）：key = 包名，chain = 链根骨名开头（空 = 全部）；返回改了几条
    internal static int SetParams(string key, SimParams p, string chain = null)
    {
        p.Clamp();
        int n = 0;
        foreach (Live l in lives)
            if (string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase))
                foreach (SimChain c in l.Rig.Chains)
                    if (string.IsNullOrEmpty(chain) || c.Names[0].StartsWith(chain, StringComparison.OrdinalIgnoreCase)) { c.P = p.Copy(); n++; }
        return n;
    }

    /// 现在有哪些物理在算（调试看）
    internal static string Describe()
    {
        var parts = new List<string>();
        foreach (Live l in lives) parts.Add($"{l.Key}@{l.Part}{(l.Late ? "(late)" : "")}{(l.Awake ? "" : "(asleep)")}: {l.Writes.Count} chains, {l.Rig.Cols.Count} cols, ground {l.Rig.GroundOn}");
        return $"enabled {Enabled}, {lives.Count} live, last {LastMs:0.000} ms, avg {AvgMs:0.000} ms, late last {LateMs:0.000} ms, avg {LateAvgMs:0.000} ms; " + string.Join("; ", parts);
    }

    static void Say(string message)
    {
        if (said.Add(message)) Plugin.L.LogInfo(message);
    }

    static NVector3 Round(NVector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));
    static NVector3 V(float[] a) => new(a[0], a[1], a[2]);
    static NVector3 N(Vector3 v) => new(v.x, v.y, v.z);
    static NQuaternion N(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 U(NVector3 v) => new(v.X, v.Y, v.Z);
    static Quaternion U(NQuaternion q) => new(q.X, q.Y, q.Z, q.W);
}

/// 每帧驱动新物理的常驻脚本（构造函数必须接指针传给基类：Il2CppInterop 注入的 MonoBehaviour 的规矩）
public sealed class SimTicker : MonoBehaviour
{
    public SimTicker(IntPtr ptr) : base(ptr) { }

    static bool failed;

    public void LateUpdate()
    {
        try { SimLive.Tick(Time.deltaTime, late: false); }
        catch (Exception e)
        {
            if (failed) return;
            failed = true;
            Plugin.L.LogError("AstralDivide: physics tick failed (logged once): " + e);
        }
    }
}
