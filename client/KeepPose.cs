using System;
using System.Collections.Generic;
using EFT;
using NVector3 = System.Numerics.Vector3;

namespace AstralDivide.Client;

/// 转接层每帧跑的那一半：把她自己的骨架按官方骨架摆好（登记、量静止数据在 KeepProp.cs）。
/// ⚠️ 这里每帧要算几千次，只许用 Bone / Calc / System.Numerics；写成 UnityEngine 的向量运算，每一次加减都会在游戏内存里留垃圾（见 Bone）。
static partial class KeepProp
{
    /// 一条腿：她的 / 官方的 大腿根、膝、踝、（脚趾）；鞋底偏移（脚骨里的局部坐标：她的 / 官方的「脚踝 → 脚踝正下方地面」）
    sealed class Leg
    {
        public Bone Hip, Knee, Foot, OffHip, OffKnee, OffFoot;
        public NVector3 SoleC, SoleO;
        public (Bone Own, Bone Off)[] Ends;
    }

    /// 一条手臂：她的 / 官方的 大臂、肘、手腕；Ends = 手掌 + 15 个指节（[0] 是手掌）；Collar = 她的锁骨，Below = 锁骨下面所有要照抄朝向的骨（先父后子）；
    /// Links = 大臂往下到手腕每一节静止时的局部位置（拉长胳膊用），Longer = 上一帧拉长过
    sealed class Arm
    {
        public Bone Upper, Fore, Palm, OffUpper, OffFore, OffPalm, Collar;
        public (Bone Own, Bone Off)[] Ends, Below;
        public (Bone T, NVector3 Home)[] Links;
        public bool Longer;
    }

    /// 一个角色身上一件新路线的衣服（一个部位一份，各摆各的骨架）
    sealed class Live
    {
        public IntPtr Skeleton;
        public EBodyModelPart Part;
        public string Key;
        public Who Who;                            // 穿在谁身上（这一帧算不算由它定）
        public Drawn[] Skins;                      // 这件衣服的网格（每档 LOD 一张）
        public Bone Pelvis, OffPelvis, Neck, OffNeck;
        public (Bone Own, Bone Off)[] Pairs;
        public Leg[] Legs;
        public Arm[] Arms;
        public NVector3 HipMid;
        public float K;
        public List<SimLive.BoneDrive> Drives;      // 物理配置里只跟位置的骨（摆完骨最后挪）
        public LegFix.Leg[] LegFixes;               // 少前 2 膝盖辅助骨（legfix\<包名>.json；没有表 = null）
    }

    static void Solve(Live l)
    {
        Copy(l.Pairs);
        PlacePelvis(l);
        Anchor(l);
        foreach (var leg in l.Legs)
        {
            var target = OffSole(leg) - Calc.Turn(leg.OffFoot.Rot, leg.SoleC);
            TwoBone(leg.Hip, leg.Knee, leg.Foot, target, Pole(leg.OffHip.Pos, leg.OffKnee.Pos, leg.OffFoot.Pos));
            Copy(leg.Ends);
        }
        LegFix.Apply(l.LegFixes);       // 腿摆好了：膝盖辅助骨照膝弯摆
        foreach (var arm in l.Arms)
        {
            var big = arm.OffPalm.Scale * HandScale;
            arm.Palm.SetScale(big);     // 先放大手，指节位置才对
            var target = FitTarget(arm);
            Reach(arm, target);
            TwoBone(arm.Upper, arm.Fore, arm.Palm, target, Pole(arm.OffUpper.Pos, arm.OffFore.Pos, arm.OffPalm.Pos));
            Copy(arm.Ends);
            arm.Palm.SetScale(big);
        }
        if (l.Drives != null)
            foreach (var d in l.Drives) d.Apply();
    }

    /// 手腕该在哪：让她 15 个指节的中心和官方 15 个指节的中心重合（在官方手掌坐标里、按这一帧的手形算）——
    /// 她的手指短，钉某一个点手指包不住按大手放的握把
    static NVector3 FitTarget(Arm arm)
    {
        int n = arm.Ends.Length - 1;
        var offPalm = arm.OffPalm.Pos;
        if (n <= 0) return offPalm;
        var rot = arm.OffPalm.Rot;
        var inv = Calc.Inverse(rot);
        var palm = arm.Palm.Pos;
        NVector3 sum = default;
        for (int i = 1; i <= n; i++)
        {
            var (own, off) = arm.Ends[i];
            sum += Calc.Turn(inv, off.Pos - offPalm) - Calc.Turn(inv, own.Pos - palm);
        }
        return offPalm + Calc.Turn(rot, Calc.Div(sum, n));
    }

    /// 胳膊伸直也够不着 target：肩膀绕锁骨根往那边转（够了就停，最多 ShoulderMax），还差就把上臂、前臂匀着拉长（最多 StretchMax）；够得着时一点不动
    static void Reach(Arm a, NVector3 target)
    {
        if (a.Longer)
            foreach (var (t, home) in a.Links) t.SetLocal(home);
        a.Longer = false;
        NVector3 upper = a.Upper.Pos, fore = a.Fore.Pos;
        float reach = (Calc.Len(fore - upper) + Calc.Len(a.Palm.Pos - fore)) * ReachFull;
        if (a.Links.Length == 0 || reach < 1e-3f || Calc.Len(target - upper) <= reach) return;
        var collar = a.Collar.Pos;
        NVector3 v = upper - collar, w = target - collar;
        if (Calc.Sq(v) > 1e-6f)
        {
            float cos = (Calc.Sq(w) + Calc.Sq(v) - reach * reach) / (2f * Calc.Len(w) * Calc.Len(v));      // 肩膀转到离 target 正好 reach 时，它和「锁骨根 → target」夹几度
            float deg = Calc.Angle(v, w) - (cos >= 1f ? 0f : (float)Math.Acos(Math.Max(cos, -1f)) * 57.29578f);
            a.Collar.SetRot(Calc.Mul(Calc.Axis(Calc.Clamp(deg, 0f, ShoulderMax), Calc.Cross(v, w)), a.Collar.Rot));
            Copy(a.Below);      // 胳膊和手的朝向还是照抄官方的
            a.Palm.SetScale(a.OffPalm.Scale * HandScale);
        }
        float k = Math.Min(Calc.Len(target - a.Upper.Pos) / reach, 1f + StretchMax);
        if (k <= 1f) return;
        foreach (var (t, home) in a.Links) t.SetLocal(home * k);
        a.Longer = true;
    }

    /// 照抄世界朝向 + 局部缩放（游戏把官方骨缩成 0 来藏东西时她的也跟着藏）
    static void Copy((Bone Own, Bone Off)[] pairs)
    {
        foreach (var (own, off) in pairs)
        {
            own.SetRot(off.Rot);
            own.SetScale(off.Scale);
        }
    }

    /// 两只脚鞋底中点为基准，官方两胯中点的位置按腿长比例放大 → 她的两胯中点 → 她的胯骨位置
    static void PlacePelvis(Live l)
    {
        var sole = (OffSole(l.Legs[0]) + OffSole(l.Legs[1])) * 0.5f;
        var hips = (l.Legs[0].OffHip.Pos + l.Legs[1].OffHip.Pos) * 0.5f;
        l.Pelvis.SetPos(sole + (hips - sole) * l.K - Calc.Turn(l.Pelvis.Rot, l.HipMid));
    }

    static NVector3 OffSole(Leg leg) => leg.OffFoot.Pos + Calc.Turn(leg.OffFoot.Rot, leg.SoleO);

    /// 混穿衔接：上衣的胯放到下装的胯上（下装不是新路线 = 官方的胯）；头整副平移到脖子对上上衣的脖子（上衣不是新路线 = 官方的脖子）。
    /// 同一套的三件骨架一样，挪动量是 0
    static void Anchor(Live l)
    {
        if (l.Part == EBodyModelPart.Body)
        {
            var feet = Find(l.Skeleton, EBodyModelPart.Feet);
            l.Pelvis.SetPos(feet != null ? feet.Pelvis.Pos : l.OffPelvis.Pos);
        }
        else if (l.Part == EBodyModelPart.Head)
        {
            var body = Find(l.Skeleton, EBodyModelPart.Body);
            l.Pelvis.SetPos(l.Pelvis.Pos + ((body != null ? body.Neck.Pos : l.OffNeck.Pos) - l.Neck.Pos));
        }
    }

    static Live Find(IntPtr skeleton, EBodyModelPart part)
    {
        foreach (var x in lives)
            if (x.Skeleton == skeleton && x.Part == part && x.Pelvis.Alive) return x;
        return null;
    }

    /// 肢体弯的方向：中间关节离「根 → 末端」连线往哪边偏
    static NVector3 Pole(NVector3 a, NVector3 b, NVector3 c)
    {
        var axis = c - a;
        return b - (a + Calc.Project(b - a, axis));
    }

    /// 两节 IK：根骨转到让中间关节落在该在的地方，中间骨转到让末端落在目标（够不着就伸直指向目标）
    static void TwoBone(Bone a, Bone b, Bone c, NVector3 target, NVector3 pole)
    {
        NVector3 pa = a.Pos, pb = b.Pos, pc = c.Pos;
        float la = Calc.Len(pb - pa), lb = Calc.Len(pc - pb);
        var toT = target - pa;
        if (la < 1e-4f || lb < 1e-4f || Calc.Sq(toT) < 1e-8f) return;
        float d = Calc.Clamp(Calc.Len(toT), Math.Abs(la - lb) + 1e-4f, la + lb - 1e-4f);
        var dir = Calc.Norm(toT);
        var side = Calc.OnPlane(pole, dir);
        if (Calc.Sq(side) < 1e-8f) side = Calc.OnPlane(pb - pa, dir);
        if (Calc.Sq(side) < 1e-8f) return;
        side = Calc.Norm(side);
        float cos = Calc.Clamp((la * la + d * d - lb * lb) / (2f * la * d), -1f, 1f);
        var mid = pa + dir * (la * cos) + side * (la * (float)Math.Sqrt(1f - cos * cos));
        a.SetRot(Calc.Mul(Calc.FromTo(pb - pa, mid - pa), a.Rot));
        pb = b.Pos;
        b.SetRot(Calc.Mul(Calc.FromTo(c.Pos - pb, pa + dir * d - pb), b.Rot));
    }
}
