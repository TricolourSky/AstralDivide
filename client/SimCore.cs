using System;
using System.Collections.Generic;
using System.Numerics;

namespace AstralDivide.Client;

// 物理的计算核心：只用 System.Numerics、不碰游戏，可以单独拿出来测；接游戏的那一半在 SimLive。
// 一个角色一份 SimRig：外面每帧把要读的骨（挂点、碰撞体、胯）按「以人物为原点」的坐标填进 SimBone，调 Tick，再把每根骨算出来的朝向写回去。
// 头发是绳子式（自然下垂，碰到身体和部件有互动）：Müller 2012 的 Follow-The-Leader + 阻尼修正 ——
// 重力往下拉、每节长度不变、发根附近一根温和的弹簧留一点造型、碰身体 / 衣服部件 / 地面（推开不弹、贴着滑带摩擦）。
// 可以按链「保持发型」（隐式弹簧往原形拉，上硬下软）；头发「感觉到」的加速度有上限（突然甩视角也不乱）。

/// 一组手感（头发一组；以后衣服按层各一组）
sealed class SimParams
{
    public float gravity = 9.8f;        // 重力（m/s²）
    public float air = 2.5f;            // 空气阻力（每秒，按世界算：跑起来等于迎风，大了会把头发吹平）
    public float damping = 8f;          // 跟上一节的相对速度每秒衰减多少（只消晃、不把头发往后吹）
    public float shapeHz = 3f;          // 发根附近往原形拉的弹簧频率（Hz；0 = 纯绳子）
    public float shapeFrac = 0.2f;      // 链上前百分之多少的节有这根弹簧（往梢渐弱到 0）
    public float s = 0.9f;              // Follow-The-Leader 的阻尼修正（论文 0.9：不加长链会一直甩）
    public float push = 20f;            // 陷进碰撞体时每秒最多推出多少米（推开那份不算速度，不会弹；只防极端情况一下挪太远）
    public float friction = 0.3f;       // 贴着身体滑时每小步去掉多少切向速度
    public float ground = 0.01f;        // 离地面至少留多少米
    public float hold = 0f;             // 保持发型的弹簧频率（Hz，链根；0 = 不保持）
    public float holdTip = 0.3f;        // 保持发型：发梢还剩几成硬
    public float holdZeta = 1f;         // 保持发型的阻尼比
    public float maxAccel = 0f;         // 头发最多「感觉到」多大的加速度（m/s²；0 = 不限）
    // 三色分段（蓝硬 / 橙中 / 红软）：保持发型按链长分三段，蓝 = hold，交界平滑；zoneBlue = 0 不分段（照旧 hold 往梢线性降到 holdTip 成）
    public float zoneBlue = 0f;         // 蓝到链长的几成为止
    public float zoneOrange = 0f;       // 橙到几成为止（1 = 没有红）
    public float holdOrange = 0f;       // 橙那段保持发型的频率（Hz）
    public float holdRed = 0f;          // 红那段保持发型的频率（Hz）
    public float zoneBlend = 0.08f;     // 段和段之间平滑过渡多宽（链长的几成）
    public float lay = 0f;              // >0 = 发型往地面里扎的那几节改成贴着地面、按原长铺平；仰躺时从发根垂到地面、顺着身体两侧铺开，趴着铺在背上；0 = 不做
    public float layGap = 0.02f;        // 趴着铺在背上时发根 / 发梢的骨线离身体的碰撞面多少米（整束头发有厚度，不垫高会有半束埋进背里）
    public float layLane = 0.05f;       // 趴着铺在背上时离脊椎多远（米）：背后好几束长发的话一束一条道
    public float layGapTip = 0.02f;
    public float lift = 0f;             // 站直时抵消重力几成（0～1）：静止 = 原造型；身体越斜抵消越少，趴下照样下垂
    public float hang = 0f;             // 挂点歪了（低头、弯腰）时原形扶回「竖直垂着」几成（只扶歪、转身照跟；0 = 焊在挂点上跟着一起歪）；身体快放平时慢慢不扶
    public float hangPel = 0f;          // 1 = 扶不扶看胯立没立着，不看挂点歪多少（站着低头弯腰时胸口能歪到 58 度，衣服照样该垂着；趴下躺下胯横过来才不扶）；弯的轴也跟着扶正
    public float linkSlack = 0f;        // 横着连：相邻两条同一节最多比站好时多拉开几成（0 = 不连）
    public float linkVel = 0f;          // 拉住时两条之间还在往外分开的速度去掉几成（0～1；短裙 1 = 转台不抖，外套 0 = 被小腿踢时整片跟着走）
    public float linkFit = 0f;          // 1 = 两条大腿都抬起来（蹲 / 跪）时，上限至少放到两条的垂搭原形隔的那么开（大腿把裙子撑宽了，还按站姿拴着就把下摆往回扯、折成一团）；走跑冲刺照旧
    public float restFit = 0f;          // 1 = 换装那一刻按实际位置，离四肢碰撞体（胯关节球、大腿…）都至少留 ThinGap（四肢碰撞体放在骨线上，和 PMX 里的位置差几厘米，站着就把裙子顶鼓）
    public float kinClear = 0f;         // 假物理骨骼：>0 = 这条链的原形每帧从链根整条往外转，转到离腿上的胶囊（不算关节上的球）至少这么多米；0 = 不转
    public float kinSpread = 0.6f;      // 横着挨着的链至少跟着转几成（一条被腿顶起来，两边一圈圈带起来，整片像一块布）
    public float kinMax = 75f;          // 假物理骨骼最多往外转几度（蹲下大腿抬平时不再整条张成伞，转不够的交给碰撞把下半截顶弯）
    // 裙子模式：原形不再整条转，改成一节一节弯着绕开身体（站着 = 原样 = 裙撑；腿抬起来的地方才弯、过了腿接着垂）
    public float drape = 0f;            // >0 = 开：原形每节离腿上的胶囊至少这么多米（同 kinClear 的量法）；0 = 不做
    public float drapeMax = 120f;       // 每节最多往外弯几度
    public float drapeJoint = 0f;       // 每节「带着下面整段一起转」最多几度（75 = 腿迈步时和 整条转一样，蹲得再深才一节节弯）
    public float drapeSag = 0f;         // 挂点歪了（弯腰 / 蹲）时原形往「顺着重力垂」扶回几成（0 = 跟着挂点一起歪；1 = 顺着重力垂、身体把它顶开）
    public float drapeOwn = 0f;         // 1 = 往外弯时同一个挂点的这些链一起朝整片垂下来的方向弯（长发：往后让）；0 = 各按链根离挂点的方向（裙子）
    public float drapeOut = 0f;         // 往外弯的平滑时间（秒；0 = 照旧 0.02）：长的布（大衣、长发）角度跳一档下摆就挪两厘米，慢一点才不抖
    public float drapeRetry = 0f;       // 1 = 往外找到头都不够时从「不弯」重新找一遍（只从上一帧的角度接着往外找的话，哪一下被顶到最大就再也回不来：战局里裙子前片一直翻着）
    public float drapeSpread = 0f;      // 横着挨着的链同一节至少跟着弯几成
    public float drapeSpreadMax = 170f; // 邻居最多跟着弯几度（走路时那点角度全跟、蹲下时不把旁边撑成帐篷）
    public float drapeLink = 0f;        // >0 = 原形也横着连：相邻两条同一节最多比站好时多拉开这么多成，拉过头的往被腿顶着的那条靠
    public float plateGroup = 0f;       // 链之间那片布只在同一组的链之间算（前片挡腿、背后挡屁股分开；默认都是 0 组）
    public float plateN = 0f;           // 和邻居之间那片布每排取几个点（0 = 默认 3 个）
    public float plateLazy = 0f;        // >0 = 被那片布推过后不当场重新定长 / 推出（留给下一小步的 Step），只记里层位置
    public float sleep = 0f;            // >0 = 人不动、布也落定了就睡（停住不算，止抖），一动就醒（同一个人的这些链一起睡一起醒）
    // 裙子模式：两条大腿都弯下去（蹲 / 跪）时，下摆对大腿按真腿粗细让 —— 站姿距离那套（站着不变形）跪着时比真腿细，下摆被压进腿里
    public float hemFrom = 0f;          // >0 = 从第几节起的下摆这样做；0 = 不做
    public float hemClear = 0.015f;     // 弯下去时下摆原形离大腿胶囊表面至少多少米（不比站姿距离近）
    // 蹲 / 跪（两条大腿都抬起来）时下摆过了大腿中段就往膝盖上落，不再一路架在大腿上面空着
    public float hemKnee = 0f;          // >0 = 开：这时原形只要离小腿 / 脚的胶囊表面这么多米（站着照旧是 drape）
    public float hemCut = 1f;           // 这时大腿胶囊只算到几成长（1 = 整条）
    public float hemSafe = 0.005f;      // 弯下去时碰撞面在原形要求往里多少米（站着照旧是 kinClear 的一半）
    // 外套穿腿：假物理骨骼的链被同侧大腿抬高顶着（半跪抬起那条）时，不再固定往前转，改成往那条大腿外侧转、上限放宽（另一条腿也抬这么高 = 照旧）
    public float kinSideMax = 0f;       // >0 = 开：全换过去时最多往外转几度；0 = 不做
    public float kinSideFrom = 85f;     // 同侧大腿离胯的「下」多少度开始换（走跑最多 ~75°）
    public float kinSideTo = 100f;      // 多少度全换（半跪抬起那条 ~111°）
    public float kinRate = 0f;          // >0 = 转的方向和角度一起换，每秒最多这么多度；0 = 方向当场换（同原来）

    /// 夹到能用的范围（配置写了离谱的数也不炸）
    internal void Clamp()
    {
        gravity = Math.Clamp(gravity, 0f, 40f);
        air = Math.Clamp(air, 0f, 100f);
        damping = Math.Clamp(damping, 0f, 200f);
        shapeHz = Math.Clamp(shapeHz, 0f, 15f);
        shapeFrac = Math.Clamp(shapeFrac, 0f, 1f);
        s = Math.Clamp(s, 0f, 1f);
        push = Math.Clamp(push, 0.05f, 50f);
        friction = Math.Clamp(friction, 0f, 1f);
        ground = Math.Clamp(ground, 0f, 0.1f);
        hold = Math.Clamp(hold, 0f, 30f);
        holdTip = Math.Clamp(holdTip, 0f, 1f);
        holdZeta = Math.Clamp(holdZeta, 0f, 5f);
        maxAccel = Math.Clamp(maxAccel, 0f, 1000f);
        zoneBlue = Math.Clamp(zoneBlue, 0f, 1f);
        zoneOrange = Math.Clamp(zoneOrange, zoneBlue, 1f);
        holdOrange = Math.Clamp(holdOrange, 0f, 30f);
        holdRed = Math.Clamp(holdRed, 0f, 30f);
        zoneBlend = Math.Clamp(zoneBlend, 0.01f, 0.5f);
        lay = Math.Clamp(lay, 0f, 1f);
        layGap = Math.Clamp(layGap, 0f, 0.1f); layGapTip = Math.Clamp(layGapTip, 0f, 0.1f); layLane = Math.Clamp(layLane, 0f, 0.4f);
        lift = Math.Clamp(lift, 0f, 1f);
        hang = Math.Clamp(hang, 0f, 1f); hangPel = Math.Clamp(hangPel, 0f, 1f);
        linkSlack = Math.Clamp(linkSlack, 0f, 1f);
        linkVel = Math.Clamp(linkVel, 0f, 1f); linkFit = Math.Clamp(linkFit, 0f, 1f);
        restFit = Math.Clamp(restFit, 0f, 1f);
        kinClear = Math.Clamp(kinClear, 0f, 0.1f);
        kinSpread = Math.Clamp(kinSpread, 0f, 0.95f);
        kinMax = Math.Clamp(kinMax, 0f, 90f);
        drape = Math.Clamp(drape, 0f, 0.1f);
        drapeMax = Math.Clamp(drapeMax, 0f, 170f);
        drapeJoint = Math.Clamp(drapeJoint, 0f, 90f);
        drapeSag = Math.Clamp(drapeSag, 0f, 1f);
        drapeOwn = Math.Clamp(drapeOwn, 0f, 1f); drapeOut = Math.Clamp(drapeOut, 0f, 1f);
        drapeSpread = Math.Clamp(drapeSpread, 0f, 0.95f);
        drapeSpreadMax = Math.Clamp(drapeSpreadMax, 0f, 170f);
        drapeLink = Math.Clamp(drapeLink, 0f, 1f);
        plateN = Math.Clamp(plateN, 0f, 8f);
        sleep = Math.Clamp(sleep, 0f, 1f);
        hemFrom = Math.Clamp(hemFrom, 0f, 16f);
        hemClear = Math.Clamp(hemClear, 0f, 0.1f);
        hemSafe = Math.Clamp(hemSafe, 0f, 0.05f); hemKnee = Math.Clamp(hemKnee, 0f, 0.1f); hemCut = Math.Clamp(hemCut, 0.3f, 1f);
        kinSideMax = Math.Clamp(kinSideMax, 0f, 90f);
        kinSideFrom = Math.Clamp(kinSideFrom, 0f, 179f);
        kinSideTo = Math.Clamp(kinSideTo, kinSideFrom + 1f, 180f); kinRate = Math.Clamp(kinRate, 0f, 5000f);
    }

    internal SimParams Copy() => (SimParams)MemberwiseClone();
}

/// 一根外面每帧填好位姿的骨（以人物为原点）
sealed class SimBone
{
    public Vector3 P;
    public Quaternion R = Quaternion.Identity;
    public bool Ok;
}

/// 碰撞体：胶囊（两端重合 = 球）或盒子。躯干 / 部件的固定在一根骨上（骨局部坐标，已是世界尺度）；四肢胶囊放在「From → To」那一段的比例上
sealed class SimCol
{
    public SimBone Bone, From, To;
    public bool Box, Soft;                  // Soft = 只给裙子模式的链定原形，不推（SimColDef.soft）
    public Vector3 LocalA, LocalB;          // 胶囊两端（骨局部）
    public float T0, T1, Radius;            // 四肢：沿段比例；胶囊半径
    public Vector3 LocalC, Half;            // 盒子：中心（骨局部）、半边长
    public Quaternion LocalQ = Quaternion.Identity;     // 盒子三条轴相对骨
    internal Vector3 A, B, ANow, BNow, A0, B0;          // 胶囊两端 / 盒子中心（A）
    internal Vector3 Ab, AbNow;             // 胶囊这一小步 B − A / 这一帧末 BNow − ANow，和各自的 max(1e-8, 长度²)（量离轴多远时用，同 M.OnSegment 每次现算的）
    internal float Den, DenNow;
    internal Quaternion Q, QNow, Q0 = Quaternion.Identity;
    internal bool Live, Has0;
    internal bool Leg, Torso;               // 裙子模式：腿上的（大腿 / 小腿 / 脚）、躯干上的（胯 / 脊椎）—— 垂搭原形只绕开这两类
    internal bool Over;                     // 趴着时头发从它上面盖过去（躯干、肩、脖子、大腿；胳膊和头不算，小腿够不着）
    internal bool Thigh;                    // 大腿（四肢胶囊从大腿起）：站着不动时裙子模式的链松开横着连，按它判「腿放下来了」
    internal Vector3 Cb;                    // 粗判：这一小步的包围球中心（胶囊 = 两端中点，盒子 = 中心）
    internal float Rb;                      // 包围球半径（胶囊 = 半长 + Radius，盒子 = 半对角线；都多留 BoundPad）
    const float BoundPad = 0.001f;          // 包围球多留 1 毫米（浮点误差远小于它）

    /// 这一小步的包围球（ColsAt / Shift 改了 A / B / Q 之后调）
    internal void Bound()
    {
        Cb = Box ? A : A + Ab * 0.5f;
        Rb = (Box ? Half.Length() : MathF.Sqrt(Den) * 0.5f + Radius) + BoundPad;
    }

    /// 点 x（自己留 r）肯定够不着这个碰撞体 = PushOutStep 一定原样返回，可以不算
    internal bool Far(Vector3 x, float r)
    {
        float l = Rb + r;
        return (x - Cb).LengthSquared() > l * l;
    }

    /// 裙子模式：按配置里的骨名打记号（四肢胶囊从大腿 / 小腿 / 脚起 = 腿上的，其中从大腿起 = 大腿；挂在胯 / 脊椎上的 = 躯干上的）
    internal void Mark(bool limb, string from, string bone)
    {
        Leg = limb && from != null && (from.Contains("Thigh") || from.Contains("Calf") || from.Contains("Foot"));
        Thigh = limb && from != null && from.Contains("Thigh");
        Torso = !limb && bone != null && (bone.Contains("Pelvis") || bone.Contains("Spine"));
        Over = Thigh || !limb && bone != null && !bone.Contains("Head");
    }

    /// 按这一帧的骨算出这一帧末的位置
    internal void Refresh()
    {
        if (From != null)
        {
            Live = From.Ok && To.Ok;
            if (!Live) return;
            Vector3 d = To.P - From.P;
            ANow = From.P + d * T0;
            BNow = From.P + d * T1;
            Seg();
            return;
        }
        Live = Bone != null && Bone.Ok;
        if (!Live) return;
        if (Box)
        {
            ANow = Bone.P + Vector3.Transform(LocalC, Bone.R);
            QNow = Quaternion.Normalize(Bone.R * LocalQ);
            return;
        }
        ANow = Bone.P + Vector3.Transform(LocalA, Bone.R);
        BNow = Bone.P + Vector3.Transform(LocalB, Bone.R);
        Seg();
    }

    /// 胶囊这一帧末的 BNow − ANow 和 max(1e-8, 长度²)：ANow / BNow 改了就重算
    internal void Seg()
    {
        AbNow = BNow - ANow;
        DenNow = MathF.Max(1e-8f, AbNow.LengthSquared());
    }

    /// 胶囊这一小步的 B − A 和 max(1e-8, 长度²)：A / B 改了就重算（ColsAt、Shift）
    internal void SegStep()
    {
        Ab = B - A;
        Den = MathF.Max(1e-8f, Ab.LengthSquared());
    }

    /// 点 x（自己半径 r 已算进 r 里）推出这个碰撞体（调试用：在小步外面直接摆 A / B 之后）
    internal Vector3 PushOut(Vector3 x, float r)
    {
        if (Box) return PushBox(x, r);
        Vector3 off = x - M.OnSegment(x, A, B);
        float dd = off.LengthSquared(), rr = Radius + r;
        if (dd >= rr * rr || dd < 1e-12f) return x;
        float d = MathF.Sqrt(dd);
        return x + off * ((rr - d) / d);
    }

    /// 同 PushOut，胶囊用这一小步算好的 Ab / Den（物理每小步里用，ColsAt 之后）
    internal Vector3 PushOutStep(Vector3 x, float r)
    {
        if (Box) return PushBox(x, r);
        Vector3 off = x - M.OnSegment(x, A, Ab, Den);
        float dd = off.LengthSquared(), rr = Radius + r;
        if (dd >= rr * rr || dd < 1e-12f) return x;
        float d = MathF.Sqrt(dd);
        return x + off * ((rr - d) / d);
    }

    /// 盒子：在盒子外面（离表面不到 r）就沿「离盒子最近的那一点 → 这个点」推出去（棱角处方向连续，不会在两个面之间来回跳）；
    /// 已经陷进盒子里面才按最浅的那个面推出去
    Vector3 PushBox(Vector3 x, float r)
    {
        Vector3 l = Vector3.Transform(x - A, Quaternion.Inverse(Q));
        Vector3 q = Vector3.Clamp(l, -Half, Half), gap = l - q;
        float g2 = gap.LengthSquared();
        if (g2 > 1e-12f)
        {
            if (g2 >= r * r) return x;
            return A + Vector3.Transform(q + gap * (r / MathF.Sqrt(g2)), Q);
        }
        float px = Half.X - MathF.Abs(l.X), py = Half.Y - MathF.Abs(l.Y), pz = Half.Z - MathF.Abs(l.Z);
        if (px <= py && px <= pz) l.X = (l.X < 0f ? -1f : 1f) * (Half.X + r);
        else if (py <= pz) l.Y = (l.Y < 0f ? -1f : 1f) * (Half.Y + r);
        else l.Z = (l.Z < 0f ? -1f : 1f) * (Half.Z + r);
        return A + Vector3.Transform(l, Q);
    }
}

/// 下摆的一格（第 I 节对第 K 个碰撞体）：站着时 / 两条大腿都弯下去时的原形要求、碰撞面粗细（米）
struct HemFix
{
    public int I, K;
    public float Need0, Need1, R0, R1;
}

/// 一条链（一束头发）：第 0 根骨是链根（钉在挂点 / 父链那一节上），往下每根骨一个点
sealed class SimChain
{
    internal readonly string[] Names;
    internal readonly int N;
    internal SimBone Anchor;                // 挂点（头）；分叉的链是 null
    internal SimBone RootBone;              // 链根骨被「只跟位置」挪着时 = 链根骨自己（链根位置照它读，朝向仍按挂点）；平常 null
    internal SimChain Parent;               // 分叉：跟父链第 ParentAt 根骨走
    internal int ParentAt;
    internal bool HasKids;                  // 有分叉链挂在这条上（它们的目标要跟这条的目标朝向 TgtRot 走）
    internal SimBone[] Follow;              // 裙子跟大腿：原形跟着这几根骨转一部分（没有 = null；某根找不到 = null 那一格）
    internal float[] FollowW;               // 各转几成（0～1）
    internal Quaternion[] FollowRel0;       // 静止时那根骨相对挂点的朝向
    internal SimParams P;
    internal int[][] Hit;                   // 每节碰哪些碰撞体（SimRig.Cols 的下标）
    internal float[][] HitR;                // 每节对每个碰撞体：自己留多粗（米；静止就埋着的收小；0 = 不碰）
    internal float[][] HitBind;             // 每节对每个四肢碰撞体：PMX 站姿时离它骨线上那一段多远（米；0 = 配置没写）—— 假物理骨骼不许比这更近
    internal SimChain[] Links;              // 横着连的邻居（同一部位；null = 不连）
    internal float[][] LinkL0;              // 和每个邻居同一节站好时的间距（米）
    bool[] _linkSkip;                       // 每对只做一次：和第 k 个邻居这一对归名字小的那条做（true = 归对方）；Links 换了才重算
    SimChain[] _linkSkipOf;
    internal int[] PlateCol;                // 32 克莱妲披风：和横着连的邻居之间那片布碰哪些碰撞体（null = 不做）
    internal float[] PlateR;                // 各自的采样点多粗（米）
    internal float[] PlateEdge;             // 每节的布越过中线往「离邻居那边」伸多宽（米；null = 外沿不取点）
    internal bool PlateMoved;               // 这一小步被那片布推过（要重新定长、推出、算骨的朝向）
    internal Quaternion BodyRot;            // 链根的原形朝向相对胯（LayerFrame 时量）
    internal bool HasBody;                  // 上面那个和 OutLocal 是不是按胯量过了
    internal float Back;                    // 趴着：这一小步的发型换成「铺在背上」几成（0 = 没有）
    internal Vector3[] BkWay;               // 趴着铺在背上的路线：每一步往哪走 / 那里身体多高 / 走了多远（用到才建）
    internal float[] BkTop, BkRun;
    internal bool[] Laid;                   // lay：这一小步每节的发型是不是贴着地面铺平的
    internal bool[] Touch;                  // 每节这一小步有没有被碰撞体推（横着连时贴着腿的不往回拉，只拉邻居）
    internal Vector3 KinAxisLocal;          // 往外转的轴（挂点局部：链根的水平径向 × 上；Init 时量）
    internal float KinAngle;                // 现在往外转了几度（平滑后的）
    internal float KinWant, KinPrev;        // 这一帧要转几度（自己要的和邻居带的取大）；往两边传时上一圈的值
    internal Vector3[] KX;                  // 算角度用的这一帧原形每节位置
    internal int KinThigh = -1;             // kinSideMax 的链：同侧大腿胶囊（SimRig.Cols 下标；MeasureThin 量；-1 = 没开）
    internal Vector3 KinAx;                 // 这一帧往外转的轴（没换方向 = KinAxis）
    internal float KinCap;                  // 这一帧最多转几度（没换方向 = kinMax）
    internal Vector3 KinVec;                // kinRate 的链：现在绕哪个轴（挂点局部）× 转了几度
    // 裙子模式：每节现在往外弯了几度（平滑后）/ 这一帧要弯几度 / 往两边传时上一圈的值 / 上一帧自己要的（不算邻居带的，下一帧从它接着找）
    internal float[] DrA, DrWant, DrPrev, DrOwn;
    internal float[][] DrNeed;              // 每节对每个碰撞体：原形要离它的轴多远（米，0 = 不管）
    internal int[][] DrIdx;                 // 每节 DrNeed > 0 的那几个（试角度时只看它们）
    internal Vector3[] DT0, DT1;            // 垂搭原形每节的位置：上一帧末 / 这一帧末
    internal Quaternion[] DR1;              // 这一帧末每根骨在垂搭原形里的朝向
    internal bool HasDT;
    internal Vector3 DrAxis, DrAxisN;       // 这一帧往外弯的轴、它的单位向量（转角度时用，同 M.AngleAxis 先归一）
    internal Quaternion DrUn = Quaternion.Identity;     // 这一帧「按重力扶正」的那一转
    internal bool DrSag;                    // 这一帧要不要扶正
    internal float DrLie;                   // 这一帧躺平了几成（0～1，平滑后；原形横着连两条都被顶着弯时按它拉）
    internal bool DrDone;                   // 这一帧从某一节起往下都不用弯了
    internal Vector3[] DrD;                 // 这一帧每节扶正后的步子
    internal bool[] DrBlock;                // 这一帧这一节的原形是被身体顶着弯的（原形横着连时它不让）
    internal HemFix[] Hem;                  // 下摆对大腿的那几格（MeasureThin 存；null = 没开）
    internal float HemF = -1f;              // 现在套的是几成「弯下去」那套（-1 = 还没套过）
    // 睡眠（sleep > 0 的链）：睡着了 / 每节在胯局部的平滑位置、再平滑一遍的、睡着时停的位置 / 睡下那一刻的速度、贴着没有（用到才建）
    internal bool Asleep;
    internal Vector3[] SlEma, SlEma2, SlLocal, SlV;
    internal bool[] SlTouch;
    // 里层顶外层（三层不互穿）：外层（外套 / 编绳 / 徽章）这一节要待在里层（百褶裙）两条链 LayerA / LayerB 外面（A 占 LayerW），
    // 离它们至少 LayerGa / LayerGb 米（PMX 站姿时的距离，沿那条里层链往外的水平方向量）；每节一格，不管的节 = null。里层可以在别的部位的物理里
    internal SimChain[] LayerA, LayerB;
    internal string[] LayerAName, LayerBName;
    internal float[] LayerW, LayerGa, LayerGb;
    internal bool LayerRadial;              // 按方位比半径（阿斯缇亚 B 白裙这种稀的里层）：里层在外层这一节的方位上离胯竖轴多远 + 缝，外层不够远就沿自己的水平径向往外推
    internal bool[] SpanOk; internal float[] SpanVal; internal Vector3[] SpanA, SpanB;     // 每节配对的两条里层链夹角（LayerFacing 记住上次的，用到才建）
    // 当里层：每节在胯的局部坐标里的位置（每小步末记），外层按它自己那边的胯换回来；OutLocal / UpLocalA = 链根往外的水平方向 / 上（挂点 = 胯的局部，Init 时量）
    internal Vector3[] PelLocal;
    internal bool HasPelLocal;
    internal Vector3 OutLocal, UpLocalA = Vector3.UnitY;
    internal SimRig Rig;                    // 属于哪份物理（头发和大衣在游戏里是两份；单独拿出来测时只有一份 = null）
    internal bool HasAr;                    // 挂点在衣服自己的静止骨架里相对胯的位姿（SimMesh.RestBody 用；SimLive 换装前量）
    internal Vector3 ArP;
    internal Quaternion ArR = Quaternion.Identity;
    // 衣服互穿（SimMesh，只改显示）：这一帧显示用的每节位置 / 骨朝向、物理那份重摆出来的位置、自己往外让的量（这一帧解出来的 / 平滑后的）；
    // Shown = 这一帧显示的和物理不一样（写骨用 ShowR）。用到才建
    internal Vector3[] ShowX, ShowB, ShowAcc, ShowOff;
    internal Vector3[] ShowTot;         // 这一帧最后一次摆显示用的让开量（前几遍加起来的）
    internal bool ShowPhys;             // 三层：只当里层、哪一遍都不会挪它 → 显示就是物理，不另摆一份（省开销）
    internal Quaternion[] ShowR;
    internal bool Shown;
    // 挂点整片转开（SimMesh 管，只改显示）：往外转的轴（挂点局部；零 = 不转）、现在转了几度（平滑后）、
    // 这一帧挂点绕自己的头转的那一下（世界）、这一帧转了没有（写骨时挂点也要写，先于链上的骨）
    internal Vector3 PivAxisLocal;
    internal float PivAngle;
    internal Quaternion PivR = Quaternion.Identity;
    internal bool PivOn;

    // 静止数据（Init 时量）：链根相对挂点 / 父节点，每节相对上一根骨
    internal Vector3 RootOff;
    internal Quaternion RootRot = Quaternion.Identity;
    internal Vector3[] Off;
    internal float[] Len;
    internal Quaternion[] LocalRot;
    internal float[] Frac;                  // 每节在整束上的位置（沿长度 0～1；分叉的从分叉点接着算）
    internal float Length;                  // 整条多长（米）
    internal Vector3 UpLocal = Vector3.UnitY;   // 站直时「上」在链根原形朝向里的方向（顶层链用；Init 时按当时的姿势量）
    internal bool RootFree;                 // 画出来时链根也会挪（SimMesh.Free：肩口的硬片整片抬起来）→ SimLive 连位置一起写
    internal Vector3 OwnAxis, BendAxis;     // 这条链自己从根到梢的水平方向 × 上 / drapeOwn 真正用的弯轴 = 整片平均的（都是链根的局部；SetUp / GroupAxis 时量）
    internal Quaternion HangRot = Quaternion.Identity;      // hang 这一帧扶正的那一转（hangPel 的链弯的轴也照它转）
    internal Vector3 UpHang = Vector3.UnitY;    // hang 用的「上」：同 UpLocal，但按衣服自己的静止骨架量（和换装那一刻的姿势无关，换装时正低着头也不会把歪的当正的）
    internal float Upright = 1f;            // 这一小步站得多直（0～1；分叉的跟父链）

    // 保持发型：这一小步 / 上一小步原形里每节的位置、每根骨在原形里的朝向
    internal Vector3[] Tgt, TgtPrev;
    internal Quaternion[] TgtRot;
    internal bool HasTgt;

    // 加速度上限：原形在这一帧开头 / 末尾的每节位置和骨朝向、上一帧原形每节的速度、这一帧的速度变化
    internal Vector3[] FT0, FT1, FV, FD;
    internal Quaternion[] FR0, FR1;
    internal bool HasFP, HasFV;

    // 状态（以人物为原点）
    internal Vector3[] X, V, Pp, D, Push;
    internal Quaternion[] Rot;              // 每根骨算出来的朝向
    internal float Keep, Rel;               // 这一帧每小步的空气阻力留存 exp(−air × h)、相对阻尼留存 exp(−damping × h)
    internal Vector3 RootPos, RootNow, Root0;
    internal Quaternion Drive = Quaternion.Identity, DriveNow = Quaternion.Identity, Drive0 = Quaternion.Identity;
    internal bool Live, Has0, Ready;

    internal SimChain(string[] names)
    {
        Names = names;
        N = names.Length;
        X = new Vector3[N]; V = new Vector3[N]; Pp = new Vector3[N]; D = new Vector3[N]; Push = new Vector3[N];
        Tgt = new Vector3[N]; TgtPrev = new Vector3[N]; TgtRot = new Quaternion[N];
        FT0 = new Vector3[N]; FT1 = new Vector3[N]; FV = new Vector3[N]; FD = new Vector3[N]; FR0 = new Quaternion[N]; FR1 = new Quaternion[N];
        Rot = new Quaternion[N]; Off = new Vector3[N]; Len = new float[N]; LocalRot = new Quaternion[N]; Touch = new bool[N]; Laid = new bool[N]; KX = new Vector3[N];
        DrA = new float[N]; DrWant = new float[N]; DrPrev = new float[N]; DrOwn = new float[N]; DT0 = new Vector3[N]; DT1 = new Vector3[N]; DR1 = new Quaternion[N];
        DrBlock = new bool[N]; DrD = new Vector3[N]; DrNeed = new float[N][]; DrIdx = new int[N][];
        for (int i = 0; i < N; i++) { DrNeed[i] = Array.Empty<float>(); DrIdx[i] = Array.Empty<int>(); }
        Hit = new int[N][];
        HitR = new float[N][];
        HitBind = new float[N][];
        for (int i = 0; i < N; i++) { Hit[i] = Array.Empty<int>(); HitR[i] = HitBind[i] = Array.Empty<float>(); Rot[i] = LocalRot[i] = Quaternion.Identity; }
    }

    /// 量静止形状：wp / wr = 每根骨现在（静止关系下）的位姿，refP / refR = 挂点（或父链那根骨）的位姿
    internal void Init(Vector3[] wp, Quaternion[] wr, Vector3 refP, Quaternion refR)
    {
        Quaternion inv = Quaternion.Inverse(refR);
        RootOff = Vector3.Transform(wp[0] - refP, inv);
        RootRot = Quaternion.Normalize(inv * wr[0]);
        for (int i = 1; i < N; i++)
        {
            Vector3 off = Vector3.Transform(wp[i] - wp[i - 1], Quaternion.Inverse(wr[i - 1]));
            if (off.LengthSquared() < 1e-8f) off = new Vector3(0f, -0.01f, 0f);      // 重合的骨给 1 厘米，别除零
            Off[i] = off;
            Len[i] = off.Length();
            LocalRot[i] = Quaternion.Normalize(Quaternion.Inverse(wr[i - 1]) * wr[i]);
        }
        Array.Copy(wp, X, N);
        Array.Copy(wr, Rot, N);
        Array.Clear(V);
        RootPos = RootNow = Root0 = wp[0];
        Drive = DriveNow = Drive0 = wr[0];
        UpLocal = M.Dir(Vector3.Transform(Vector3.UnitY, Quaternion.Inverse(wr[0])), Vector3.UnitY);
        SetUp(UpLocal);
        Vector3 up = Vector3.Transform(Vector3.UnitY, inv), radial = RootOff - up * Vector3.Dot(RootOff, up);     // 往外转的轴：挂点局部的「水平径向 × 上」
        KinAxisLocal = radial.LengthSquared() > 1e-8f ? Vector3.Normalize(Vector3.Cross(Vector3.Normalize(radial), up)) : Vector3.Zero;
        OutLocal = radial.LengthSquared() > 1e-8f ? Vector3.Normalize(radial) : Vector3.Zero;     // 当里层时往外的方向、上
        UpLocalA = up;
        HasPelLocal = false;
        KinAngle = 0f;
        KinVec = Vector3.Zero;
        Fractions();
        Ready = true;
    }

    /// 静止骨架的「上」在链根原形朝向里的方向（hang 用），顺带记 drapeOwn 的弯轴 = 这条链自己从根到梢的水平方向 × 上（链根的局部）
    internal void SetUp(Vector3 up)
    {
        UpHang = up;
        Vector3 run = Vector3.Zero;
        Quaternion b = Quaternion.Identity;
        for (int i = 1; i < N; i++) { run += Vector3.Transform(Off[i], b); b = Quaternion.Normalize(b * LocalRot[i]); }
        run -= up * Vector3.Dot(run, up);
        OwnAxis = run.LengthSquared() > 1e-6f ? Vector3.Normalize(Vector3.Cross(Vector3.Normalize(run), up)) : Vector3.Zero;
    }

    /// 当里层时「往外 / 上」按胯的局部坐标量（里层的位置记在胯的局部，挂胸口的白裙也对得上）；Init 之后同一刻调，挂胯的链算出来和 Init 一样
    internal void LayerFrame(Vector3 pelP, Quaternion pelR)
    {
        Quaternion inv = Quaternion.Inverse(pelR);
        BodyRot = Quaternion.Normalize(inv * Rot[0]);
        HasBody = true;
        Vector3 up = Vector3.Transform(Vector3.UnitY, inv), off = Vector3.Transform(X[0] - pelP, inv), radial = off - up * Vector3.Dot(off, up);
        OutLocal = radial.LengthSquared() > 1e-8f ? Vector3.Normalize(radial) : Vector3.Zero;
        UpLocalA = up;
    }

    /// 横着连 / 两条之间那片布每对只做一次：第 k 个邻居这一对归不归对方做（名字小的那条做；按名字比一次记下，不用每小步比）
    internal bool[] PairSkip()
    {
        if (_linkSkip != null && _linkSkipOf == Links) return _linkSkip;
        var skip = new bool[Links?.Length ?? 0];
        for (int k = 0; k < skip.Length; k++)
            skip[k] = Links[k] != null && string.CompareOrdinal(Names[0], Links[k].Names[0]) > 0;
        _linkSkipOf = Links;
        return _linkSkip = skip;
    }

    /// 每节在整束上的位置（沿长度）：顶层链 0～1；分叉的从父链分叉那一节的位置接着算到 1
    void Fractions()
    {
        Frac = new float[N];
        float total = 0f, acc = 0f;
        for (int i = 1; i < N; i++) total += Len[i];
        Length = total;
        float from = Parent?.Frac != null ? Parent.Frac[ParentAt] : 0f;
        for (int i = 1; i < N; i++)
        {
            acc += Len[i];
            float t = total > 1e-6f ? acc / total : i / (N - 1f);
            Frac[i] = from + (1f - from) * t;
        }
        Frac[0] = from;
    }
}

/// 一个角色的物理：链、碰撞体、地面
sealed class SimRig
{
    const float SubStep = 1f / 180f;        // 每小步不超过 1/180 秒，一帧最多 8 步
    const int MaxSub = 8;
    const float MaxFrame = 1f / 20f;        // 一帧最多当 1/20 秒算（卡一下不补）
    const float Teleport = 2f;              // 胯一帧挪超过 2 米 = 瞬移 / 复活 / 换地图：整套回原形
    const int Iters = 3;                    // 每小步「推出 ↔ 定长」来回几遍
    const float HangFull = 0.71f, HangOff = 0.26f;      // hang：歪 45° 以内全扶，到 75° 慢慢变成不扶（趴下照旧跟身体）
    const float MaxLift = 1f;               // 抵消重力时目标最多往上抬多少米（弹簧太软时 g / ω² 会大得离谱）
    const int LinkIters = 2;                // 横着连每小步来回几遍
    static readonly int[] NoHit = Array.Empty<int>();
    const float LaneOut = 0.17f, LaneTurn = 5f, LaneMax = 0.7f;     // 仰躺时长发各走身体一侧：离中线多远（米）、每差 1 米往那边拐几成、最多几成
    const float BackUp = 0.35f;             // 发根那一面（身体背面）朝上超过这么多 = 趴着
    const float BackStep = 0.9f;            // 量身体高低时每步走每节长的几成
    const int BackLook = 8;                 // 绷紧时往前看几步
    const float LayNear = 0.3f;             // 发根低到够得着地面以后再低这么多米才全按趴着的铺（趴下去的路上慢慢换）
    const float LayFriction = 0.1f;         // 贴着地面铺平的那几节滑动的摩擦（比贴着身体小：折起来的头发才摊得开）
    const float ThinGap = 0.005f;           // 碰细一点的胶囊：换装那一刻离它表面留多少米
    const float ThinMin = 0.005f;           // 细到比这还细（米）就不碰了
    const float KinStep = 3f;               // 找角度：每次多转几度，找到第一个够的再二分 5 次
    const float KinOut = 0.02f, KinIn = 0.12f;      // 往外转 / 收回来的平滑时间（秒）：被腿顶马上让开，腿走了慢慢落回去
    const float KinSafe = 0.5f;             // 假物理骨骼的链对腿上胶囊的碰撞只留 kinClear 的几成（在转出来的位置里面，只兜跟不上的那一下）
    const int KinSpreadIters = 3;           // 邻居带着转：往两边传几圈
    const float LayerPushV = 0.5f;          // 里层顶外层：每遍最多顶 LayerPushV × 小步时长（米；一小步三遍 ≈ 0.8 cm），别一下子跳出去（1 时转台上编绳还有 1 个尖峰帧）
    const float LayerFacingDeg = 15f;       // 外层这一节方位偏出配对的两条里层链多少度以内才顶
    const int PlateIters = 2;               // 32 两条链之间那片布推出碰撞体：每小步来回几遍
    const int PlateSamples = 3;             // 每排在两条链之间取几个点（等分）
    const int PlateEdgeSamples = 2;         // 外沿每排取几个点（半宽、全宽）
    const float PlateWarm = 0.5f;           // 回原形（换装 / 瞬移）后几秒里管「胳膊一开始就埋在布里」（端着枪换装：披风按原形摆出来，胳膊已经插在布里）
    const float PlateDeep = 0.7f;           // 那几秒里：采样点埋得比这几成半径还深（离胶囊轴更近）又会被往身体那边推的，改成沿布的外法线推到外面（布盖到胳膊外面）；慢慢碰上的只埋浅浅一层，照常径向推
    const float SleepV = 0.05f;             // 睡眠：腿 / 躯干碰撞体端点和能睡的链的挂点这一帧都挪得比这慢（m/s）= 人不动
    const float SleepT = 0.3f;              // 人不动够几秒才考虑睡
    const float StandT = 0.3f;              // 人不动要连续够几秒才算「站着不动」、松开裙子模式之间的横着连（停 1 帧就松：角色页慢动作在线上下晃，一秒开关几十次，白裙一弹一弹）
    const float SleepTau = 0.1f, SleepTau2 = 0.2f;  // 每节在胯局部的平滑位置 / 再平滑一遍的平滑时间（秒）
    const float SleepD = 0.002f;            // 两者差得最多的那节小于这么多米 = 布落定了（每帧的小抖被滤掉，慢慢落定滤不掉）
    const float HemLo = 40f, HemHi = 60f;   // 两条大腿里弯得少的那条离胯的「下」多少度开始 / 全按真腿粗细让（走跑同一时刻最多一条腿过线）

    internal readonly List<SimChain> Chains = new();
    internal readonly List<SimCol> Cols = new();
    internal SimBone Pelvis;
    internal Vector3 World;     // 这份物理的原点在世界哪里（SimLive 每帧填；SimMesh 读别的部位的链要换算）
    internal SimMesh Mesh;      // 衣服互穿：里层把外层顶在外面（网格采样点，只改显示）；没配 = null
    /// 地面（头 / 胯正下方那块，当平面）：外面每帧填
    internal bool GroundOn;
    internal Vector3 GroundP, GroundN = Vector3.UnitY;

    internal const float LieFrom = 0.20f;       // 头和胯水平隔开多远开始算躺 / 趴（米）
    const float LieFull = 0.35f;                // 多远算躺平
    const float SplitFrom = 0.6f, SplitFull = 1f;       // 头下面和胯下面连起来的坡从多陡开始不认、到多陡完全不认（头在床上、胯已经在床外）

    /// 头发碰的面朝哪：躺 / 趴着时沿身体的坡 = 头下面 p 和胯下面 q 两点连起来；左右的坡、没躺时的坡 = 那个面自己的（n）。
    /// ⚠️ 全按比例慢慢换，别设门槛：按「差 5 厘米」二选一，躺着一呼吸就跨过去又跨回来，头发每 2 秒弹 10 厘米
    internal static Vector3 LieGround(Vector3 p, Vector3 n, Vector3 q)
    {
        float dx = q.X - p.X, dz = q.Z - p.Z, far = MathF.Sqrt(dx * dx + dz * dz);
        if (far <= LieFrom || n.Y < 0.1f) return n;
        var to = new Vector3(dx / far, 0f, dz / far);
        float slope = (q.Y - p.Y) / far, own = -Vector3.Dot(n, to) / n.Y;
        float lie = Ramp((far - LieFrom) / (LieFull - LieFrom)) * (1f - Ramp((MathF.Abs(slope) - SplitFrom) / (SplitFull - SplitFrom)));
        return Vector3.Normalize(n / n.Y + to * ((own - slope) * lie));
    }

    static float Ramp(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3f - 2f * x); }

    Vector3 _lastPelvis;
    bool _seen;
    /// 角色根（人在地上的位置，原地转身不动）：身体整体移动的速度按它算；没有 = 当身体不动（同改前）
    internal SimBone Root;
    Vector3 _lastRoot;
    bool _seenRoot;
    /// 这一帧身体整体移动的速度：贴着碰撞体的点「往里钻的去掉、切向摩擦」相对它算（按地面算 = 人一往前跑贴着的布就被往后拖进腿里）
    internal Vector3 BodyV;
    // 里层顶外层用的胯：上一帧末 / 这一帧末的位姿、这一小步过渡到的位姿（同碰撞体 ColsAt）
    Vector3 _pelP0, _pelPNow, _pelP;
    Quaternion _pelR0 = Quaternion.Identity, _pelRNow = Quaternion.Identity, _pelR = Quaternion.Identity;
    Quaternion _pelInv = Quaternion.Identity;      // = Quaternion.Inverse(_pelR)，_pelR 改的时候一起算（Snap / LayerOut 不用每次现算）
    bool _pelHas, _pelOk;
    float _plateWarm;       // 32 回原形后还剩几秒管「胳膊埋在布里」（见 PlateWarm）
    float _still;           // 睡眠：人不动多少秒了
    bool _calm, _asleep, _slHas;    // 布落定了 / 能睡的链这一帧睡着 / 平滑位置已经从这次停下开始记了
    bool _standStill;       // 这一帧站着不动（大腿都放下来 + 人连续 StandT 秒没动）：裙子模式的链之间不横着连
    Vector3 _hemUp = Vector3.UnitY;     // 换装那一刻的「上」在胯局部里的方向（大腿弯了多少按它反过来量）
    bool _hemAny;                       // 有链开了 hemFrom / linkFit
    float _fold;                        // 这一帧两条大腿都抬起来几成（HemOpen；没链要用 = 0）

    /// 一帧：外面已经把所有 SimBone、地面填好
    internal void Tick(float dt)
    {
        if (dt <= 0f) return;
        float real = dt;
        dt = MathF.Min(dt, MaxFrame);
        foreach (SimChain c in Chains) Anchor(c);
        foreach (SimCol col in Cols) col.Refresh();
        PelvisNow();
        HemBend();
        KinClear(dt, false);
        Drape(dt, false);
        BodyV = Vector3.Zero;
        if (Root != null && Root.Ok)
        {
            if (_seenRoot) BodyV = (Root.P - _lastRoot) / real;
            _lastRoot = Root.P;
            _seenRoot = true;
        }
        else _seenRoot = false;
        if (Jumped()) { ResetAll(); return; }
        Begin();
        SleepPre(dt);
        _standStill = _still >= StandT && LegsDown();
        Limit(dt);
        int steps = Math.Clamp((int)MathF.Ceiling(dt / SubStep - 1e-3f), 1, MaxSub);
        float h = dt / steps;
        foreach (SimChain c in Chains)      // 空气阻力 / 相对阻尼的留存：这一帧每小步一样，算一次
            if (c.Live) { c.Keep = MathF.Exp(-c.P.air * h); c.Rel = MathF.Exp(-c.P.damping * h); }
        for (int s = 0; s < steps; s++)
        {
            float a = (s + 1f) / steps;
            ColsAt(a);
            PelvisAt(a);
            foreach (SimChain c in Chains) Step(c, h, a);
            Links(h);
            Plates(h);
        }
        foreach (SimChain c in Chains)      // 骨的朝向：小步里只有被分叉链跟着的链要（Follow），其余的这一帧走完算一次（写回骨头 / 坏数检查）
            if (c.Live && !c.HasKids) Frames(c);
        End();
        if (_plateWarm > 0f) _plateWarm -= dt;
        SleepPost(dt);
        Mesh?.Show(this, dt);       // 物理这一帧算完了：只改显示
    }

    /// 睡眠：人不动（腿 / 躯干碰撞体和挂点都慢过 SleepV）够 SleepT 秒、布也落定了（SleepPost），sleep 的链就一起停在平滑位置不算，一动就醒
    /// ⚠️ 醒来还原睡下那一刻的速度 / 贴着没有（清零的话起身时布慢半拍、被站起来的腿挂住）；Limit 睡着也照算（跳过的话醒来第一帧不跟身体的猛加速）
    void SleepPre(float dt)
    {
        bool any = false;
        foreach (SimChain c in Chains)
        {
            if (c.Asleep && !Sleeper(c)) Wake(c);      // 参数被改成 0 / 挂点没了：醒
            any |= Sleeper(c);
        }
        if (!any) { _still = 0f; _asleep = false; return; }
        float lim = SleepV * dt;
        _still = !_pelOk || Moving(lim * lim) ? 0f : _still + dt;
        bool sleep = _still >= SleepT && (_calm || _asleep);
        _asleep = sleep;
        foreach (SimChain c in Chains)
        {
            if (!Sleeper(c)) continue;
            if (!sleep)
            {
                if (c.Asleep) Wake(c);
                continue;
            }
            if (!c.Asleep)
            {
                if (c.SlEma == null) continue;      // 这次停下以后才出现的链：先不睡
                GoSleep(c);
            }
            c.RootPos = c.RootNow;
            c.Drive = c.DriveNow;
            c.X[0] = c.RootNow;
            for (int i = 1; i < c.N; i++) c.X[i] = _pelPNow + Vector3.Transform(c.SlLocal[i], _pelRNow);
            if (c.PelLocal != null) Snap(c);
        }
    }

    static bool Sleeper(SimChain c) => c.Live && c.P.sleep > 0f && c.Parent == null;

    /// 这一帧腿 / 躯干碰撞体端点、能睡的链的挂点有没有哪个挪得比 √limSq 远
    bool Moving(float limSq)
    {
        foreach (SimCol col in Cols)
            if (col.Live && (col.Leg || col.Torso) && ((col.ANow - col.A0).LengthSquared() > limSq || (col.BNow - col.B0).LengthSquared() > limSq)) return true;
        foreach (SimChain c in Chains)
            if (Sleeper(c) && (c.RootNow - c.Root0).LengthSquared() > limSq) return true;
        return false;
    }

    /// 大腿都离竖直向下不到 50°（腿放下来了 = 站着；跪 / 蹲 / 趴都不算）；一根大腿都没有 = 不算
    bool LegsDown()
    {
        bool any = false;
        foreach (SimCol col in Cols)
        {
            if (!col.Thigh || !col.Live || col.Box) continue;
            float m = col.AbNow.Length();
            if (m < 1e-5f || -col.AbNow.Y < PlateLegDown * m) return false;
            any = true;
        }
        return any;
    }

    /// 睡下：停在平滑位置，记下这一刻的速度 / 贴着没有
    static void GoSleep(SimChain c)
    {
        c.Asleep = true;
        Array.Copy(c.SlEma, c.SlLocal, c.N);
        Array.Copy(c.V, c.SlV, c.N);
        Array.Copy(c.Touch, c.SlTouch, c.N);
    }

    /// 醒：速度 / 贴着没有还原成睡下那一刻的，保持形状的目标这一小步不算速度（睡着时原形可能挪了一点点）
    static void Wake(SimChain c)
    {
        c.Asleep = false;
        Array.Copy(c.SlV, c.V, c.N);
        Array.Copy(c.SlTouch, c.Touch, c.N);
        c.HasTgt = false;
    }

    /// 人不动、还醒着时：能睡的链每节在胯局部的平滑位置（SleepTau）和再平滑一遍的（SleepTau2），两者差得最多的那节 < SleepD = 布落定了；人一动就从头记
    void SleepPost(float dt)
    {
        if (_still <= 0f || _asleep || !_pelOk) { _slHas = false; _calm = false; return; }
        float k = 1f - MathF.Exp(-dt / SleepTau), k2 = 1f - MathF.Exp(-dt / SleepTau2), worst = 0f;
        Quaternion inv = Quaternion.Inverse(_pelRNow);
        foreach (SimChain c in Chains)
        {
            if (!Sleeper(c)) continue;
            if (c.SlEma == null) { c.SlEma = new Vector3[c.N]; c.SlEma2 = new Vector3[c.N]; c.SlLocal = new Vector3[c.N]; c.SlV = new Vector3[c.N]; c.SlTouch = new bool[c.N]; }
            for (int i = 1; i < c.N; i++)
            {
                Vector3 l = Vector3.Transform(c.X[i] - _pelPNow, inv);
                if (!_slHas) { c.SlEma[i] = c.SlEma2[i] = l; continue; }
                c.SlEma[i] += (l - c.SlEma[i]) * k;
                c.SlEma2[i] += (c.SlEma[i] - c.SlEma2[i]) * k2;
                worst = MathF.Max(worst, (c.SlEma[i] - c.SlEma2[i]).LengthSquared());
            }
        }
        _calm = _slHas && worst < SleepD * SleepD;
        _slHas = true;
    }

    /// 加速度上限：原形每节这一帧的速度变化里最猛那节超过 maxAccel × dt 时，整束按同一比例只感觉到这么多，其余直接加给头发跟着走
    /// ⚠️ 整束一个比例，别一节一节削：离转轴远的下半截会削得最多、像被身体整块带走
    void Limit(float dt)
    {
        bool any = false;
        foreach (SimChain c in Chains) any |= c.Live && c.P.maxAccel > 0f;
        if (!any) return;
        foreach (SimChain c in Chains)
        {
            c.HasFP = c.Live && FramePose(c, false) && FramePose(c, true);
            if (!c.HasFP || c.P.maxAccel <= 0f) { c.HasFV = false; continue; }
            float cap = c.P.maxAccel * dt, worst = 0f;
            for (int i = 1; i < c.N; i++)
            {
                Vector3 v = (c.FT1[i] - c.FT0[i]) / dt;
                c.FD[i] = c.HasFV ? v - c.FV[i] : Vector3.Zero;
                worst = MathF.Max(worst, c.FD[i].Length());
                c.FV[i] = v;
            }
            if (worst > cap)
            {
                float k = 1f - cap / worst;
                for (int i = 1; i < c.N; i++) c.V[i] += c.FD[i] * k;
            }
            c.HasFV = true;
        }
    }

    /// 这条链的原形在这一帧开头 / 末尾的每节位置和骨朝向（分叉的接在父链同一时刻的原形上）
    static bool FramePose(SimChain c, bool end)
    {
        Vector3 p;
        Quaternion b;
        if (c.Parent == null)
        {
            p = end ? c.RootNow : c.Root0;
            b = end ? c.DriveNow : c.Drive0;
        }
        else
        {
            SimChain q = c.Parent;
            if (!q.HasFP) return false;
            Vector3[] qx = end ? q.FT1 : q.FT0;
            Quaternion[] qr = end ? q.FR1 : q.FR0;
            p = qx[c.ParentAt] + Vector3.Transform(c.RootOff, qr[c.ParentAt]);
            b = Quaternion.Normalize(qr[c.ParentAt] * c.RootRot);
        }
        RestPose(c, p, b, end ? c.FT1 : c.FT0, end ? c.FR1 : c.FR0);
        return true;
    }

    /// 碰撞表里负数的（静止就埋在大腿碰撞体里的节）：按这一刻（换装那一刻）离胶囊轴的距离 − ThinGap 定这一节碰多细，
    /// 这一刻就刚好不碰（角色页叉着腿换装也不会被顶开）；细过 ThinMin 的不碰。restFit 的链：四肢碰撞体（放在骨线上的）全部这样量，
    /// 这一刻离得不够 ThinGap 的收小（可以收成负数 = 碰细一点的）。骨和链都已经按这一刻填好 / 量好以后调一次
    internal void MeasureThin()
    {
        foreach (SimCol col in Cols) col.Refresh();
        GroupAxis();
        _hemAny = false;
        _hemUp = Pelvis != null && Pelvis.Ok ? Vector3.Transform(Vector3.UnitY, Quaternion.Inverse(Pelvis.R)) : Vector3.UnitY;
        foreach (SimChain c in Chains)
        {
            if (!c.Ready) continue;
            bool fit = c.P.restFit > 0f, kin = c.P.kinClear > 0f;
            for (int i = 1; i < c.N; i++)
                for (int k = 0; k < c.Hit[i].Length; k++)
                {
                    float hr = c.HitR[i][k];
                    SimCol col = Cols[c.Hit[i][k]];
                    if (c.P.drape > 0f)         // 裙子模式：垂搭原形这一节要离这个碰撞体的轴多远（趁 HitR 还没被下面改掉先量）
                    {
                        if (c.DrNeed[i].Length != c.Hit[i].Length) c.DrNeed[i] = new float[c.Hit[i].Length];
                        c.DrNeed[i][k] = DrNeedOf(c, i, k, col, hr);
                    }
                    if (hr != 0f && kin && col.From != null && !col.Box)    // 假物理骨骼：关节上的球不碰（放在骨线上是偏的），腿上的胶囊只在转出来的位置里面留一层兜底
                    {
                        c.HitR[i][k] = col.T0 == col.T1 ? 0f : KinSafeR(c, i, k, col, hr);
                        continue;
                    }
                    if (hr == 0f || (hr > 0f && !(fit && col.From != null))) continue;
                    if (col.Box || !col.Live) { if (hr < 0f) c.HitR[i][k] = 0f; continue; }
                    float d = (c.X[i] - M.OnSegment(c.X[i], col.ANow, col.BNow)).Length();
                    float r = d - col.Radius - ThinGap;
                    if (hr > 0f && r >= hr) continue;                   // 本来就离得够远：照配置
                    c.HitR[i][k] = col.Radius + r < ThinMin ? 0f : r > 0f ? r : MathF.Min(r, -1e-4f);
                }
            if (c.P.drape > 0f) DrIndex(c);
            HemPre(c);
            _hemAny |= c.P.linkFit > 0f && c.Links != null;
            c.KinThigh = KinThighOf(c);
        }
        Mesh?.Init(this);       // 衣服互穿：采样点按这一刻的静止形状还原、存成骨局部偏移
    }

    /// drapeOwn 的链：同一个挂点的算一片，弯轴取整片平均 —— 各弯各的平面会从肩膀两边拱出去，或者越让越散、中间裂开一条缝
    void GroupAxis()
    {
        foreach (SimChain c in Chains)
        {
            c.BendAxis = Vector3.Zero;
            if (c.P.drapeOwn <= 0f || c.OwnAxis == Vector3.Zero) continue;
            Vector3 sum = Vector3.Zero;
            foreach (SimChain o in Chains)
                if (o.Anchor == c.Anchor && o.P.drapeOwn > 0f) sum += Vector3.Transform(o.OwnAxis, o.RootRot);
            c.BendAxis = M.Dir(Vector3.Transform(sum, Quaternion.Inverse(c.RootRot)), c.OwnAxis);
        }
    }

    /// kinSideMax 的链：换装那一刻离链根最近的那条大腿胶囊（= 同侧那条）；没开 / 找不到 = -1
    int KinThighOf(SimChain c)
    {
        if (c.P.kinSideMax <= 0f || c.P.kinClear <= 0f || c.P.drape > 0f || c.Parent != null) return -1;
        int best = -1;
        float bd = float.MaxValue;
        for (int k = 0; k < Cols.Count; k++)
        {
            SimCol col = Cols[k];
            if (!col.Thigh || col.Box || col.T0 == col.T1 || !col.Live) continue;
            float d = (col.From.P - c.X[0]).LengthSquared();
            if (d < bd) { bd = d; best = k; }
        }
        return best;
    }

    /// 换装时存好下摆（hemFrom 起）对大腿胶囊的两套：站着 = 刚量好的；弯下去 = 原形离胶囊表面至少 hemClear（只改比这近的格），碰撞面在它里面 hemSafe
    void HemPre(SimChain c)
    {
        c.Hem = null;
        c.HemF = -1f;
        int from = (int)c.P.hemFrom;
        if ((from <= 0 && c.P.hemKnee <= 0f) || c.P.drape <= 0f) return;
        var list = new List<HemFix>();
        for (int i = 1; c.P.hemKnee > 0f && i < c.N; i++)          // 小腿 / 脚：只收原形要离的距离，碰撞面不动
            for (int k = 0; k < c.Hit[i].Length && k < c.DrNeed[i].Length; k++)
            {
                SimCol col = Cols[c.Hit[i][k]];
                float need0 = c.DrNeed[i][k], need1 = col.Radius + c.P.hemKnee;
                if (!col.Leg || col.Thigh || col.Box || need0 <= need1) continue;
                list.Add(new HemFix { I = i, K = k, Need0 = need0, Need1 = need1, R0 = c.HitR[i][k], R1 = c.HitR[i][k] });
            }
        if (from <= 0) from = c.N;
        for (int i = from; i < c.N; i++)
            for (int k = 0; k < c.Hit[i].Length && k < c.DrNeed[i].Length; k++)
            {
                SimCol col = Cols[c.Hit[i][k]];
                float need0 = c.DrNeed[i][k], need1 = col.Radius + c.P.hemClear;
                if (!col.Thigh || col.Box || col.T0 == col.T1 || need0 <= 0f || c.HitR[i][k] == 0f || need1 <= need0) continue;
                list.Add(new HemFix { I = i, K = k, Need0 = need0, Need1 = need1, R0 = c.HitR[i][k], R1 = MathF.Max(c.HitR[i][k], need1 - c.P.hemSafe - col.Radius) });
            }
        if (list.Count == 0) return;
        c.Hem = list.ToArray();
        _hemAny = true;
    }

    /// 每帧：按两条大腿弯了多少（HemOpen），下摆那几格在站着 / 弯下去两套之间取（f = 0 时和没开一模一样）
    void HemBend()
    {
        if (!_hemAny) return;
        float f = _fold = HemOpen();
        foreach (SimChain c in Chains)
        {
            if (c.Hem == null || c.HemF == f) continue;
            c.HemF = f;
            foreach (HemFix e in c.Hem)
            {
                c.DrNeed[e.I][e.K] = e.Need0 + (e.Need1 - e.Need0) * f;
                float r = e.R0 + (e.R1 - e.R0) * f;
                c.HitR[e.I][e.K] = MathF.Abs(r) < 1e-5f ? 1e-5f : r;     // 0 = 不碰，别正好落在 0 上
            }
        }
    }

    /// 两条大腿（胯 → 膝）里离胯的「下」转得少的那条转了几度，HemLo～HemHi 平滑成 0～1；胯 / 大腿读不到 = 0
    float HemOpen()
    {
        if (!_pelOk) return 0f;
        Vector3 down = -Vector3.Transform(_hemUp, _pelRNow);
        float least = float.MaxValue;
        foreach (SimCol col in Cols)
        {
            if (!col.Thigh || !col.Live || col.Box) continue;
            float m = col.AbNow.Length();
            if (m < 1e-5f) return 0f;
            least = MathF.Min(least, MathF.Acos(Math.Clamp(Vector3.Dot(col.AbNow, down) / m, -1f, 1f)) * (180f / MathF.PI));
        }
        if (least == float.MaxValue) return 0f;
        float t = Math.Clamp((least - HemLo) / (HemHi - HemLo), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// 裙子模式：每节把 DrNeed > 0 的那几个挑出来（试角度时只看它们，结果不变）
    static void DrIndex(SimChain c)
    {
        var list = new List<int>();
        for (int i = 1; i < c.N; i++)
        {
            list.Clear();
            for (int k = 0; k < c.DrNeed[i].Length; k++)
                if (c.DrNeed[i][k] > 0f) list.Add(k);
            c.DrIdx[i] = list.ToArray();
        }
    }

    /// 裙子模式：垂搭原形的第 i 节要离碰撞体 col 的轴多远（米；0 = 不管）。腿上的胶囊 = 半径 + drape，PMX 站姿时就比这近的只要求不比站姿更近；
    /// 躯干胶囊 = 这一节碰它的那层再外面一点；关节球、盒子、胳膊、头不管（交给碰撞）
    static float DrNeedOf(SimChain c, int i, int k, SimCol col, float hr)
    {
        if (hr == 0f || col.Box) return 0f;
        if (col.From != null)
        {
            if (!col.Leg || col.T0 == col.T1) return 0f;
            float need = col.Radius + c.P.drape, bind = k < c.HitBind[i].Length ? c.HitBind[i][k] : 0f;
            return bind > 0f ? MathF.Min(need, bind) : need;
        }
        if (!col.Torso || hr <= 0f) return 0f;
        return col.Radius + hr + DrSkin;
    }

    /// 假物理骨骼的链对腿上胶囊的兜底碰撞：碰撞面放在「转出来要到的地方」往里 kinClear × (1 − KinSafe)（站姿就埋着的跟着往里收 = 碰细一点的胶囊），
    /// 不比配置写的粗；细到 ThinMin 以下就不碰
    static float KinSafeR(SimChain c, int i, int k, SimCol col, float hr)
    {
        float need = col.Radius + c.P.kinClear, bind = k < c.HitBind[i].Length ? c.HitBind[i][k] : 0f;
        if (bind > 0f) need = MathF.Min(need, bind);
        float r = need - c.P.kinClear * (1f - KinSafe) - col.Radius;
        if (hr > 0f) r = MathF.Min(r, hr);
        if (col.Radius + r < ThinMin) return 0f;
        return MathF.Abs(r) < 1e-5f ? 1e-5f : r;
    }

    /// 整套回原形（瞬移、复活、刚建好、离得太远又回来）
    internal void ResetAll()
    {
        foreach (SimChain c in Chains) Anchor(c);
        foreach (SimCol col in Cols) { col.Refresh(); col.Has0 = false; }
        KinClear(0f, true);
        Drape(0f, true);
        foreach (SimChain c in Chains)
        {
            if (!c.Live) continue;
            if (c.Parent == null) { c.RootPos = c.RootNow; c.Drive = c.DriveNow; }
            else Follow(c);
            Rest(c);
        }
        _pelHas = false;        // 胯从这一刻重新算起，里层按原形重新记
        PelvisNow();
        foreach (SimChain c in Chains) if (c.Live && c.PelLocal != null) Snap(c);
        _seen = false;
        _plateWarm = PlateWarm;
        _still = 0f;        // 睡眠从头算
        _asleep = _calm = _slHas = false;
        Mesh?.Off();        // 回原形：显示 = 物理
    }

    /// 原点挪了 d（人物走远了）：所有位置一起平移，物理状态不变
    internal void Shift(Vector3 d)
    {
        foreach (SimChain c in Chains)
        {
            for (int i = 0; i < c.N; i++) { c.X[i] -= d; c.TgtPrev[i] -= d; c.DT0[i] -= d; c.DT1[i] -= d; }
            c.RootPos -= d; c.RootNow -= d; c.Root0 -= d;
        }
        foreach (SimCol col in Cols) { col.A -= d; col.B -= d; col.ANow -= d; col.BNow -= d; col.A0 -= d; col.B0 -= d; col.Seg(); col.SegStep(); col.Bound(); }
        _pelP0 -= d; _pelPNow -= d; _pelP -= d;     // 里层记的是胯局部坐标，不用挪
        _lastPelvis -= d;
        _lastRoot -= d;
        GroundP -= d;
    }

    /// 胯一帧挪得太远 = 瞬移
    bool Jumped()
    {
        if (Pelvis == null || !Pelvis.Ok) return false;
        bool jump = _seen && (Pelvis.P - _lastPelvis).LengthSquared() > Teleport * Teleport;
        _lastPelvis = Pelvis.P;
        _seen = true;
        return jump;
    }

    /// 链根这一帧末该在哪（顶层链 = 挂点 × 静止偏移，链根骨被挪着的照它的实际位置；分叉的跟父链，算的时候再取）
    void Anchor(SimChain c)
    {
        if (c.Parent != null)
        {
            c.Live = c.Ready && c.Parent.Live;
            return;
        }
        c.Live = c.Ready && c.Anchor != null && c.Anchor.Ok;
        if (!c.Live) return;
        c.RootNow = c.RootBone != null && c.RootBone.Ok ? c.RootBone.P : c.Anchor.P + Vector3.Transform(c.RootOff, c.Anchor.R);
        Quaternion a = c.Follow == null ? c.Anchor.R : FollowFrame(c, c.Anchor.R);
        c.DriveNow = Quaternion.Normalize(a * c.RootRot);
        if (c.P.hang > 0f) Hang(c);
    }

    /// 挂点歪了：原形整条转回去，让它的「上」对回世界的上（扶 hang 成）—— 低头 / 弯腰时长发和大衣还是垂着，不像板子一样跟着翘起来
    void Hang(SimChain c)
    {
        Vector3 up = M.Dir(Vector3.Transform(c.UpHang, c.DriveNow), Vector3.UnitY);
        float y = c.P.hangPel > 0f && c.HasBody && Pelvis != null && Pelvis.Ok ? Vector3.Transform(c.UpLocalA, Pelvis.R).Y : up.Y, w = c.P.hang * Ramp((y - HangOff) / (HangFull - HangOff));
        c.HangRot = w > 0f ? Quaternion.Slerp(Quaternion.Identity, M.FromTo(up, Vector3.UnitY), w) : Quaternion.Identity;
        if (w > 0f) c.DriveNow = Quaternion.Normalize(c.HangRot * c.DriveNow);
    }

    /// 裙子跟大腿：挂点朝向再叠上每根要跟的骨「相对挂点比静止时多转了多少」× 权重（链根位置不动，只让原形跟着摆）
    static Quaternion FollowFrame(SimChain c, Quaternion a)
    {
        Quaternion inv = Quaternion.Inverse(a), q = a;
        for (int k = 0; k < c.Follow.Length; k++)
        {
            SimBone f = c.Follow[k];
            if (f == null || !f.Ok || c.FollowW[k] <= 0f) continue;
            Quaternion d = Quaternion.Normalize(inv * f.R * Quaternion.Inverse(c.FollowRel0[k]));
            q *= Quaternion.Slerp(Quaternion.Identity, d, c.FollowW[k]);
        }
        return Quaternion.Normalize(q);
    }

    /// <summary>
    /// 假物理骨骼（kinClear 的顶层链）：这一帧末的原形（已叠上跟大腿）绕链根那条水平切线整条往外转，
    /// 转到每节离腿上的胶囊（四肢碰撞体里两端不重合的）表面都至少 kinClear —— 整条一起转、保持笔直，不再被碰撞体只顶中间几节（鼓）。
    /// 横着挨着的链至少跟着转 kinSpread 成（一圈圈往两边传）；往外转得快、收回来慢。snap = 直接到位（整套回原形时）
    /// </summary>
    void KinClear(float dt, bool snap)
    {
        bool any = false;
        foreach (SimChain c in Chains)
        {
            c.KinWant = 0f;
            if (!Kin(c)) continue;
            any = true;
            Vector3 p = c.RootNow;
            Quaternion b = c.DriveNow;
            c.KX[0] = p;
            for (int i = 1; i < c.N; i++)
            {
                p += Vector3.Transform(c.Off[i], b);
                b = Quaternion.Normalize(b * c.LocalRot[i]);
                c.KX[i] = p;
            }
            c.KinAx = KinAxis(c);
            c.KinCap = c.P.kinMax;
            if (c.KinThigh >= 0) KinSide(c);
            c.KinWant = KinWant(c, c.KinAx);
        }
        if (!any) return;
        for (int it = 0; it < KinSpreadIters; it++)      // 每圈只往外传一格（按上一圈的值），两边一样远
        {
            foreach (SimChain c in Chains) c.KinPrev = c.KinWant;
            foreach (SimChain c in Chains)
            {
                if (c.KinPrev <= 0f || c.Links == null || c.P.kinSpread <= 0f) continue;
                foreach (SimChain o in c.Links)
                    if (o != null && Kin(o)) o.KinWant = MathF.Max(o.KinWant, MathF.Min(c.KinPrev * c.P.kinSpread, o.KinCap));
            }
        }
        foreach (SimChain c in Chains)
        {
            if (!Kin(c)) continue;
            if (c.P.kinRate > 0f) { KinTurn(c, dt, snap); continue; }
            float tau = c.KinWant > c.KinAngle ? KinOut : KinIn;
            c.KinAngle = snap || dt <= 0f ? c.KinWant : c.KinAngle + (c.KinWant - c.KinAngle) * (1f - MathF.Exp(-dt / tau));
            if (c.KinAngle > 1e-3f) c.DriveNow = Quaternion.Normalize(M.AngleAxis(c.KinAngle, c.KinAx) * c.DriveNow);
        }
    }

    /// kinRate 的链：转的方向和角度一起往要的那边换，每秒最多 kinRate 度（snap = 直接到位）。
    /// ⚠️ 方向当场换的话，站起来时大腿几十毫秒就过完 KinSide 那 15°，前襟从大腿外侧猛甩回来
    void KinTurn(SimChain c, float dt, bool snap)
    {
        Vector3 want = Vector3.Transform(c.KinAx, Quaternion.Inverse(c.Anchor.R)) * c.KinWant;
        if (snap || dt <= 0f) c.KinVec = want;
        else
        {
            Vector3 d = (want - c.KinVec) * (1f - MathF.Exp(-dt / (c.KinWant > c.KinAngle ? KinOut : KinIn)));
            float m = d.Length(), most = c.P.kinRate * dt;
            c.KinVec += m > most ? d * (most / m) : d;
        }
        c.KinAngle = c.KinVec.Length();
        if (c.KinAngle > 1e-3f) c.DriveNow = Quaternion.Normalize(M.AngleAxis(c.KinAngle, Vector3.Transform(c.KinVec, c.Anchor.R)) * c.DriveNow);
    }

    /// 外套穿腿：同侧大腿抬过 kinSideFrom～kinSideTo（另一条没抬这么高）时，转的轴从「固定往前」平滑换成「往那条大腿外侧」、上限 kinMax → kinSideMax。
    /// 往大腿外侧 = 同侧胯关节离胯中心的水平方向去掉沿原形链的那份；w = 0 时 KinAx / KinCap 原样不动（和没开一模一样）
    void KinSide(SimChain c)
    {
        SimCol th = Cols[c.KinThigh];
        if (!_pelOk || !th.Live) return;
        Vector3 up = Vector3.Normalize(Vector3.Transform(_hemUp, _pelRNow));
        float other = 0f;
        foreach (SimCol col in Cols)
            if (col.Thigh && col.Live && !col.Box && col.T0 != col.T1 && col.From != th.From) other = MathF.Max(other, LiftDeg(col, up));
        float w = Smooth01((LiftDeg(th, up) - c.P.kinSideFrom) / (c.P.kinSideTo - c.P.kinSideFrom))
                * (1f - Smooth01((other - c.P.kinSideFrom) / (c.P.kinSideTo - c.P.kinSideFrom)));
        if (w <= 0f) return;
        Vector3 dir = c.KX[c.N - 1] - c.RootNow, lat = th.From.P - _pelPNow;
        if (dir.LengthSquared() < 1e-8f) return;
        dir = Vector3.Normalize(dir);
        lat -= up * Vector3.Dot(lat, up);
        lat -= dir * Vector3.Dot(lat, dir);
        if (lat.LengthSquared() < 1e-8f) return;
        Vector3 side = Vector3.Normalize(Vector3.Cross(dir, Vector3.Normalize(lat)));      // 绕它正转 = 梢往 lat 那边走
        Vector3 mix = w >= 1f ? side : c.KinAx * (1f - w) + side * w;
        if (mix.LengthSquared() < 1e-6f) return;
        c.KinAx = Vector3.Normalize(mix);
        c.KinCap = c.P.kinMax + (c.P.kinSideMax - c.P.kinMax) * w;
    }

    /// 的门：两条大腿里抬得最高那条离胯的「下」几度（大腿胶囊；胯这一帧没读到 = 0）
    internal float MaxThighLift()
    {
        if (!_pelOk) return 0f;
        Vector3 up = Vector3.Normalize(Vector3.Transform(_hemUp, _pelRNow));
        float m = 0f;
        foreach (SimCol col in Cols)
            if (col.Thigh && col.Live && !col.Box && col.T0 != col.T1) m = MathF.Max(m, LiftDeg(col, up));
        return m;
    }

    /// 大腿胶囊（胯 → 膝）离胯的「下」（= −up）转了几度
    static float LiftDeg(SimCol col, Vector3 up)
    {
        float m = col.AbNow.Length();
        return m < 1e-5f ? 0f : MathF.Acos(Math.Clamp(-Vector3.Dot(col.AbNow, up) / m, -1f, 1f)) * (180f / MathF.PI);
    }

    static float Smooth01(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static bool Kin(SimChain c) => c.Live && c.Parent == null && c.P.kinClear > 0f && c.P.drape <= 0f && c.Anchor != null && c.KinAxisLocal != Vector3.Zero;

    // ───────────────────────── 裙子模式 ─────────────────────────

    const float DrStep = 6f;                // 找角度：每次多弯几度，找到够的再二分 DrBisect 次
    const int DrBisect = 3;                 // 二分几次（6° → 0.75°）
    const float DrTol = 1.5f;               // 上一帧的角度还够、往回退这么多度就不够 = 直接用上一帧的（最多多弯这么多度）
    const float DrOut = 0.02f, DrIn = 0.12f;        // 往外弯 / 落回去的平滑时间（秒）
    const float DrSkin = 0.0025f;           // 原形离躯干碰撞面再多留这么多米（原形不贴着碰撞面，物理的点待在原形上就不会被推）
    const float DrTiltLo = 0.03f, DrTiltHi = 0.5f;  // 挂点歪了多少（sin² 倾角：0.03 ≈ 10°、0.5 = 45°）开始 / 完全「顺着重力垂」
    const float DrLieLo = 0.75f, DrLieHi = 0.97f;   // 胯歪了多少（sin² 倾角：0.75 = 60°、0.97 ≈ 80°）开始 / 完全算「躺平」
    const int DrLinkIters = 2;              // 原形横着连：每排来回几遍

    static bool Dr(SimChain c) => c.Live && c.Parent == null && c.P.drape > 0f && c.Anchor != null && c.KinAxisLocal != Vector3.Zero;

    static bool DrNow(SimChain c, int i) => Dr(c) && i < c.N;

    /// <summary>
    /// 裙子模式：这一帧末的「垂搭原形」—— 从链根往下一节一节放：先按站姿原形的方向（挂点歪了就往重力方向扶，碰地就少扶一点），
    /// 这一节的落点要是进了腿 / 躯干（DrNeed），就只把这一节绕链根那条水平切线往外弯到刚好不进；下一节又从站姿方向重新来（过了腿接着往下垂）。
    /// 一排一排（所有链的第 i 节）算：要弯几度 → 邻居带着弯 → 平滑 → 落点 → 原形横着连。snap = 直接到位（整套回原形时）。
    /// 只给里层 / 不分层的链用（外层开它要先解决两层一起垂时谁在外面）
    /// </summary>
    void Drape(float dt, bool snap)
    {
        int maxN = 0;
        _dr.Clear();
        foreach (SimChain c in Chains)
        {
            if (!Dr(c)) continue;
            _dr.Add(c);
            maxN = Math.Max(maxN, c.N);
            if (c.HasDT && !snap) Array.Copy(c.DT1, c.DT0, c.N);
            DrapeStart(c);
        }
        if (maxN == 0) return;
        bool jump = snap || dt <= 0f;
        float kOut = jump ? 0f : 1f - MathF.Exp(-dt / DrOut), kIn = jump ? 0f : 1f - MathF.Exp(-dt / DrIn);     // 平滑：一帧只算一次
        for (int i = 1; i < maxN; i++)
        {
            foreach (SimChain c in _dr)
                if (i < c.N) c.DrWant[i] = DrapeWant(c, i);
            DrapeSpread(i);
            foreach (SimChain c in _dr)
            {
                if (i >= c.N) continue;
                c.DrA[i] = jump || !c.HasDT ? c.DrWant[i] : c.DrA[i] + (c.DrWant[i] - c.DrA[i]) * (c.DrWant[i] > c.DrA[i] ? (c.P.drapeOut > 0f ? 1f - MathF.Exp(-dt / c.P.drapeOut) : kOut) : kIn);
                c.DrBlock[i] = c.DrWant[i] > 0.5f;
                c.DT1[i] = c.DT1[i - 1] + (c.DrA[i] > 1e-3f ? Vector3.Transform(c.DrD[i], Quaternion.CreateFromAxisAngle(c.DrAxisN, c.DrA[i] * M.Rad)) : c.DrD[i]);
            }
            DrapeLink(i);
        }
        foreach (SimChain c in _dr)
        {
            if (c.HasKids) FramesOf(c, c.DriveNow, c.DT1, c.DR1);      // 原形每根骨的朝向只有挂在它上面的分叉链要用
            if (!c.HasDT || snap) Array.Copy(c.DT1, c.DT0, c.N);
            c.HasDT = true;
        }
    }

    readonly List<SimChain> _dr = new();    // 这一帧开着裙子模式的链（顺序同 Chains；一排一排算时只过它们）

    /// 这条链这一帧的站姿原形每节的步子（KX[i] = 第 i−1 节 → 第 i 节，跟着挂点）、链根、「扶正」的那一转（挂点歪了多少就往回扶多少 × drapeSag：
    /// 站姿的形状整个按重力摆正 —— 裙子的喇叭口还在，只是不再跟着弯下去的上身 / 胯一起翘）、弯的轴（也扶正）
    void DrapeStart(SimChain c)
    {
        c.DT1[0] = c.RootNow;
        Vector3 upW = Vector3.Transform(c.UpLocal, c.DriveNow);
        float up = Math.Clamp(upW.Y, 0f, 1f);
        float tilt = Math.Clamp((1f - up * up - DrTiltLo) / (DrTiltHi - DrTiltLo), 0f, 1f);
        float sag = c.P.drapeSag * tilt * tilt * (3f - 2f * tilt);
        c.DrLie = 0f;
        if (Pelvis != null && Pelvis.Ok)        // 整个人躺平了（胯也横过来）就不扶：少前 2 躺着时裙子基本保持站姿形状跟着身体；弯腰 / 蹲时胯还立着，照扶
        {
            float pu = Math.Clamp(Vector3.Transform(c.UpLocalA, Pelvis.R).Y, 0f, 1f);
            float lie = Math.Clamp((1f - pu * pu - DrLieLo) / (DrLieHi - DrLieLo), 0f, 1f);
            c.DrLie = lie * lie * (3f - 2f * lie);
            if (sag > 0f) sag *= 1f - c.DrLie;
        }
        c.DrSag = sag > 1e-3f;
        c.DrUn = c.DrSag ? Quaternion.Slerp(Quaternion.Identity, M.FromTo(M.Dir(upW, Vector3.UnitY), Vector3.UnitY), sag) : Quaternion.Identity;
        Vector3 axis = c.BendAxis != Vector3.Zero ? Vector3.Normalize(Vector3.Transform(c.BendAxis, c.DriveNow)) : c.P.hangPel > 0f ? Vector3.Transform(KinAxis(c), c.HangRot) : KinAxis(c);
        c.DrAxis = c.DrSag ? Vector3.Transform(axis, c.DrUn) : axis;
        c.DrAxisN = Vector3.Normalize(c.DrAxis);
        Quaternion b = c.DriveNow;
        c.DrDone = false;
        for (int i = 1; i < c.N; i++)
        {
            c.KX[i] = Vector3.Transform(c.Off[i], b);
            c.DrD[i] = c.DrSag ? Vector3.Transform(c.KX[i], c.DrUn) : c.KX[i];      // 先都按扶正后的站姿步子（轮到这一节时 DrapeStep 再管钻地）
            b = Quaternion.Normalize(b * c.LocalRot[i]);
        }
    }

    /// 第 i 节从 p0 出发的步子：站姿的步子按重力扶正；有地面时落点不许钻地 —— 钻了就少扶一点（二分；一点不扶都钻地就不扶，交给碰撞）
    Vector3 DrapeStep(SimChain c, int i, Vector3 p0)
    {
        Vector3 d = c.KX[i];
        if (!c.DrSag) return d;
        Vector3 full = c.DrD[i];        // = DrapeStart 按扶正算好的（轮到这一节之前没人改过）
        if (!GroundOn || Vector3.Dot(p0 + full - GroundP, GroundN) >= c.P.ground) return full;
        float lo = 0f, hi = 1f;
        for (int it = 0; it < 5; it++)
        {
            float mid = 0.5f * (lo + hi);
            Vector3 t = Vector3.Transform(d, Quaternion.Slerp(Quaternion.Identity, c.DrUn, mid));
            if (Vector3.Dot(p0 + t - GroundP, GroundN) >= c.P.ground) lo = mid; else hi = mid;
        }
        return Vector3.Transform(d, Quaternion.Slerp(Quaternion.Identity, c.DrUn, lo));
    }

    /// <summary>
    /// 第 i 节往外弯几度。两步：① 「这一节带着下面整段一起转」（下面按站姿接着排，同 整条转）最少转几度整段都不进身体 —— 但最多转 drapeJoint°
    /// （腿只是迈一步时整段一起让开 = 和整条转一样硬、腿不会从两节之间顶出来；蹲下要转得多，超出的那部分留给下面的节接着弯 = 顺着腿搭上去）；
    /// 一度不转整段就都够 → 这条链从这一节往下都不用弯（DrDone）。② 转到 drapeJoint 这一节自己的落点还进身体，就只为它自己再多弯（到 drapeMax 为止）
    /// </summary>
    float DrapeWant(SimChain c, int i)
    {
        Vector3 p0 = c.DT1[i - 1];
        c.DrD[i] = DrapeStep(c, i, p0);
        if (c.DrDone) return c.DrOwn[i] = 0f;
        float joint = MathF.Min(c.P.drapeJoint, c.P.drapeMax), h = c.DrOwn[i];
        if (h <= DrTol && DrEval(c, i, p0, 0f, joint > 0f) <= 0f)     // 上一帧没怎么弯才先试「不弯」（被腿顶着的不白试）
        {
            if (joint > 0f) c.DrDone = true;
            return c.DrOwn[i] = 0f;
        }
        if (joint > 0f && h <= joint + DrTol)       // 上一帧「整段一起转」就够了才先试它（上一帧就超了的直接一节节弯）
        {
            float all = DrSearch(c, i, p0, joint, true, out bool ok);
            if (ok)
            {
                if (all <= 0f) c.DrDone = true;
                return c.DrOwn[i] = all;
            }
            if (DrEval(c, i, p0, joint, false) <= 0f) return c.DrOwn[i] = joint;
        }
        return c.DrOwn[i] = DrSearch(c, i, p0, c.P.drapeMax, false, out _);
    }

    /// <summary>
    /// 从这一节上一帧自己要的角度 h 接着找（不是从 0 细找）：h 够、h − DrTol 不够 = 和上一帧差不多，直接用 h（两次）；
    /// h 够、往回也够 = 腿在让开：每 DrStep° 往回找到第一个不够的；h 不够 = 腿在顶过来：每 DrStep° 往外找到第一个够的；然后二分 DrBisect 次。
    /// 弯到 max 都不够：ok = false，返回差得最少的角度（all = 连下面整段一起看）
    /// </summary>
    float DrSearch(SimChain c, int i, Vector3 p0, float max, bool all, out bool ok)
    {
        ok = true;
        float h = MathF.Min(c.DrOwn[i], max), lo = 0f, hi;
        if (h > 0f && DrEval(c, i, p0, h, all) <= 0f)
        {
            float t = h - DrTol;
            if (t <= 0f || DrEval(c, i, p0, t, all) > 0f) return h;
            hi = t;
            for (t = hi - DrStep; t > 0f; t -= DrStep)
            {
                if (DrEval(c, i, p0, t, all) > 0f) { lo = t; break; }
                hi = t;
            }
            if (lo <= 0f && DrEval(c, i, p0, 0f, all) <= 0f) return 0f;       // 一路退到底都够：腿走了，看看是不是一点都不用弯
        }
        else
        {
            lo = h;
            float best = h, bestShort = h > 0f ? float.MaxValue : DrEval(c, i, p0, 0f, all, true);
            if (h <= 0f && bestShort <= 0f) return 0f;
            for (float t = h + DrStep; ; t += DrStep)
            {
                float deg = MathF.Min(t, max), s = DrEval(c, i, p0, deg, all, true);
                if (s <= 0f) { hi = deg; break; }
                if (s < bestShort) { bestShort = s; best = deg; }
                lo = deg;
                if (deg < max) continue;
                if (h > 0f && c.P.drapeRetry > 0f) { c.DrOwn[i] = 0f; return DrSearch(c, i, p0, max, all, out ok); }
                ok = false;
                return best;
            }
        }
        for (int it = 0; it < DrBisect; it++)
        {
            float mid = 0.5f * (lo + hi);
            if (DrEval(c, i, p0, mid, all) <= 0f) hi = mid; else lo = mid;
        }
        return hi;
    }

    /// 第 i 节（all = 连同下面按站姿接着排的每一节）绕 p0 往外转 deg° 以后，最差的还差多少米（≤ 0 = 都够）。
    /// full = false 时只保证正负对（有一节不够就不往下量了）；要比「差得最少」的才给 true
    float DrEval(SimChain c, int i, Vector3 p0, float deg, bool all, bool full = false)
    {
        Quaternion q = deg > 0f ? Quaternion.CreateFromAxisAngle(c.DrAxisN, deg * M.Rad) : Quaternion.Identity;
        Vector3 acc = c.DrD[i];
        float worst = DrShort(c, i, p0 + (deg > 0f ? Vector3.Transform(acc, q) : acc), full);
        if (!all || (worst > 0f && !full)) return worst;
        for (int j = i + 1; j < c.N; j++)
        {
            acc += c.DrD[j];
            float s = DrShort(c, j, p0 + (deg > 0f ? Vector3.Transform(acc, q) : acc), full);
            if (s <= worst) continue;
            worst = s;
            if (worst > 0f && !full) return worst;
        }
        return worst;
    }

    /// 垂搭原形的第 i 节放在 x：离它要绕开的碰撞体（这一帧末的位置）最差的还差多少米（≤ 0 = 都够）；full = false 时只保证正负对（有一个不够就不往下量了）
    float DrShort(SimChain c, int i, Vector3 x, bool full)
    {
        int[] hit = c.Hit[i], idx = c.DrIdx[i];
        float[] need = c.DrNeed[i];
        float worst = float.MinValue, cut = c.P.hemKnee > 0f ? 1f - (1f - c.P.hemCut) * _fold : 1f;
        foreach (int k in idx)
        {
            SimCol col = Cols[hit[k]];
            if (!col.Live) continue;
            float s = need[k] - (x - (cut < 1f && col.Thigh ? M.OnSegment(x, col.ANow, col.AbNow * cut, col.DenNow * cut * cut) : M.OnSegment(x, col.ANow, col.AbNow, col.DenNow))).Length();
            if (!(s > worst)) continue;
            worst = s;
            if (worst > 0f && !full) return worst;
        }
        return worst;
    }

    /// 邻居带着弯：第 i 排，一条被顶着弯了，横着挨着的至少跟着弯 drapeSpread 成、最多 drapeSpreadMax 度（往两边传 KinSpreadIters 圈）
    void DrapeSpread(int i)
    {
        for (int it = 0; it < KinSpreadIters; it++)
        {
            bool any = false;
            foreach (SimChain c in _dr)
                if (i < c.N) { c.DrPrev[i] = c.DrWant[i]; any |= c.DrWant[i] > 0f && c.P.drapeSpread > 0f && c.Links != null; }
            if (!any) return;
            foreach (SimChain c in _dr)
            {
                if (i >= c.N || c.DrPrev[i] <= 0f || c.Links == null || c.P.drapeSpread <= 0f) continue;
                foreach (SimChain o in c.Links)
                    if (o != null && DrNow(o, i)) o.DrWant[i] = MathF.Max(o.DrWant[i], MathF.Min(MathF.Min(c.DrPrev[i] * c.P.drapeSpread, c.P.drapeSpreadMax), o.P.drapeMax));
            }
        }
    }

    /// 原形横着连：第 i 排相邻两条的落点比站好时拉开超过 drapeLink 成，没被身体顶着的那条往被顶着的靠（都没被顶 = 各挪一半），再把这一节的长度找回来。
    /// 两条都被顶着弯：躺平了才拉（按躺平几成，各挪一半）—— 趴下时不拉，原形能拉开几厘米、保持形状永远够不着 → 抽搐；站 / 蹲 / 半跪照旧不拉
    void DrapeLink(int i)
    {
        for (int it = 0; it < DrLinkIters; it++)
            foreach (SimChain c in _dr)
            {
                if (i >= c.N || c.Links == null || c.LinkL0 == null || c.P.drapeLink <= 0f) continue;
                bool[] skip = c.PairSkip();
                for (int j = 0; j < c.Links.Length; j++)
                {
                    SimChain o = c.Links[j];
                    float[] l0 = c.LinkL0[j];
                    if (o == null || skip[j] || l0 == null || !DrNow(o, i) || i >= l0.Length || o.P.drapeLink <= 0f) continue;     // 每对只做一次
                    Vector3 d = o.DT1[i] - c.DT1[i];
                    float lim = l0[i] * (1f + 0.5f * (c.P.drapeLink + o.P.drapeLink));
                    if (d.LengthSquared() < lim * lim * 0.9999f) continue;      // 粗比：明显没拉到上限（下面那句本来也会 continue），不用开方
                    float m = d.Length();
                    if (m <= lim || m < 1e-6f) continue;
                    bool bc = c.DrBlock[i], bo = o.DrBlock[i];
                    float k = bc && bo && c.P.hangPel <= 0f ? MathF.Min(c.DrLie, o.DrLie) : 1f;
                    if (k <= 0f) continue;
                    float wc = bc == bo ? 0.5f : bc ? 0f : 1f;
                    Vector3 fix = d * ((m - lim) / m);
                    if (k < 1f) fix *= k;
                    if (wc > 0f) c.DT1[i] = c.DT1[i - 1] + M.Dir(c.DT1[i] + fix * wc - c.DT1[i - 1], c.DrD[i]) * c.Len[i];
                    if (wc < 1f) o.DT1[i] = o.DT1[i - 1] + M.Dir(o.DT1[i] - fix * (1f - wc) - o.DT1[i - 1], o.DrD[i]) * o.Len[i];
                }
            }
    }

    /// 按给定的每节位置算每根骨的朝向（同 Frames，不碰状态）
    static void FramesOf(SimChain c, Quaternion drive, Vector3[] x, Quaternion[] r)
    {
        Quaternion b = drive;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 tdir = M.Dir(Vector3.Transform(c.Off[i], b), Vector3.UnitY);
            Quaternion fin = Quaternion.Normalize(M.FromTo(tdir, M.Dir(x[i] - x[i - 1], tdir)) * b);
            r[i - 1] = fin;
            b = Quaternion.Normalize(fin * c.LocalRot[i]);
        }
        r[c.N - 1] = b;
    }

    static Vector3 KinAxis(SimChain c) => Vector3.Normalize(Vector3.Transform(c.KinAxisLocal, c.Anchor.R));

    /// 最少往外转几度才够：先看不转够不够，再每 KinStep° 试到第一个够的、和上一个之间二分；转到这条链的 kinMax 都不够就取差得最少的那个角度
    float KinWant(SimChain c, Vector3 axis)
    {
        if (KinShort(c, axis, 0f) <= 0f) return 0f;
        float lo = 0f, best = 0f, bestShort = float.MaxValue, max = c.KinCap;
        int tries = (int)MathF.Ceiling(max / KinStep - 1e-3f);     // 最后一次正好试到 kinMax（不是 KinStep 的整数倍也试到）
        for (int t = 1; t <= tries; t++)
        {
            float deg = MathF.Min(t * KinStep, max);
            float s = KinShort(c, axis, deg);
            if (s <= 0f)
            {
                float hi = deg;
                for (int it = 0; it < 5; it++)
                {
                    float mid = 0.5f * (lo + hi);
                    if (KinShort(c, axis, mid) <= 0f) hi = mid; else lo = mid;
                }
                return hi;
            }
            if (s < bestShort) { bestShort = s; best = deg; }
            lo = deg;
        }
        return best;
    }

    /// 原形绕链根转 deg° 以后，离腿上胶囊（这一节本来就碰的）最差的那一节还差多少米（≤ 0 = 都够了）。
    /// 够 = 离胶囊表面 kinClear，但 PMX 站姿时就比这近的节（胶囊比真腿粗，站直就埋着）只要求不比站姿时更近 —— 站直时官方形状一点不转
    float KinShort(SimChain c, Vector3 axis, float deg)
    {
        Quaternion q = deg > 0f ? M.AngleAxis(deg, axis) : Quaternion.Identity;
        float worst = float.MinValue;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 x = c.RootNow + Vector3.Transform(c.KX[i] - c.RootNow, q);
            int[] hit = c.Hit[i];
            float[] bind = c.HitBind[i];
            for (int k = 0; k < hit.Length; k++)
            {
                SimCol col = Cols[hit[k]];
                if (c.HitR[i][k] == 0f || !col.Live || col.From == null || col.Box || col.T0 == col.T1) continue;
                float need = col.Radius + c.P.kinClear;
                if (k < bind.Length && bind[k] > 0f) need = MathF.Min(need, bind[k]);
                float s = need - (x - M.OnSegment(x, col.ANow, col.AbNow, col.DenNow)).Length();
                if (s > worst) worst = s;
            }
        }
        return worst;
    }

    /// 一条链摆成原形：从链根往下按静止的相对关系一节节放，速度清零
    static void Rest(SimChain c)
    {
        Vector3 p = c.RootPos;
        Quaternion b = c.Drive;
        c.X[0] = p;
        for (int i = 1; i < c.N; i++)
        {
            c.Rot[i - 1] = b;
            p += Vector3.Transform(c.Off[i], b);
            b = Quaternion.Normalize(b * c.LocalRot[i]);
            c.X[i] = p;
        }
        c.Rot[c.N - 1] = b;
        if (Dr(c) && c.HasDT)       // 裙子模式：回原形 = 回到垂搭原形（已经绕开腿的）
        {
            Array.Copy(c.DT1, c.X, c.N);
            FramesOf(c, c.Drive, c.X, c.Rot);
        }
        Array.Clear(c.V);
        Array.Clear(c.Touch);
        c.Asleep = false;
        c.Has0 = false;
        c.HasTgt = false;
        c.HasFV = false;
    }

    /// 这一帧开始：第一次的链根 / 碰撞体没有「上一帧末」，就当成这一帧的
    void Begin()
    {
        foreach (SimChain c in Chains)
        {
            if (!c.Live || c.Parent != null || c.Has0) continue;
            c.Root0 = c.RootNow;
            c.Drive0 = c.DriveNow;
        }
        foreach (SimCol col in Cols)
        {
            if (!col.Live || col.Has0) continue;
            col.A0 = col.ANow;
            col.B0 = col.BNow;
            col.Q0 = col.QNow;
        }
    }

    /// 这一帧结束：记下这一帧末的链根 / 碰撞体，查坏值（有就整条回原形，绝不把坏值写进骨）
    void End()
    {
        foreach (SimChain c in Chains)
        {
            if (!c.Live) continue;
            c.Root0 = c.RootPos;
            c.Drive0 = c.Drive;
            c.Has0 = true;
            if (Bad(c)) Rest(c);
        }
        foreach (SimCol col in Cols)
        {
            col.Has0 = col.Live;
            col.A0 = col.ANow;
            col.B0 = col.BNow;
            col.Q0 = col.QNow;
        }
        if (_pelOk) { _pelP0 = _pelPNow; _pelR0 = _pelRNow; }     // 
    }

    static bool Bad(SimChain c)
    {
        for (int i = 0; i < c.N; i++)
            if (M.Bad(c.X[i]) || M.Bad(c.V[i]) || M.Bad(c.Rot[i])) return true;
        return false;
    }

    /// 第 a（0～1）份小步时碰撞体在哪：从上一帧末过渡到这一帧末（不然这一帧身体动的那一下全算在第一小步，24z）
    void ColsAt(float a)
    {
        foreach (SimCol col in Cols)
        {
            if (!col.Live) continue;
            bool end = a >= 1f;
            col.A = end ? col.ANow : Vector3.Lerp(col.A0, col.ANow, a);
            col.B = end ? col.BNow : Vector3.Lerp(col.B0, col.BNow, a);
            if (col.Box) col.Q = end ? col.QNow : Quaternion.Normalize(Quaternion.Slerp(col.Q0, col.QNow, a));
            else col.SegStep();
            col.Bound();
        }
    }

    /// 这一帧末的胯（里层记局部坐标、外层换回来都按它）；第一次 / 回原形后没有上一帧末，就当成这一帧的
    void PelvisNow()
    {
        _pelOk = Pelvis != null && Pelvis.Ok;
        if (!_pelOk) return;
        _pelPNow = Pelvis.P;
        _pelRNow = Pelvis.R;
        if (!_pelHas) { _pelP0 = _pelPNow; _pelR0 = _pelRNow; _pelHas = true; }
        _pelP = _pelPNow;
        _pelR = _pelRNow;
        _pelInv = Quaternion.Inverse(_pelR);
    }

    /// 第 a（0～1）份小步时胯在哪：从上一帧末过渡到这一帧末（同 ColsAt）
    void PelvisAt(float a)
    {
        if (!_pelOk) return;
        _pelP = a >= 1f ? _pelPNow : Vector3.Lerp(_pelP0, _pelPNow, a);
        _pelR = a >= 1f ? _pelRNow : Quaternion.Normalize(Quaternion.Slerp(_pelR0, _pelRNow, a));
        _pelInv = Quaternion.Inverse(_pelR);
    }

    /// 当里层的链：每节记成这一小步胯的局部坐标（外层不管在哪份物理里，都按自己那边同一时刻的胯换回来）
    void Snap(SimChain c)
    {
        if (!_pelOk) return;
        Quaternion inv = _pelInv;
        for (int i = 0; i < c.N && i < c.PelLocal.Length; i++) c.PelLocal[i] = Vector3.Transform(c.X[i] - _pelP, inv);
        c.HasPelLocal = true;
    }

    /// <summary>
    /// 里层顶外层：外层这一节（x）待在里层两条链外面 —— 每条里层链上找和 x 一样高（沿胯的「上」）的那一点，沿那条链往外的水平方向比，
    /// 比 PMX 站姿时的距离近了就往外推（两条按权重混）。里层没记好 / x 比它链根还高 / 比下摆低过外层一节，这条就不管
    /// </summary>
    Vector3 LayerOut(SimChain c, int i, Vector3 x, float h)
    {
        SimChain a = c.LayerA[i], b = c.LayerB[i];
        if ((a == null && b == null) || !_pelOk) return x;
        Vector3 xl = Vector3.Transform(x - _pelP, _pelInv);
        bool rad = c.LayerRadial;
        float sa = rad ? LayerShortR(a, xl, c.Len[i], c.LayerGa[i]) : LayerShort(a, xl, c.Len[i], c.LayerGa[i]);
        float sb = rad ? LayerShortR(b, xl, c.Len[i], c.LayerGb[i]) : LayerShort(b, xl, c.Len[i], c.LayerGb[i]);
        bool na = float.IsNaN(sa), nb = float.IsNaN(sb);
        if (na && nb) return x;
        float wa = na ? 0f : nb ? 1f : c.LayerW[i];
        float need = (na ? 0f : sa * wa) + (nb ? 0f : sb * (1f - wa));
        Vector3 dir = rad ? Flat(xl, (a ?? b).UpLocalA) : (na ? Vector3.Zero : a.OutLocal * wa) + (nb ? Vector3.Zero : b.OutLocal * (1f - wa));
        if (need <= 1e-5f || dir.LengthSquared() < 1e-8f || !LayerFacing(c, i, a, b, xl)) return x;     // 方位放最后看：多数时候根本不用推
        xl += Vector3.Normalize(dir) * MathF.Min(need, LayerPushV * h);
        return _pelP + Vector3.Transform(xl, _pelR);
    }

    /// 外层这一节（胯局部坐标）现在的方位还在配对的两条里层链附近（两条之间、往外再宽 LayerFacingDeg）才顶 ——
    /// 自由甩的挂件（编绳 / 徽章）甩到侧面时，按正前那两条去顶就是往错的方向推（原地转圈时会抖）
    static bool LayerFacing(SimChain c, int i, SimChain a, SimChain b, Vector3 xl)
    {
        SimChain s = a ?? b;
        Vector3 up = s.UpLocalA, hx = xl - up * Vector3.Dot(xl, up);
        if (hx.LengthSquared() < 1e-8f) return false;
        hx = Vector3.Normalize(hx);
        Vector3 oa = (a ?? b).OutLocal, ob = (b ?? a).OutLocal;
        float span = Span(c, i, oa, ob), tol = LayerFacingDeg;
        return M.Angle(hx, oa) <= span + tol && M.Angle(hx, ob) <= span + tol;
    }

    /// 配对的两条里层链往外的方向夹多少度：两个方向和上次一模一样就用上次算的（换装以后不变，不用每小步每遍现算反余弦；结果一位不差）
    static float Span(SimChain c, int i, Vector3 oa, Vector3 ob)
    {
        if (c.SpanOk == null) { c.SpanOk = new bool[c.N]; c.SpanVal = new float[c.N]; c.SpanA = new Vector3[c.N]; c.SpanB = new Vector3[c.N]; }
        if (c.SpanOk[i] && c.SpanA[i] == oa && c.SpanB[i] == ob) return c.SpanVal[i];
        c.SpanVal[i] = M.Angle(oa, ob);
        c.SpanA[i] = oa; c.SpanB[i] = ob; c.SpanOk[i] = true;
        return c.SpanVal[i];
    }

    /// 外层一节（胯局部坐标 xl）离里层链 s 还差几米才够 gap（≤ 0 = 够了；NaN = 这条不管）：在 s 上找和 xl 一样高的点，沿 s 往外的方向量
    static float LayerShort(SimChain s, Vector3 xl, float seg, float gap) =>
        LayerAt(s, xl, seg, out Vector3 at) ? gap - Vector3.Dot(xl - at, s.OutLocal) : float.NaN;

    /// 按方位比半径：里层 s 上和 xl 一样高的那一点离胯竖轴多远 + gap，减去 xl 离竖轴多远（≤ 0 = 够了；NaN = 这条不管）
    static float LayerShortR(SimChain s, Vector3 xl, float seg, float gap) =>
        LayerAt(s, xl, seg, out Vector3 at) ? gap + Flat(at, s.UpLocalA).Length() - Flat(xl, s.UpLocalA).Length() : float.NaN;

    /// 去掉沿 up 的分量（胯局部坐标里离竖轴的水平那段）
    static Vector3 Flat(Vector3 p, Vector3 up) => p - up * Vector3.Dot(p, up);

    /// 里层 s 上和 xl 一样高（沿胯的「上」）的那一点；比链根高 / 比下摆低过 seg / 里层没记好 = false
    static bool LayerAt(SimChain s, Vector3 xl, float seg, out Vector3 at)
    {
        at = Vector3.Zero;
        if (s == null || !s.HasPelLocal || !s.Live || s.OutLocal == Vector3.Zero) return false;
        Vector3 up = s.UpLocalA;
        Vector3[] p = s.PelLocal;
        float y = Vector3.Dot(xl, up);
        if (y > Vector3.Dot(p[0], up)) return false;
        for (int k = 0; k + 1 < s.N; k++)
        {
            float y0 = Vector3.Dot(p[k], up), y1 = Vector3.Dot(p[k + 1], up);
            if (y > y0 || y < y1) continue;
            at = Vector3.Lerp(p[k], p[k + 1], y0 - y1 > 1e-6f ? (y0 - y) / (y0 - y1) : 0f);
            return true;
        }
        at = p[s.N - 1];
        return !(Vector3.Dot(at, up) - y > seg);
    }

    /// <summary>
    /// 一小步（Follow-The-Leader）：链根过渡到这一小步该在的地方 → 发根附近的弹簧（加在速度上）→ 速度 × 空气阻力留存 + 重力 → 预测 →
    /// 定长（记下每节的修正）→ 推出碰撞体 / 地面（每小步最多 push × h）→ 再定长一次 → 速度 = 位移 / h − s × 下一节的修正 / h，
    /// 被挡住的点推开那份不当速度、往里钻的去掉、贴着滑带摩擦 → 按点重算每根骨的朝向（只给被分叉链跟着的链；其余的这一帧小步走完统一算）
    /// </summary>
    void Step(SimChain c, float h, float a)
    {
        if (!c.Live || c.Asleep) return;
        if (c.Parent != null) Follow(c);
        else
        {
            c.RootPos = a >= 1f ? c.RootNow : Vector3.Lerp(c.Root0, c.RootNow, a);
            c.Drive = a >= 1f ? c.DriveNow : Quaternion.Normalize(Quaternion.Slerp(c.Drive0, c.DriveNow, a));
        }
        c.Upright = c.Parent != null ? c.Parent.Upright : UprightOf(c);
        c.V[0] = (c.RootPos - c.X[0]) / h;          // 链根这一小步的速度（相对阻尼要用）
        c.X[0] = c.RootPos;
        if (c.P.drape <= 0f) Spring(c, h);          // 裙子模式：发根那根小弹簧按没弯的原形拉，和垂搭原形打架 → 不要
        Hold(c, h, a);
        Predict(c, h);
        Fit(c, true);
        Array.Clear(c.Push);
        for (int it = 0; it < Iters; it++)
        {
            Collide(c, h);
            if (it + 1 < Iters) Fit(c, false);  // 推出去 → 再定长 → 再推出去：发梢顺着箱子 / 身体弯过去，最后一遍以推出收尾（长度差一点点没事，写回只写朝向）
        }
        Velocities(c, h, BodyV);
        if (c.HasKids) Frames(c);
        for (int i = 0; i < c.N; i++) c.Touch[i] = c.Push[i].LengthSquared() > 1e-14f;
        if (c.PelLocal != null) Snap(c);
    }

    /// 横着连（这一小步所有链都算完以后统一做，大家是同一时刻的位置）：相邻两条同一节比站好时拉开超过 linkSlack 成，两边往一起挪 ——
    /// 都没贴着碰撞体各挪一半，贴着的不挪、由另一边挪全部（被腿顶开的那条不往回退，两边跟着它走 = 整片让开；挤在一起不管）。
    /// 位置挪回来（拉开的那下不算成速度：不会越拉越甩）、两条之间还在往外分开的速度按 linkVel 去掉几成，挪过的链再定长、推出碰撞体、重算骨的朝向
    /// ⚠️ 站着不动（_standStill）时裙子模式的链之间不连：猛站起来梢卡进胯和大腿根之间，几条被拴在一起谁也下不来；人一动 / 跪 / 蹲照旧连
    void Links(float h)
    {
        bool any = false;
        foreach (SimChain c in Chains) any |= c.Live && c.Links != null && c.LinkL0 != null && c.P.linkSlack > 0f;
        if (!any) return;
        for (int it = 0; it < LinkIters; it++)
            foreach (SimChain c in Chains)
            {
                if (!c.Live || c.Asleep || c.Links == null || c.LinkL0 == null || c.P.linkSlack <= 0f) continue;
                float k1 = 1f + c.P.linkSlack;
                bool[] skip = c.PairSkip();
                for (int j = 0; j < c.Links.Length; j++)
                {
                    SimChain o = c.Links[j];
                    float[] l0 = c.LinkL0[j];
                    if (o == null || skip[j] || l0 == null || !o.Live || o.Asleep || o.P.linkSlack <= 0f) continue;  // 每对只做一次（睡着的不动）
                    if (_standStill && c.P.drape > 0f && o.P.drape > 0f && c.P.hangPel <= 0f) continue;      // 大衣（hangPel）站定了也连着，不然背后开衩一站住就张开
                    int n = Math.Min(Math.Min(c.N, o.N), l0.Length);
                    for (int i = 1; i < n; i++)
                    {
                        Vector3 d = o.X[i] - c.X[i];
                        float lim = l0[i] * k1;
                        if (d.LengthSquared() < lim * lim * 0.9999f) continue;      // 粗比：明显没拉到上限（下面那句本来也会 continue），不用开方
                        float m = d.Length();
                        if (_fold > 0f && c.P.linkFit > 0f && c.HasDT && o.HasDT) lim += MathF.Max(0f, (o.DT1[i] - c.DT1[i]).Length() - lim) * _fold;
                        if (m <= lim || m < 1e-6f) continue;
                        bool tc = c.Touch[i], to = o.Touch[i];
                        float wc = tc ? (to ? 0.5f : 0f) : (to ? 1f : 0.5f);
                        Vector3 nrm = d / m, fix = nrm * (m - lim);
                        c.X[i] += fix * wc;
                        o.X[i] -= fix * (1f - wc);
                        float vr = Vector3.Dot(o.V[i] - c.V[i], nrm) * 0.5f * (c.P.linkVel + o.P.linkVel);     // 还在往外分开的那份速度去掉几成（短裙不去的话每小步往外冲、被拉回来，转台上就抖）
                        if (vr > 0f) { c.V[i] += nrm * (vr * wc); o.V[i] -= nrm * (vr * (1f - wc)); }
                    }
                }
            }
        foreach (SimChain c in Chains)
        {
            if (!c.Live || c.Asleep || c.Links == null || c.LinkL0 == null || c.P.linkSlack <= 0f) continue;
            Array.Copy(c.X, c.Pp, c.N);
            for (int it = 0; it < 2; it++)
            {
                Fit(c, false);
                Collide(c, h);
            }
            Array.Copy(c.Pp, c.X, c.N);
            if (c.HasKids) Frames(c);
            if (c.PelLocal != null) Snap(c);     // 横着连挪过的里层重新记
        }
    }

    /// 32 两条横着连的链之间那片布也推出 plate 里的碰撞体：每排、每两排中间各取 PlateSamples（或链的 plateN）个点，推开的量按点的位置分给周围的节点（链根不动）
    void Plates(float h)
    {
        bool any = false;
        foreach (SimChain c in Chains) { c.PlateMoved = false; any |= c.Live && !c.Asleep && c.PlateCol != null && c.Links != null; }
        if (!any) return;
        for (int it = 0; it < PlateIters; it++)
        {
            foreach (SimChain c in Chains)
            {
                if (!c.Live || c.Asleep || c.PlateCol == null || c.Links == null) continue;
                bool[] skip = c.PairSkip();
                for (int j = 0; j < c.Links.Length; j++)
                {
                    SimChain o = c.Links[j];
                    if (o == null || skip[j] || !o.Live || o.Asleep || o.PlateCol == null) continue;  // 每对只做一次（睡着的不动）
                    if (o.P.plateGroup != c.P.plateGroup) continue;     // 只在同一组的链之间算
                    int n = Math.Min(c.N, o.N), ns = c.P.plateN > 0f ? (int)c.P.plateN : PlateSamples;
                    float half = MathF.Max(0f, 0.5f - 1f / (ns + 1f));      // 每排的采样点离 c → o 正中间最远几成
                    for (int i = 1; i < n; i++)
                    {
                        if (PlateFar(c, o, i, half)) continue;     // 这一格碰不到任何碰撞体 = 采样点本来就原样返回，跳过（结果不变）
                        for (int s = 1; s <= ns; s++)
                        {
                            float u = s / (ns + 1f);
                            PlatePoint(c, o, i, 1f, u);
                            PlatePoint(c, o, i, 0.5f, u);
                        }
                    }
                }
                SimChain nb = c.Links.Length > 0 ? c.Links[0] : null;
                if (c.PlateEdge == null || nb == null || !nb.Live || nb.Asleep) continue;
                for (int i = 1; i < Math.Min(c.N, nb.N); i++)
                    for (int s = 1; s <= PlateEdgeSamples; s++)
                    {
                        EdgePoint(c, nb, i, 1f, s / (float)PlateEdgeSamples);
                        EdgePoint(c, nb, i, 0.5f, s / (float)PlateEdgeSamples);
                    }
            }
            if (!PlateAnyMoved()) return;        // 到这一遍为止一个点都没推动 = 下一遍一模一样、也不用重新定长（结果不变）
        }
        foreach (SimChain c in Chains)
        {
            if (!c.PlateMoved) continue;
            if (c.P.plateLazy > 0f) { if (c.PelLocal != null) Snap(c); continue; }     // 定长 / 推出留给下一小步的 Step
            Array.Copy(c.X, c.Pp, c.N);
            for (int it = 0; it < 2; it++)
            {
                Fit(c, false);
                Collide(c, h);
            }
            Array.Copy(c.Pp, c.X, c.N);
            if (c.HasKids) Frames(c);
            if (c.PelLocal != null) Snap(c);
        }
    }

    /// 有没有哪条链这一小步被那片布推过
    bool PlateAnyMoved()
    {
        foreach (SimChain c in Chains) if (c.PlateMoved) return true;
        return false;
    }

    /// 第 i 排这一格的采样点（两条短线上离正中间不超过 half 成）离 plate 里每个碰撞体都够远 = 一个都推不动（有盒子不判）
    bool PlateFar(SimChain c, SimChain o, int i, float half)
    {
        Vector3 a1 = c.X[i], b1 = o.X[i], a0 = (c.X[i] + c.X[i - 1]) * 0.5f, b0 = (o.X[i] + o.X[i - 1]) * 0.5f;
        Vector3 m1 = (a1 + b1) * 0.5f, m0 = (a0 + b0) * 0.5f;
        float r1 = (b1 - a1).Length() * half, r0 = (b0 - a0).Length() * half;
        for (int k = 0; k < c.PlateCol.Length; k++)
        {
            SimCol col = Cols[c.PlateCol[k]];
            float r = c.PlateR[k];
            if (!col.Live || r <= 0f) continue;
            if (col.Box) return false;
            float l1 = col.Radius + r + r1 + 1e-4f, l0 = col.Radius + r + r0 + 1e-4f;
            if ((m1 - M.OnSegment(m1, col.A, col.Ab, col.Den)).LengthSquared() < l1 * l1) return false;
            if ((m0 - M.OnSegment(m0, col.A, col.Ab, col.Den)).LengthSquared() < l0 * l0) return false;
        }
        return true;
    }

    /// 一个采样点：第 i 节占 wi（1 = 正好在第 i 排；0.5 = 和上一排中间）、在 c → o 之间 u 处；推出碰撞体后按最小挪动分给能动的节点
    void PlatePoint(SimChain c, SimChain o, int i, float wi, float u)
    {
        float wp = 1f - wi;
        Vector3 ca = c.X[i] * wi + c.X[i - 1] * wp, oa = o.X[i] * wi + o.X[i - 1] * wp, p = Vector3.Lerp(ca, oa, u);
        Vector3 q = c.P.drape > 0f && o.P.drape > 0f && c.HasTgt && o.HasTgt
            ? PlatePushDr(c, o, i, wi, u, p)
            : PlatePush(c, p, Outward(c, c.X[i] - c.X[i - 1] + o.X[i] - o.X[i - 1], oa - ca, p));
        Vector3 d = q - p;
        if (d.LengthSquared() < 1e-12f) return;
        float a1 = (1f - u) * wi, b1 = u * wi, a0 = i > 1 ? (1f - u) * wp : 0f, b0 = i > 1 ? u * wp : 0f;
        float sum = a1 * a1 + b1 * b1 + a0 * a0 + b0 * b0;
        if (sum < 1e-6f) return;
        Vector3 f = d / sum;
        PlateMove(c, i, f * a1);
        PlateMove(o, i, f * b1);
        if (i > 1) { PlateMove(c, i - 1, f * a0); PlateMove(o, i - 1, f * b0); }
        c.PlateMoved = o.PlateMoved = true;
    }

    /// 外沿上的一个采样点：从这条链（第 i 节占 wi）沿「邻居 → 自己」往外 frac × 这一节外沿宽；推开的量只给自己的节点
    void EdgePoint(SimChain c, SimChain o, int i, float wi, float frac)
    {
        float wp = 1f - wi, e = (c.PlateEdge[i] * wi + c.PlateEdge[i - 1] * wp) * frac;
        if (e <= 0f) return;
        Vector3 a = c.X[i] * wi + c.X[i - 1] * wp, dir = a - (o.X[i] * wi + o.X[i - 1] * wp);
        float m = dir.Length();
        if (m < 1e-6f) return;
        Vector3 p = a + dir * (e / m), q = PlatePush(c, p, Outward(c, c.X[i] - c.X[i - 1], dir, p));
        Vector3 d = q - p;
        if (d.LengthSquared() < 1e-12f) return;
        float a1 = wi, a0 = i > 1 ? wp : 0f;
        Vector3 f = d / (a1 * a1 + a0 * a0);
        PlateMove(c, i, f * a1);
        if (a0 > 0f) PlateMove(c, i - 1, f * a0);
        c.PlateMoved = true;
    }

    /// 布在 p 处朝外（背着挂点那根骨）的单位法线：沿链 down × 横着 across；只在回原形后 PlateWarm 秒里要，别的时候（或量不出来）给 0
    Vector3 Outward(SimChain c, Vector3 down, Vector3 across, Vector3 p)
    {
        if (_plateWarm <= 0f) return Vector3.Zero;
        Vector3 n = Vector3.Cross(down, across);
        float m = n.Length();
        if (m < 1e-9f) return Vector3.Zero;
        Vector3 body = c.Anchor != null && c.Anchor.Ok ? c.Anchor.P : Pelvis != null && Pelvis.Ok ? Pelvis.P : c.X[0];
        return Vector3.Dot(n, p - body) < 0f ? -n / m : n / m;
    }

    /// 采样点推出 plate 里的碰撞体；n ≠ 0（回原形后那一会儿）时埋得深（PlateDeep）又会被往身体那边推的，改成沿 n 推到胶囊外面（布盖到胳膊外面，不被推进里侧）
    Vector3 PlatePush(SimChain c, Vector3 p, Vector3 n)
    {
        for (int k = 0; k < c.PlateCol.Length; k++)
        {
            SimCol col = Cols[c.PlateCol[k]];
            float r = c.PlateR[k];
            if (!col.Live || r <= 0f) continue;
            Vector3 q = col.PushOutStep(p, r);
            float rr = col.Radius + r;
            if (!col.Box && n != Vector3.Zero && Vector3.Dot(q - p, n) < 0f && (p - M.OnSegment(p, col.A, col.Ab, col.Den)).LengthSquared() < rr * rr * PlateDeep * PlateDeep)
                q = col.PushOutStep(p + n * ExitAlong(p - col.A, n, col.Ab, rr), r);
            p = q;
        }
        return p;
    }

    static readonly float PlateLegDown = MathF.Cos(50f * MathF.PI / 180f);    // 裙子模式：大腿离竖直向下不到 50° 算「放下来」
    static readonly float PlateDrSide = MathF.Cos(20f * MathF.PI / 180f);     // 裙子模式：采样点绕着腿偏离它在垂搭原形里的方向超过 20° 算「被挡在半路」

    /// <summary>
    /// 裙子模式的链之间那片布推出 plate 里的碰撞体（t = 这个采样点在垂搭原形里的位置，c → o 之间 u 处、第 i 节占 wi；用到才算）：腿是放下来的、这一点又绕着腿偏离原形的方向，
    /// 就沿原形那一侧的径向推出去（猛站起来时抬着的大腿从两条链之间扫回去，按最近的面推会把布卡在腿和身体之间一直抖）；
    /// 腿抬着（蹲 / 跪）时布裹着腿是对的（前片就是这样搭在腿上的），照旧按最近的面推
    /// </summary>
    Vector3 PlatePushDr(SimChain c, SimChain o, int i, float wi, float u, Vector3 p)
    {
        Vector3 t = default;
        bool hasT = false;
        for (int k = 0; k < c.PlateCol.Length; k++)
        {
            SimCol col = Cols[c.PlateCol[k]];
            float r = c.PlateR[k];
            if (!col.Live || r <= 0f) continue;
            Vector3 q = col.PushOutStep(p, r);
            if (q != p && !col.Box && -Vector3.Normalize(col.Ab).Y > PlateLegDown)
            {
                if (!hasT)
                {
                    float wp = 1f - wi;
                    t = Vector3.Lerp(c.Tgt[i] * wi + c.Tgt[i - 1] * wp, o.Tgt[i] * wi + o.Tgt[i - 1] * wp, u);
                    hasT = true;
                }
                Vector3 ap = p - M.OnSegment(p, col.A, col.Ab, col.Den), at = t - M.OnSegment(t, col.A, col.Ab, col.Den);
                if (at.LengthSquared() > 1e-10f && Vector3.Dot(ap, at) < PlateDrSide * ap.Length() * at.Length())
                {
                    Vector3 n = Vector3.Normalize(at);
                    q = col.PushOutStep(p + n * ExitAlong(p - col.A, n, col.Ab, col.Radius + r), r);
                }
            }
            p = q;
        }
        return p;
    }

    /// 从 x（相对胶囊 A 端）沿单位方向 n 走多远才出轴 ab、半径 rr 的圆柱（ab 为 0 = 球）；n 差不多顺着轴就 0（照常径向推）
    internal static float ExitAlong(Vector3 x, Vector3 n, Vector3 ab, float rr)
    {
        float len2 = ab.LengthSquared();
        Vector3 w = len2 > 1e-12f ? ab / MathF.Sqrt(len2) : Vector3.Zero;
        Vector3 xp = x - w * Vector3.Dot(x, w), np = n - w * Vector3.Dot(n, w);
        float a = np.LengthSquared();
        if (a < 0.1f) return 0f;
        float b = Vector3.Dot(xp, np), disc = b * b - a * (xp.LengthSquared() - rr * rr);
        return disc <= 0f ? 0f : MathF.Max(0f, (-b + MathF.Sqrt(disc)) / a);
    }

    /// 节点挪 d（不算速度），往碰撞体里钻的那份速度（相对身体整体的移动）去掉
    void PlateMove(SimChain c, int i, Vector3 d)
    {
        float m = d.Length();
        if (m < 1e-9f) return;
        c.X[i] += d;
        Vector3 nrm = d / m;
        float vn = Vector3.Dot(c.V[i] - BodyV, nrm);
        if (vn < 0f) c.V[i] -= nrm * vn;
    }

    /// 站得多直：链根原形的「上」和世界的上夹角的余弦平方（站直 1、歪 30° 0.75、歪 45° 0.5、趴下 0）—— 抵消重力按它打折，歪头时头发跟着垂
    static float UprightOf(SimChain c)
    {
        float up = Math.Clamp(Vector3.Transform(c.UpLocal, c.Drive).Y, 0f, 1f);
        return up * up;
    }

    /// 发根附近往「上一根骨当前朝向下的原形位置」拉（弹簧加速度 ω² × 偏差，往梢渐弱）
    static void Spring(SimChain c, float h)
    {
        SimParams p = c.P;
        int shapeN = (int)MathF.Ceiling(c.N * p.shapeFrac);
        float w = 2f * MathF.PI * p.shapeHz;
        if (shapeN <= 0 || w <= 0f) return;
        Quaternion b = c.Drive;
        for (int i = 1; i < c.N && i <= shapeN; i++)
        {
            Vector3 target = c.X[i - 1] + Vector3.Transform(c.Off[i], b);
            c.V[i] += (target - c.X[i]) * (w * w * h * (1f - (i - 1f) / shapeN));
            Vector3 tdir = M.Dir(Vector3.Transform(c.Off[i], b), Vector3.UnitY);
            b = Quaternion.Normalize(M.FromTo(tdir, M.Dir(c.X[i] - c.X[i - 1], tdir)) * b * c.LocalRot[i]);
        }
    }

    /// 保持发型：每节用隐式阻尼弹簧往原形里自己的位置拉（按跟原形的相对速度阻尼；频率见 HoldW；lift 把目标往上抬 g / ω² 抵消重力）
    /// ⚠️ 分叉的发束要接在父链「原形」那根骨上，接在父链实际的骨上会跟着它一起晃、越追越乱。裙子模式的链往垂搭原形拉（a = 这一小步在这一帧里走到几成）
    void Hold(SimChain c, float h, float a)
    {
        SimParams p = c.P;
        if (p.hold <= 0f) { c.HasTgt = false; return; }
        bool lay = p.lay > 0f && GroundOn;
        if (p.lay > 0f) { Array.Clear(c.Laid); c.Back = 0f; }
        SimChain q = c.Parent;
        bool onParent = q != null && q.HasTgt;
        Quaternion b = onParent ? Quaternion.Normalize(q.TgtRot[c.ParentAt] * c.RootRot) : c.Drive;
        Vector3 x = onParent ? q.Tgt[c.ParentAt] + Vector3.Transform(c.RootOff, q.TgtRot[c.ParentAt]) : c.RootPos;
        c.Tgt[0] = x;
        c.TgtRot[0] = b;
        if (c.HasDT && p.drape > 0f && q == null)      // 裙子模式：上一帧末 → 这一帧末的垂搭原形按这一小步插值（不用每小步重摆一遍）
        {
            for (int i = 1; i < c.N; i++) c.Tgt[i] = a >= 1f ? c.DT1[i] : Vector3.Lerp(c.DT0[i], c.DT1[i], a);
            if (c.HasKids) Array.Copy(c.DR1, c.TgtRot, c.N);
            if (lay) LayBack(c, x);
        }
        else if (!lay || !LayOut(c, x, b))
            for (int i = 1; i < c.N; i++)
            {
                x += Vector3.Transform(c.Off[i], b);
                b = Quaternion.Normalize(b * c.LocalRot[i]);
                c.Tgt[i] = x;
                c.TgtRot[i] = b;
            }
        float lift = p.gravity * p.lift * MathF.Max(c.Upright, c.Back);      // 铺在背上的那份重力由背托着
        for (int i = 1; i < c.N; i++)
        {
            float w = HoldW(p, c, i);
            float k = w * w, cd = 2f * p.holdZeta * w;
            Vector3 vt = c.HasTgt ? (c.Tgt[i] - c.TgtPrev[i]) / h : Vector3.Zero;
            Vector3 tgt = c.Tgt[i];
            if (lift > 0f && k > 1e-6f) tgt.Y += MathF.Min(lift / k, MaxLift);
            Vector3 ev = (c.V[i] - vt - (c.X[i] - tgt) * (k * h)) / (1f + cd * h + k * h * h);
            c.V[i] = vt + ev;
        }
        Array.Copy(c.Tgt, c.TgtPrev, c.N);
        c.HasTgt = true;
    }

    /// 发型从 x 迈 d 会扎进地面的那一节：贴着地面、按原长铺平（先落到地面，余下的顺着原来的方向走）—— 不然保持发型的弹簧把头发往地里压，压不下去就折成一团
    Vector3 Lay(SimChain c, int i, Vector3 x, Vector3 d)
    {
        float up = Vector3.Dot(x - GroundP, GroundN) - c.P.ground, dn = Vector3.Dot(d, GroundN);
        if (up + dn >= 0f) return d;
        c.Laid[i] = true;
        float len = d.Length(), n = Math.Clamp(-up, -len, len);
        Vector3 flat = d - GroundN * dn;
        float m = flat.Length();
        return m < 1e-5f ? GroundN * n : flat * (MathF.Sqrt(len * len - n * n) / m) + GroundN * n;
    }

    /// 头发够得着地面时的原形（返回 false = 用不上，照平时的来：离地比整条还长）；趴着走 OverBack。
    /// ⚠️ 单独一个函数：写进 Hold 的循环里，站着走着也会慢三成
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    bool LayOut(SimChain c, Vector3 x, Quaternion b)
    {
        float near = c.P.ground + c.Length - Vector3.Dot(x - GroundP, GroundN);
        if (near <= 0f) return false;
        float lie = c.HasBody ? Lying(x) : 0f;
        Quaternion body = lie > 0f ? Quaternion.Normalize(Pelvis.R * c.BodyRot) : b;
        Vector3 side = lie > 0f ? Vector3.Transform(c.OutLocal, Pelvis.R) : Vector3.Zero;
        if (lie > 0f && Vector3.Dot(Vector3.Transform(BackLocal(), Pelvis.R), GroundN) > BackUp) return OverBack(c, x, b, side, lie * Ramp(near / LayNear));
        if (Vector3.Dot(side, GroundN) > BackUp) return false;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 d = Lay(c, i, x, Vector3.Transform(c.Off[i], b));
            if (lie > 0f)
            {
                d = Vector3.Lerp(d, Spread(c, i, x, Vector3.Transform(c.Off[i], body), side), lie);
                body = Quaternion.Normalize(body * c.LocalRot[i]);
            }
            x += d;
            b = Quaternion.Normalize(b * c.LocalRot[i]);
            c.Tgt[i] = x;
            c.TgtRot[i] = b;
        }
        return true;
    }

    /// 裙子模式的长发趴着时也铺到背上（站着 / 蹲着 / 仰躺照旧按垂搭原形）：原来的样子跟着抬起来的头平平伸出去，像翅膀一样架在背上面
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void LayBack(SimChain c, Vector3 x)
    {
        float near = c.P.ground + c.Length - Vector3.Dot(x - GroundP, GroundN), lie = near > 0f && c.HasBody ? Lying(x) : 0f;
        if (lie > 0f && Vector3.Dot(Vector3.Transform(BackLocal(), Pelvis.R), GroundN) > BackUp) OverBack(c, x, Quaternion.Identity, Vector3.Transform(c.OutLocal, Pelvis.R), lie * Ramp(near / LayNear));
    }

    /// 仰躺：从 x 先直直落到地面，余下的长度顺着身体（along）铺开、慢慢靠到自己那一侧（side）。
    /// ⚠️ 走向照身体、不照头：照头的话她一转头整条就横着扫过去，在脖子和枕着的胳膊边上挤成一团再弹开（发尾抖）
    Vector3 Spread(SimChain c, int i, Vector3 x, Vector3 along, Vector3 side)
    {
        float up = Vector3.Dot(x - GroundP, GroundN) - c.P.ground, len = c.Len[i], n = Math.Clamp(-up, -len, len);
        c.Laid[i] = up <= len;
        Vector3 flat = M.Dir(along - GroundN * Vector3.Dot(along, GroundN), Vector3.Zero);
        side -= GroundN * Vector3.Dot(side, GroundN);
        side = M.Dir(side - flat * Vector3.Dot(side, flat), Vector3.Zero);
        flat = M.Dir(flat + side * Math.Clamp((LaneOut - Vector3.Dot(x - Pelvis.P, side)) * LaneTurn, -LaneMax, LaneMax), Vector3.Zero);
        return flat * MathF.Sqrt(MathF.Max(0f, len * len - n * n)) + GroundN * n;
    }

    Vector3 _back;
    int _backOf = -1;

    /// 后背朝哪（胯的局部）：铺开的那几条长发往外的方向加起来（左右抵消，剩下朝后的）；只有一侧的就用它自己的
    Vector3 BackLocal()
    {
        if (_backOf == Chains.Count) return _back;
        Vector3 sum = Vector3.Zero;
        foreach (SimChain c in Chains) if (c.P.lay > 0f && c.HasBody) sum += c.OutLocal;
        _backOf = Chains.Count;
        return _back = M.Dir(sum, Vector3.Zero);
    }

    /// 趴着：从发根往脚那头铺在背上，两条各走脊椎一侧；身体在哪儿就从它上面盖过去，过了身体落到地上（w = 从原来的样子换过去几成）。
    /// ⚠️ 原来的样子从头直直扎进肩膀和地里：弹簧往里拉、身体往外推，头发折成一团，一转头就从胳膊一边弹到另一边
    bool OverBack(SimChain c, Vector3 x, Quaternion b, Vector3 side, float w)
    {
        if (w <= 0f) return false;
        c.Back = w;
        c.BkWay ??= new Vector3[c.N];
        c.BkTop ??= new float[c.N];
        c.BkRun ??= new float[c.N];
        Vector3 down = Vector3.Transform(-c.UpLocalA, Pelvis.R);
        down = M.Dir(down - GroundN * Vector3.Dot(down, GroundN), Vector3.Zero);
        side -= GroundN * Vector3.Dot(side, GroundN);
        side = M.Dir(side - down * Vector3.Dot(side, down), Vector3.Zero);
        float y = Vector3.Dot(x - GroundP, GroundN), run = 0f;
        Vector3 q = x - GroundN * y, z = x;
        for (int i = 1; i < c.N; i++)       // 先沿着要铺的路线量身体有多高
        {
            c.BkWay[i] = M.Dir(down + side * Math.Clamp((c.P.layLane - Vector3.Dot(q - Pelvis.P, side)) * LaneTurn, -LaneMax, LaneMax), Vector3.Zero);
            q += c.BkWay[i] * (c.Len[i] * BackStep);
            c.BkRun[i] = run += c.Len[i] * BackStep;
            c.BkTop[i] = TopAt(q, c.P.ground, c.P.layGap + (c.P.layGapTip - c.P.layGap) * c.Frac[i] * c.Frac[i]);
        }
        run = 0f;
        for (int i = 1, k = 1; i < c.N; i++)        // 再像绷紧的绳子一样拉过去：前面有比现在高的就直接奔它去，没有就斜着往下落
        {
            while (k < c.N - 1 && c.BkRun[k] < run + 0.005f) k++;
            float slope = -1f, len = c.Len[i];
            for (int j = k; j < Math.Min(c.N, k + BackLook); j++)
                if (c.BkRun[j] > run + 0.004f) slope = MathF.Max(slope, (c.BkTop[j] - y) / (c.BkRun[j] - run));
            slope = MathF.Min(slope, 3f);
            float go = len / MathF.Sqrt(1f + slope * slope);
            z += c.BkWay[k] * go + GroundN * (slope * go);
            run += go;
            y += slope * go;
            x += Vector3.Transform(c.Off[i], b);
            b = Quaternion.Normalize(b * c.LocalRot[i]);
            c.Tgt[i] = Vector3.Lerp(c.P.drape > 0f ? c.Tgt[i] : x, z, w);
            if (c.P.drape <= 0f) c.TgtRot[i] = b;
        }
        return true;
    }

    SimCol[] _over;
    int _overOf = -1;

    /// 地面上这一点（q）往上看，身体（Over 的那些）最高到哪、再垫高 gap（米，从地面算；至少是地面上留的那一点）
    float TopAt(Vector3 q, float ground, float gap)
    {
        if (_overOf != Cols.Count) { _over = Cols.FindAll(c => c.Over && !c.Box).ToArray(); _overOf = Cols.Count; }
        float top = ground;
        foreach (SimCol col in _over)
        {
            if (!col.Live) continue;
            float r = col.Radius + gap, far = col.Rb + gap;
            Vector3 o = col.Cb - q;
            float up = Vector3.Dot(o, GroundN);
            if (up + far <= top || o.LengthSquared() - up * up > far * far) continue;     // 够不到现在这么高、或者不在它上方
            Vector3 a = q - col.A;
            float u = ExitAlong(a, GroundN, col.Ab, r), t = Vector3.Dot(a + GroundN * u, col.Ab);
            if (u <= 0f || t < 0f || t > col.Den) u = MathF.Max(ExitAlong(a, GroundN, Vector3.Zero, r), ExitAlong(a - col.Ab, GroundN, Vector3.Zero, r));     // 过了胶囊两头：按头上那个球
            if (u > top) top = u;
        }
        return top;
    }

    /// 躺 / 趴下去几成（0～1）：链根和胯水平隔开多远
    float Lying(Vector3 root)
    {
        float dx = root.X - Pelvis.P.X, dz = root.Z - Pelvis.P.Z;
        return Ramp((MathF.Sqrt(dx * dx + dz * dz) - LieFrom) / (LieFull - LieFrom));
    }

    /// 第 i 节保持发型的角频率：分三色段 = 蓝 hold / 橙 holdOrange / 红 holdRed（交界 zoneBlend 宽平滑）；不分段 = 链根 hold 往梢线性降到 holdTip 成（式子照旧，结果一位不差）
    static float HoldW(SimParams p, SimChain c, int i)
    {
        if (p.zoneBlue <= 0f) return 2f * MathF.PI * p.hold * (1f - (1f - p.holdTip) * i / (c.N - 1f));
        float t = c.Frac != null ? c.Frac[i] : i / (c.N - 1f);
        float hz = p.hold + (p.holdOrange - p.hold) * Edge(t, p.zoneBlue, p.zoneBlend);
        if (p.zoneOrange < 0.999f) hz += (p.holdRed - hz) * Edge(t, p.zoneOrange, p.zoneBlend);
        return 2f * MathF.PI * hz;
    }

    /// 平滑台阶：t 在 at 前 width / 2 是 0、后 width / 2 是 1，中间 smoothstep
    static float Edge(float t, float at, float width)
    {
        float x = Math.Clamp((t - at) / width + 0.5f, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    /// 速度：先按「跟上一节的相对速度」衰减（消晃），再 × 空气阻力留存 + 重力；预测这一小步末的位置
    static void Predict(SimChain c, float h)
    {
        float keep = c.Keep, rel = c.Rel;       // = exp(−air × h)、exp(−damping × h)，Tick 里一帧算一次
        var gv = new Vector3(0f, -c.P.gravity * h, 0f);
        c.Pp[0] = c.X[0];
        for (int i = 1; i < c.N; i++)
        {
            c.V[i] = c.V[i - 1] + (c.V[i] - c.V[i - 1]) * rel;
            c.V[i] = c.V[i] * keep + gv;
            c.Pp[i] = c.X[i] + c.V[i] * h;
        }
    }

    /// 定长（从根往梢，每节只挪自己）；record = 记下每节的修正给阻尼修正用（第一遍记，推出之后再定长的那几遍不记）
    static void Fit(SimChain c, bool record)
    {
        for (int i = 1; i < c.N; i++)
        {
            Vector3 np = c.Pp[i - 1] + M.Dir(c.Pp[i] - c.Pp[i - 1], Vector3.UnitY) * c.Len[i];
            if (record) c.D[i] = np - c.Pp[i];
            c.Pp[i] = np;
        }
    }

    /// 推出它碰的碰撞体和地面（按每节自己留的粗细；每遍最多推 push × h），推开的量累加进 Push（不算速度）
    void Collide(SimChain c, float h)
    {
        float maxPush = c.P.push * h;
        bool lay = c.P.lay > 0f;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 x = c.Pp[i];
            int[] hit = lay && c.Laid[i] ? NoHit : c.Hit[i];     // 贴地铺平的那几节压在身体 / 胳膊下面，不再被推开（推了会一会儿从胳膊上面过、一会儿从下面过，扯成一团）
            float[] rr = c.HitR[i];
            for (int k = 0; k < hit.Length; k++)
            {
                SimCol col = Cols[hit[k]];
                if (!col.Live || rr[k] == 0f || col.Soft) continue;
                if (rr[k] < 0f && (col.Box || col.Radius + rr[k] < ThinMin)) continue;     // 负的 = 这一节碰一条比原来细的胶囊（粗细按换装那一刻量，见 MeasureThin）；盒子不认
                if (col.Far(x, rr[k])) continue;        // 粗判：肯定够不着（推出来也是原样返回），不算
                x = col.PushOutStep(x, rr[k]);
            }
            if (c.LayerA != null) x = LayerOut(c, i, x, h);     // 被里层（百褶裙）顶在外面
            if (GroundOn)
            {
                float d = Vector3.Dot(x - GroundP, GroundN) - c.P.ground;
                if (d < 0f) x -= GroundN * d;
            }
            Vector3 push = M.CapMove(Vector3.Zero, x - c.Pp[i], maxPush);
            c.Push[i] += push;
            c.Pp[i] += push;
        }
    }

    /// 速度：位移去掉推开那份、减去下一节的定长修正 × s；被挡住的点往里钻的速度去掉、切向带摩擦（都相对身体整体的移动 body 算）。然后落位
    static void Velocities(SimChain c, float h, Vector3 body)
    {
        int n = c.N;
        float s = c.P.s, fr0 = c.P.friction;
        bool lay = c.P.lay > 0f;
        for (int i = 1; i < n; i++)
        {
            Vector3 v = (c.Pp[i] - c.X[i] - c.Push[i]) / h;
            if (i + 1 < n) v -= c.D[i + 1] * (s / h);
            if (c.Push[i].LengthSquared() > 1e-14f)
            {
                float fr = lay && (c.Laid[i] || c.Back > 0.5f) ? LayFriction : fr0;
                Vector3 nrm = Vector3.Normalize(c.Push[i]);
                Vector3 rel = v - body;
                float vn = Vector3.Dot(rel, nrm);
                if (vn < 0f) rel -= nrm * vn;
                rel -= (rel - nrm * Vector3.Dot(rel, nrm)) * fr;
                v = body + rel;
            }
            c.V[i] = v;
            c.X[i] = c.Pp[i];
        }
    }

    /// 按点重算每根骨的朝向：上一根骨转到对准这一节，下一节的「原形朝向」接着往下传
    static void Frames(SimChain c)
    {
        Quaternion b = c.Drive;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 tdir = M.Dir(Vector3.Transform(c.Off[i], b), Vector3.UnitY);
            Quaternion fin = Quaternion.Normalize(M.FromTo(tdir, M.Dir(c.X[i] - c.X[i - 1], tdir)) * b);
            c.Rot[i - 1] = fin;
            b = Quaternion.Normalize(fin * c.LocalRot[i]);
        }
        c.Rot[c.N - 1] = b;
    }

    /// 一条链从给定的链根位置 / 朝向按静止关系摆出来的每节位置和骨朝向（同 Rest，不碰状态）
    internal static void RestPose(SimChain c, Vector3 root, Quaternion drive, Vector3[] x, Quaternion[] r)
    {
        Vector3 p = root;
        Quaternion b = drive;
        x[0] = p;
        for (int i = 1; i < c.N; i++)
        {
            r[i - 1] = b;
            p += Vector3.Transform(c.Off[i], b);
            b = Quaternion.Normalize(b * c.LocalRot[i]);
            x[i] = p;
        }
        r[c.N - 1] = b;
    }

    /// 分叉的链：链根跟着父链那根骨现在的位置 / 朝向（父链排在前面，这一小步已经算过）
    static void Follow(SimChain c)
    {
        SimChain q = c.Parent;
        int k = c.ParentAt;
        Quaternion r = q.Rot[k];
        c.RootPos = q.X[k] + Vector3.Transform(c.RootOff, r);
        c.Drive = Quaternion.Normalize(r * c.RootRot);
    }
}

/// <summary>
/// 衣服互穿（里外两层不许互相穿过去，里层的网格把外层顶起来）：里层（白裙）/ 外层（外套）各一批网格采样点
/// （从上衣的真实网格按（方位, 高）分格挑：里层取离竖轴最远的、外层取最近的）。
/// 每个点 = 最多 4 根骨（链的某一节 / 挂点）按权重蒙皮，骨局部偏移在换装那一刻（MeasureThin）按「家链」静止形状框架还原。
/// 每帧物理算完以后只改显示：外层的点摊成骨盆竖轴「（方位, 高）→ 外层离竖轴多远」的格点表（外套是平整的一片，插值不失真），
/// 里层每个点按自己的真实位置去查（白裙被大腿踢出来的尖包不会被抹平）：露到外层外面（+ 缝，扣掉站着本来就这样的）就记成那几个格点「要让」多少，
/// 外层的点按格点要让的往外让，量按它挂的骨分给能动的节点；按让过的位置重算骨朝向写回（物理状态 X / V 一点不动 ——
/// 推开直接改物理会被定长算成速度甩飞，）；让出去立刻到位、收回来按 ShowEase 秒平滑。
/// 压开销：每帧只「量 → 让」一遍（三遍和一遍量出来穿模一样）；骨先换成骨盆局部的矩阵再蒙皮；只重摆会被让的链
/// </summary>
sealed class SimMesh
{
    const float ShowEase = 0.03f;       // 让出去的量收回来的平滑时间（秒）
    const float MaxGain = 4f;           // 一个点要让的量分给节点时最多放大几倍（点几乎全挂在链根 / 挂点上时）
    // 止抖（角色页腿张开时裙子和外套会一抖一抖）：查表不能有「一刀切」的边，不然要让的量一帧跳一大截、让出去立刻到位就成了一跳一跳
    const float CovLo = 0.25f, CovHi = 0.5f;    // 里层这一点周围的格点有外层的：到 CovLo 成开始算「被外层盖着」、到 CovHi 成算满（中间渐变；前面开口、下摆底下不算）
    const float HwFull = 0.25f;         // 一个格点摊到的外层权重到这么多才算满（少于它按比例算，别一下有一下没）
    const float NeedEps = 0.0003f;      // 要让的量先减掉 0.3 毫米（连续地减，不是一刀切）：一丁点的不算，省掉一大堆不用动的点
    const float EdgeFade = 0.5f;        // 表管的高度上下沿往里多少格渐变（点进出这条线时别一下有一下没）
    const float Spread = 2.5f;          // 里层一点要让的量记到格点上：离它 1.5 格以内满、到 Spread 格减到 0
    // 挂点整片转开：外层链根那截（挂在挂点 / 链根上、分给节点分不到的那部分）被里层顶着时，挂点连同整片绕挂点的头往外侧转
    // （少前 2 自己半跪时外套前片的挂点就转 53～56°）；只改显示，顶多少转多少，不顶就不转
    const float PivLev = 0.05f;         // 转一弧度那一点往外挪不到这么多米的（转了也没用）按比例少算
    const float PivWLo = 0.3f, PivWHi = 0.6f;   // 那一点挂在这条链（含挂点）上不到 PivWLo 成不算、到 PivWHi 成算满（主要挂别的链的点别把它转到头）
    const float PivRemLo = 0.05f, PivRemHi = 0.2f;  // 那一点挂在挪不动的地方（挂点 + 第 0 节靠根那段）不到 5% 不算、到 20% 算满
    const float PivGain = 0.6f;         // 要的角度打几折（离线扫过：0.4 半跪还剩 6 点、1.0 顶到上限；0.6 半跪 / 蹲 / wkneel 都清零，转 31～37°）
    // 冲刺时前襟一步一张一合、半跪右前片一秒来回 12 次（「立刻到位、0.03 秒收」把白裙的小晃放大了）
    const float PivLiftLo = 85f, PivLiftHi = 100f;  // 门：两条大腿里抬得最高那条离胯的「下」过 85° 开始放开、100° 全开（半跪 / 蹲 108～111°；跑冲刺最多 73° = 不转）
    const float PivRise = 0.1f, PivFall = 0.5f;     // 转开 / 收回的平滑时间（秒）

    /// 一层采样点：每点 4 格骨（链下标 -1 = 空；节 -1 = 那条链的挂点）
    internal sealed class Layer
    {
        internal int N;
        internal int[] Home;            // 家链（静止形状框架按它量）
        internal Vector3[] Comp;        // 在家链静止框架里的位置（按链根 → 末节的长度归一）
        internal int[] BC, BN;
        internal float[] BW;
        internal Vector3[] BL;          // 骨局部偏移（Init 算）
        internal Vector3[] Rest;        // 静止形状里在哪（Init 算，算完 Excess 就不用了）
        internal float[] Excess;        // 里层：静止形状里就露出外层（+ 缝）多少 × 那时盖着算几成（米，≥ 0）—— 站着本来就这样，每帧扣掉，站着一点不动
        // 这一帧（骨盆局部）：在不在表管的高度里、水平离竖轴（向量 / 距离）、表里的位置
        internal bool[] Ok;
        internal Vector3[] Hz;
        internal Vector3[] P;           // 这一帧在哪（骨盆局部；只有 Caps 的那一遍记）
        internal float[] R, Fa, Fb;
        internal float[] Wb;            // 离表的上下沿多近（0～1，EdgeFade 格以内渐变）
        internal bool Direct;           // 点稀（平均一根骨用不到两次）：不先换成矩阵，直接按骨的位置 / 朝向蒙皮
    }

    internal SimChain[] Chains;         // 配置里按链根名列的链
    internal int[] Ref, Tip;            // 每条链的静止框架：参考链（链根往它那边 = 第二根轴）、末节
    internal float Gap, CellAz, CellH, BandLo, BandHi;      // 缝（米）、表格的方位（度）/ 高（米）、表管的高度范围（骨盆上，米）
    internal Layer Inner, Outer;
    internal float ExcessMax;           // 调试看：静止形状里里层最多露出多少（米）
    // 阿斯缇亚 W 三层（迷彩裙 → 衬衫 → 外套）：一遍一对，前一遍让过的那层后一遍当里层
    internal SimMesh Next, Prev;        // 接着做的下一遍 / 前一遍（没有 = null，和原来一样）
    internal bool Sphere;               // 从竖轴上 Center 高（骨盆上，米）那一点往四面推（CellH / BandLo / BandHi = 仰角，度）：抬腿那侧往上往外翻；不开 = 从竖轴水平往外推
    internal float Center;
    internal float GateLo, GateHi;      // 大腿抬到 GateLo 度开始做这一遍、GateHi 度全做（没写 = 一直做）
    internal int Reps = 1;              // 这一遍里「量 → 让」最多来回几次（往上翻的那遍：链短，一次让完按长度收回来就不够了）；只对前一遍已经让过的链有用
    internal bool ShareInner;           // 第一遍的里层这一遍也当里层（外套那遍的裙子点）：第一遍这一帧蒙好、量好的直接用，不重算（两遍的表格要一样）
    Layer _shared;                      // = 第一遍的 Inner（没开 = null）
    float[] _shEx;                      // 它对着这一遍的外层：静止形状里就露出多少
    SimMesh _first;                     // 第一遍
    bool[] _inPrev;                     // _order 里每条链前一遍管不管（管的话它这一帧摆好了就不再摆）
    bool _lean;                         // 三层配置：没被让的链不重摆（两层的 B 照原来，一位不差）
    bool[] _needLm;                     // 这条链要不要先换成骨盆局部的矩阵
    const float Every = 1f / 170f;      // 三层配置：离上次量不到这么多秒的帧不重新量，把上次让开的量套在这一帧的物理上（240 帧 = 两帧量一次；170 帧以下每帧都量）
    float _since;                       // 离上次量过了多久
    bool _solved;                       // 量过、上次的量还能接着用
    bool _live;                         // 这一帧的显示摆好了（后一遍接着用）
    float _gate = 1f;                   // 这一帧做几成
    int[] _showK;                       // _show 里每条链在 Chains 里的下标
    bool[] _still;                      // 这一帧没被让的链（不用重摆）
    Vector3[][] _acc2, _ofs2, _sum2;    // 前一遍已经让过的链这一遍再让一次（W 的衬衫：先横着让，还露着的再往上翻）：另外要让的量 / 平滑后的 / 加上前一遍的（按 Chains 下标；不用再让的 = null）
    bool _more;                         // 上一帧这一遍另外让过（门关上后还要收回来）
    internal int[] Pivot;               // 挂点能整片转开的链（Chains 下标；null = 没有）
    internal float PivotMax;            // 最多转几度
    float[] _pvWant;                    // 这一帧每条链要转几度（弧度；Shove 里取各点要的最大）
    float _pvGate;                      // 这一帧门开了几成（0～1，按大腿抬角）
    Vector3[] _pvLev;                   // 这一帧每条能转的链：挂点每转一弧度链根往哪挪多少（世界，米）
    int[] _pvK;                         // 外层每点主要挂在哪条能转的链上（-1 = 不挂能转的链；整个 null = 没有能转的）
    internal int BendBy = -1;           // 从哪条链的挂点（胸口）量里外；-1 = 胯上一根直的轴
    internal float BendUp;              // 胸口中心在那根骨上面多少米
    internal int[] ColIdx;              // 这一遍的里层是几根胶囊（上臂；SimRig.Cols 的下标）：外层的点从胸口往外看，陷在胶囊里就顶到它外面。胳膊抬起来时肩口的布被它带着抬，不再从布里穿出来
    internal float[][] ColEnds;         // 每根胶囊两头静止时在哪（[家链, 框架里的 x, y, z]，两条一根）
    Vector3[] _colDir;                  // 每根胶囊静止时朝哪（换装那一刻，单位长；没写 = null）
    internal float[] ColR;              // 每个外层点要离胶囊的轴多远（米；生成器算好：胶囊粗细 + 缝，静止时本来就比这近的按静止时那么近 = 静止时一点不顶）
    internal int[][] Free;              // 能整片挪开的几块（Chains 下标，一块可以是几条链；都只有一节骨）
    sealed class Slab                   // 一块：它的外层点、每点挂在这块上几成、挂在哪根骨（胸口）；中心、这一帧要的 / 画出来的 平移（米）和转动（轴 × 弧度）都在那根骨的局部
    {
        internal int[] K, S;
        internal float[] W;
        internal SimChain Of;           // 挂在哪根骨 = 这条链的挂点（⚠️ 每次现取：换装那一刻挂点会临时换成静止替身，存下来就是死的）
        internal SimBone A => Of.Anchor;
        internal Vector3[] Rest;        // 每根胶囊静止时朝哪（那根骨的局部，单位长）
        internal Vector3 C, T, V, T1, V1;
    }
    Slab[] _slab;                       // null = 没有
    internal float[][] Follow;          // 链根跟着某一块一起挪的链：[Chains 下标, 第几块, 跟几成]
    int[] _folOf;                       // 每条链是 Follow 里的第几条（-1 = 不跟）
    int[] _slabOf;                      // 每条链在哪一块（-1 = 不在）
    Vector3[] _restAt;                  // 换装那一刻每个外层点静止时在哪（只有整块抬的那遍留着）
    bool[] _slabPt;                     // 每个外层点主要挂在能挪的块上（不再按节分）
    SimCol[] _cols;
    float[] _capNeed;                   // 这一帧每个外层点要被胶囊顶出去多少
    internal float EaseIn, EaseOut;     // 让出去 / 收回来的平滑时间（秒；EaseOut = 0 → 照旧：立刻让、0.03 秒收）。走路一步一颠，要让的量跟着一步一跳，头发 / 披肩 / 袖子就一直抖；慢慢收 = 走着时停在让开的位置
    Quaternion _easeR; bool _easeHas;   // 上次平滑时胯的朝向：让的量跟着人转（不然一转身还朝着原来那边）
    internal float Gain = MaxGain;      // 这一遍里一个点的量分给节点时最多放大几倍（几层布接着让的话，一层放大一次、越往外推得越过头）
    internal int[] Tie;                 // 画出来时同一节不许比站好时离得更远的两条链（null = 没有）
    float[] _tieL;                      // 站好时每节隔多远（米）
    const float BendR = 0.22f;          // 胸口中心以上：仰角 × 它 = 表里的高（米）
    internal bool RestBody;             // 静止形状按静止骨架摆
    bool Bend => BendBy >= 0;
    SimRig[] _far;                      // 每条链：在别的部位的物理里的话 = 那一份（只读它显示出来的样子，不改）；自己的 = null
    Vector3 Shift(int k) => _far[k] == null ? Vector3.Zero : _far[k].World - _own.World;
    SimRig _own;
    SimBone _chest;                     // 胸口那根骨
    Vector3 _chestUp = Vector3.UnitY;   // 站直时「上」在它里面的方向
    Vector3 _bc;                        // 这一帧胸口中心在哪（骨盆局部）
    internal bool BendHip;              // 胸口以下按身体中线量（胸口 → 胯，胯以下竖直）；不开 = 从胸口竖直往下。弯腰时胸口比胯靠前二十几厘米，竖线早不在裙子中间了，斜着量会把 3 厘米的重叠算成 9 厘米
    internal float RootSoft;            // 外层的链离链根这么多米以内少让（0 → 全让渐变；0 = 都全让）
    internal int[] Near;                // 里层贴着外层根部的点（兜帽 × 长发；null = 没有）：另记一张表，不按 RootSoft 打折，陷进去 NearSlack 米以内不管
    internal float NearSlack;
    internal float[] NearBy;            // 每条链（Chains 的顺序）让它们几成（null = 都全让）：只有正中那几束盖着兜帽，两边的别跟着往外鼓
    bool[] _nearPt;                     // 里层每个点是不是（null = 没有）
    float[] _dnNear;                    // 它们的「要让」表（同 _dn）
    float[] _shRaw;                     // 每一份没按 RootSoft 打折的占几成（同 _shA）
    internal bool LayUp;                // 外层是会铺在背上的长发：铺着的时候（SimChain.Back 过半）改成往上量 —— 表变成「左右 × 身体长」的地形图，格里 = 布最高到哪
    bool _laid;                         // 这一帧就是这样量的
    Vector3 _ln, _lx, _ly;              // 往上 / 左右 / 沿身体（胯局部）
    const float LayCell = 0.04f, LayBase = 1f;          // 左右一格多宽（米）；高度从胸口中心下面 1 米算起（保证是正数）
    const float LayMore = 0.02f;        // 铺着时缝再多留这么多米：发束有厚度，采样点按站着挑的，底下还会垂出来一点
    Vector3 _bh;                        // 这一帧胸口中心比胯偏出去的水平那一截
    float _by = 1f;                     // 胸口中心比胯高多少（米）
    bool _ready;
    Vector3 _up = Vector3.UnitY, _ax = Vector3.UnitX, _az = Vector3.UnitZ;     // 骨盆局部：上、两条水平轴（换装那一刻量）
    float[] _hw, _hr;                   // 格点（方位 _na × 高 _nh + 1）：摊外层时 = 权重和、权重 × 离竖轴距离的和；FillOuter 收尾后 = 满几成（0～1）、外层离竖轴多远
    float[] _dn;                        // 格点「要让」多少（米；这一帧）
    int _na, _nh;
    Vector3[][] _push;                  // 这一帧每条链每节要往外让多少
    float[][] _pmax;                    // Shove 里每节收到的最大那一份（米）
    int[] _parent;                      // 父链在 Chains 里的下标（-1 = 顶层 / 父链不在这里）
    SimChain[] _order;                  // 外层要改显示的链 + 里层的链（父链在前）
    Vector3 _lastPel;                   // 上一帧的胯：布都睡着、胯一点没动 = 显示照上一帧
    Vector3[][] _lp; Quaternion[][] _lr;   // 每条链每节显示的骨换到骨盆局部（每帧 / 链动了重算一次，采样点就不用一个个转）
    Vector3[] _ap; Quaternion[] _ar;       // 每条链挂点换到骨盆局部
    Matrix4x4[][] _lm; Matrix4x4[] _am;    // 同上写成矩阵（转 + 平移）：蒙皮每个点每根骨只要一次矩阵乘
    SimChain[] _show;                      // 外层的链（有外层点挂在它的节上）+ 挂在它们上面的分叉链：只有它们会被让，重摆只摆它们
    Vector3 _pp; Quaternion _prot = Quaternion.Identity, _pinv = Quaternion.Identity;     // 这一帧的胯
    Quaternion _lastPelR;
    bool _hasLast;
    readonly List<(int K, int N, float A)> _share = new(8);

    /// 换装那一刻，每一遍各自准备
    internal void Init(SimRig rig)
    {
        for (SimMesh m = this; m != null; m = m.Next)
        {
            if (!m.RestBody || m.Chains == null || rig.Pelvis == null) { m.InitOne(rig); continue; }
            var real = new SimBone[m.Chains.Length];        // 先把挂点换成「静止骨架摆在现在的胯上」的替身，量完换回来
            for (int k = 0; k < real.Length; k++)
            {
                SimChain c = m.Chains[k];
                real[k] = c?.Anchor;
                if (c != null && c.HasAr && c.Anchor != null) c.Anchor = new SimBone { Ok = true, P = rig.Pelvis.P + Vector3.Transform(c.ArP, rig.Pelvis.R), R = Quaternion.Normalize(rig.Pelvis.R * c.ArR) };
            }
            try { m.InitOne(rig); }
            finally { for (int k = 0; k < real.Length; k++) if (m.Chains[k] != null) m.Chains[k].Anchor = real[k]; }
            m._chest = m.Bend ? m.Chains[m.BendBy].Anchor : null;
        }
    }

    /// 所有链按挂点摆回静止形状 → 每个采样点在家链框架里还原 → 存成各骨的局部偏移；有一样不对就这一遍不做（显示 = 物理）
    void InitOne(SimRig rig)
    {
        _ready = _live = _solved = false;
        _since = 0f;
        _own = rig;
        _far = new SimRig[Chains?.Length ?? 0];
        for (int k = 0; k < _far.Length; k++) if (Chains[k]?.Rig != null && Chains[k].Rig != rig) _far[k] = Chains[k].Rig;
        if (Chains == null || Inner == null || Outer == null || rig.Pelvis == null || !rig.Pelvis.Ok) return;
        foreach (SimChain c in Chains)
            if (c == null || !c.Ready || (c.Parent == null && (c.Anchor == null || !c.Anchor.Ok))) return;
        var rx = new Vector3[Chains.Length][];
        var rr = new Quaternion[Chains.Length][];
        for (int k = 0; k < Chains.Length; k++)
        {
            rx[k] = new Vector3[Chains[k].N];
            rr[k] = new Quaternion[Chains[k].N];
            RestOf(Chains[k], rx[k], rr[k]);
        }
        if (!Bind(Inner, rx, rr) || !Bind(Outer, rx, rr)) return;
        ShareRest(rx);
        _colDir = ColIdx == null || ColEnds == null || ColEnds.Length != ColIdx.Length * 2 ? null : new Vector3[ColIdx.Length];
        for (int i = 0; _colDir != null && i < _colDir.Length; i++) _colDir[i] = M.Dir(RestPoint(ColEnds[i * 2 + 1], rx) - RestPoint(ColEnds[i * 2], rx), Vector3.UnitY);
        _tieL = Tie == null ? null : new float[Chains[Tie[0]].N];
        for (int i = 0; _tieL != null && i < _tieL.Length; i++) _tieL[i] = (rx[Tie[0]][i] - rx[Tie[1]][i]).Length();
        _up = M.Dir(Vector3.Transform(Vector3.UnitY, Quaternion.Inverse(rig.Pelvis.R)), Vector3.UnitY);
        if (RestBody && Bend && Chains[BendBy].HasAr)       // 「上」也按静止骨架的，换装那一刻胯歪着也不要紧
            _up = M.Dir(Vector3.Transform(Vector3.Transform(Chains[BendBy].UpHang, Chains[BendBy].RootRot), Chains[BendBy].ArR), _up);
        _ax = M.Dir(Vector3.Cross(_up, MathF.Abs(_up.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX), Vector3.UnitX);
        _az = Vector3.Cross(_ax, _up);
        if (Bend)
        {
            SimChain oc = Chains[BendBy];
            _chest = oc.Anchor;
            _chestUp = M.Dir(Vector3.Transform(oc.UpHang, oc.RootRot), Vector3.UnitY);
            BendNow(rig.Pelvis.P, Quaternion.Inverse(rig.Pelvis.R), Vector3.Zero);
        }
        PivotInit(rx, rig.Pelvis.P);
        _cols = ColIdx == null || ColR == null || ColR.Length != Outer.N ? null : Array.ConvertAll(ColIdx, i => i >= 0 && i < rig.Cols.Count ? rig.Cols[i] : null);
        _capNeed = _cols == null ? null : new float[Outer.N];
        Outer.P = _cols == null ? null : new Vector3[Outer.N];
        _na = Math.Max(4, (int)MathF.Ceiling(360f / MathF.Max(1f, CellAz)));
        _nh = Math.Max(1, (int)MathF.Ceiling((BandHi - BandLo) / MathF.Max(1e-3f, CellH)));
        _hw = new float[_na * (_nh + 1)];
        _hr = new float[_hw.Length];
        _dn = new float[_hw.Length];
        _nearPt = Near == null || Near.Length == 0 ? null : new bool[Inner.N];
        _dnNear = _nearPt == null ? null : new float[_hw.Length];
        for (int i = 0; _nearPt != null && i < Near.Length; i++) if (Near[i] >= 0 && Near[i] < Inner.N) _nearPt[Near[i]] = true;
        Cache(Inner);
        Cache(Outer);
        Alloc(rig);
        for (_first = this; _first.Prev != null; ) _first = _first.Prev;
        _shared = ShareInner && _first != this && _first._ready ? _first.Inner : null;
        if (ShareInner && _shared == null) return;
        RestExcess(rig.Pelvis.P, Quaternion.Inverse(rig.Pelvis.R));
        Slabs();
        _ready = true;
        OffOne();
    }

    /// 每层「这一帧」的缓存
    static void Cache(Layer L)
    {
        L.Ok = new bool[L.N]; L.Hz = new Vector3[L.N];
        L.R = new float[L.N]; L.Fa = new float[L.N]; L.Fb = new float[L.N]; L.Wb = new float[L.N];
    }

    /// 显示用的数组、让的量、父链下标、显示的先后
    void Alloc(SimRig rig)
    {
        _push = new Vector3[Chains.Length][];
        _pmax = new float[Chains.Length][];
        _parent = new int[Chains.Length];
        for (int k = 0; k < Chains.Length; k++)
        {
            SimChain c = Chains[k];
            _push[k] = new Vector3[c.N];
            _pmax[k] = new float[c.N];
            _parent[k] = Array.IndexOf(Chains, c.Parent);
            if (_far[k] != null) continue;          // 别的部位的链：显示归它那边管
            c.ShowX = new Vector3[c.N]; c.ShowB = new Vector3[c.N]; c.ShowAcc = new Vector3[c.N]; c.ShowOff = new Vector3[c.N];
            c.ShowR = new Quaternion[c.N];
        }
        _lp = new Vector3[Chains.Length][]; _lr = new Quaternion[Chains.Length][]; _lm = new Matrix4x4[Chains.Length][];
        _ap = new Vector3[Chains.Length]; _ar = new Quaternion[Chains.Length]; _am = new Matrix4x4[Chains.Length];
        for (int k = 0; k < Chains.Length; k++) { _lp[k] = new Vector3[Chains[k].N]; _lr[k] = new Quaternion[Chains[k].N]; _lm[k] = new Matrix4x4[Chains[k].N]; }
        var order = new List<SimChain>(Chains);
        order.Sort((a, b) => rig.Chains.IndexOf(a).CompareTo(rig.Chains.IndexOf(b)));
        _order = order.ToArray();
        _show = ShowChains();
        _showK = new int[_show.Length];
        _still = new bool[_show.Length];
        _acc2 = _ofs2 = _sum2 = null;
        for (int j = 0; j < _show.Length; j++)
        {
            int k = _showK[j] = Array.IndexOf(Chains, _show[j]);
            bool again = false;
            for (SimMesh m = Prev; m != null; m = m.Prev) again |= m._show != null && Array.IndexOf(m._show, _show[j]) >= 0;
            if (!again) continue;
            _acc2 ??= new Vector3[Chains.Length][]; _ofs2 ??= new Vector3[Chains.Length][]; _sum2 ??= new Vector3[Chains.Length][];
            int n = _show[j].N;
            _acc2[k] = new Vector3[n]; _ofs2[k] = new Vector3[n]; _sum2[k] = new Vector3[n];
        }
        _hasLast = _more = false;
        _inPrev = new bool[_order.Length];
        for (int j = 0; j < _order.Length; j++)
            for (SimMesh m = Prev; m != null && !_inPrev[j]; m = m.Prev) _inPrev[j] = m.Chains != null && Array.IndexOf(m.Chains, _order[j]) >= 0;      // 前面哪一遍管过都算（隔着一遍的也不能从头再来）
        _lean = Prev != null || Next != null || Bend;
        foreach (SimChain c in _order) if (!_inPrev[Array.IndexOf(_order, c)] && _far[Array.IndexOf(Chains, c)] == null) c.ShowPhys = _lean;     // 第一次见到这条链：先当不会挪
        foreach (SimChain c in _show) c.ShowPhys = false;
        PickDirect();
    }

    /// 会被让的链：外层点挂在它某一节上的，加上挂在这些链上的分叉链（父链在前）
    SimChain[] ShowChains()
    {
        var on = new bool[Chains.Length];
        for (int e = 0; e < Outer.BC.Length; e++) if (Outer.BC[e] >= 0 && Outer.BN[e] >= 0) on[Outer.BC[e]] = true;
        if (Follow != null) foreach (float[] f in Follow) if (f is { Length: 3 } && (int)f[0] >= 0 && (int)f[0] < on.Length) on[(int)f[0]] = true;      // 跟着肩口挪的绳子自己没有外层点，也要摆
        var list = new List<SimChain>();
        foreach (SimChain c in _order)
        {
            int k = Array.IndexOf(Chains, c);
            if (_parent[k] >= 0 && on[_parent[k]]) on[k] = true;
            if (on[k]) list.Add(c);
        }
        return list.ToArray();
    }

    /// 静止形状里：外层摊成表，里层每个点露出外层（+ 缝）多少 = Excess（站着本来就这样，每帧扣掉）
    void RestExcess(Vector3 pp, Quaternion pinv)
    {
        ExcessMax = 0f;
        for (int s = 0; s < Outer.N; s++) Place(Outer, s, Vector3.Transform(Outer.Rest[s] - pp, pinv));
        FillOuter();
        Inner.Excess = new float[Inner.N];
        for (int s = 0; s < Inner.N; s++)
        {
            Place(Inner, s, Vector3.Transform(Inner.Rest[s] - pp, pinv));
            if (!Inner.Ok[s]) continue;
            float m = OuterAt(Inner.Fa[s], Inner.Fb[s], out float cov0);
            if (m >= 0f) Inner.Excess[s] = MathF.Max(0f, Inner.R[s] + Gap - m) * CoverW(cov0) * Inner.Wb[s];    // 站着时这一点算几成就扣几成：站姿一点不让，被顶到盖满时只少让站姿里算数的那份
            if (Inner.Excess[s] > ExcessMax) ExcessMax = Inner.Excess[s];
        }
        _restAt = Free == null ? null : (Vector3[])Outer.Rest.Clone();          // 整块抬的那几块要按静止时的点量中心
        if (_shared != null)
        {
            _shEx = new float[_shared.N];
            for (int s = 0; s < _shared.N; s++)
            {
                Place(_shared, s, Vector3.Transform(_shared.Rest[s] - pp, pinv));
                if (!_shared.Ok[s]) continue;
                float m = OuterAt(_shared.Fa[s], _shared.Fb[s], out float cov0);
                if (m >= 0f) _shEx[s] = MathF.Max(0f, _shared.R[s] + Gap - m) * CoverW(cov0) * _shared.Wb[s];
                if (_shEx[s] > ExcessMax) ExcessMax = _shEx[s];
            }
            _shared.Rest = null;
        }
        Outer.Rest = null;
        bool later = false;                 // 后面还有一遍要用这份里层的静止位置就先留着
        for (SimMesh m = Next; m != null; m = m.Next) later |= m.ShareInner;
        if (Prev != null || !later) Inner.Rest = null;
    }

    /// 一条链按挂点（分叉的按父链静止形状里那根骨）摆出来的静止形状
    static void RestOf(SimChain c, Vector3[] x, Quaternion[] r)
    {
        if (c.Parent == null)
        {
            SimRig.RestPose(c, c.Anchor.P + Vector3.Transform(c.RootOff, c.Anchor.R), Quaternion.Normalize(c.Anchor.R * c.RootRot), x, r);
            return;
        }
        var px = new Vector3[c.Parent.N];
        var pr = new Quaternion[c.Parent.N];
        RestOf(c.Parent, px, pr);
        Quaternion q = pr[c.ParentAt];
        SimRig.RestPose(c, px[c.ParentAt] + Vector3.Transform(c.RootOff, q), Quaternion.Normalize(q * c.RootRot), x, r);
    }

    /// 一层：每个点在家链静止框架（e1 = 链根 → 末节，e2 = 往参考链链根那边、去掉 e1 那份，e3 = e1 × e2）里还原，算各骨局部偏移
    bool Bind(Layer L, Vector3[][] rx, Quaternion[][] rr)
    {
        L.BL = new Vector3[L.N * 4];
        L.Rest = new Vector3[L.N];
        for (int s = 0; s < L.N; s++)
        {
            int h = L.Home[s];
            Vector3 x0 = rx[h][0], d = rx[h][Tip[h]] - x0, q = rx[Ref[h]][0] - x0;
            float len = d.Length();
            if (len < 1e-5f) return false;
            Vector3 e1 = d / len, e2 = q - e1 * Vector3.Dot(q, e1);
            if (e2.LengthSquared() < 1e-10f) return false;
            e2 = Vector3.Normalize(e2);
            Vector3 c = L.Comp[s], v = x0 + (e1 * c.X + e2 * c.Y + Vector3.Cross(e1, e2) * c.Z) * len;
            L.Rest[s] = v;
            for (int e = s * 4; e < s * 4 + 4 && L.BC[e] >= 0; e++)
            {
                SimChain ch = Chains[L.BC[e]];
                bool anchor = L.BN[e] < 0;
                Vector3 p = anchor ? ch.Anchor.P : rx[L.BC[e]][L.BN[e]];
                Quaternion r = anchor ? ch.Anchor.R : rr[L.BC[e]][L.BN[e]];
                L.BL[e] = Vector3.Transform(v - p, Quaternion.Inverse(r));
            }
        }
        return true;
    }

    /// 家链静止框架里的一点（[家链, x, y, z]，按链长归一；同 Bind）
    Vector3 RestPoint(float[] p, Vector3[][] rx)
    {
        int h = (int)p[0];
        Vector3 x0 = rx[h][0], d = rx[h][Tip[h]] - x0, q = rx[Ref[h]][0] - x0;
        float len = d.Length();
        Vector3 e1 = d / len, e2 = Vector3.Normalize(q - e1 * Vector3.Dot(q, e1));
        return x0 + (e1 * p[1] + e2 * p[2] + Vector3.Cross(e1, e2) * p[3]) * len;
    }

    /// 显示 = 物理（回原形时，每一遍都收）
    internal void Off()
    {
        for (SimMesh m = this; m != null; m = m.Next) m.OffOne();
    }

    /// 这一遍不做：它管的链显示 = 物理（前一遍摆好的链不动）
    void OffOne()
    {
        _live = _more = _solved = _easeHas = false;
        if (_ofs2 != null) foreach (Vector3[] o in _ofs2) if (o != null) Array.Clear(o);
        if (Chains == null) return;
        foreach (SimChain c in Chains)
        {
            if (c == null || Kept(c) || _own != null && c.Rig != null && c.Rig != _own) continue;
            c.Shown = c.PivOn = false;
            c.PivAngle = 0f;
            if (_slab != null) foreach (Slab g in _slab) g.T = g.V = g.T1 = g.V1 = Vector3.Zero;
            if (c.ShowOff != null) { Array.Clear(c.ShowOff); Array.Clear(c.ShowAcc); }
        }
    }

    /// 这条链前一遍这一帧已经摆好了显示（让过的照让过的样子）
    bool Kept(SimChain c)
    {
        if (Prev == null || !Prev._live) return false;
        for (SimMesh m = Prev; m != null; m = m.Prev) if (m.Chains != null && Array.IndexOf(m.Chains, c) >= 0) return true;
        return false;
    }

    /// 一帧（物理算完以后）：一遍一遍做
    internal void Show(SimRig rig, float dt)
    {
        for (SimMesh m = this; m != null; m = m.Next) m.ShowOne(rig, dt);
    }

    /// 一遍：显示先 = 物理 → 两层的点按显示的骨蒙好 → 外层摊成表、里层露出来的记成格点要让多少 → 外层按它往外让 → 收回来的平滑
    void ShowOne(SimRig rig, float dt)
    {
        if (!_ready || rig.Pelvis == null || !rig.Pelvis.Ok) { OffOne(); _hasLast = false; return; }
        bool same = _hasLast && rig.Pelvis.P == _lastPel && rig.Pelvis.R == _lastPelR;
        _lastPel = rig.Pelvis.P; _lastPelR = rig.Pelvis.R; _hasLast = true;
        if (same && AllAsleep()) return;        // 布都睡着、胯一点没动：物理一个数没变，显示照上一帧
        float frame = dt;
        if (_lean)
        {
            _since += dt;
            bool skip = _solved && (_acc2 != null ? Prev._reused : _since < Every);     // 同一层再让一次的那遍跟着前一遍走：它没重新量，这遍也不用
            _reused = false;
            if (skip && Reuse(rig.Pelvis.R, frame)) return;
            dt = EaseOut > 0f ? frame : _since;     // 慢收的每帧都平滑一步（没重新量的帧也走），只算这一帧的时间
            _since = !_solved && Prev != null && _acc2 == null ? Every * 0.5f : 0f;     // 外套那遍和第一遍错开一帧
        }
        _gate = GateHi > GateLo ? Smooth(GateLo, GateHi, rig.MaxThighLift()) : 1f;
        if (_gate <= 0f && !_more && Prev != null && Prev._live) { _live = true; _solved = false; return; }     // 大腿没抬起来：这一遍不做，显示照前一遍
        bool prev = Prev != null && Prev._live;
        for (int j = 0; j < _order.Length; j++)
        {
            SimChain c = _order[j];
            if (!c.Live) { OffOne(); return; }
            if (prev && _inPrev[j] || c.Rig != null && c.Rig != _own) continue;
            if (c.ShowPhys) { c.Shown = c.PivOn = false; continue; }
            Array.Clear(c.ShowAcc);
            Pose(c, c.ShowAcc, false);
        }
        _live = _solved = true;
        if (_acc2 != null) foreach (Vector3[] a in _acc2) if (a != null) Array.Clear(a);
        _pp = rig.Pelvis.P; _prot = rig.Pelvis.R; _pinv = Quaternion.Inverse(_prot);
        if (Bend) BendNow(_pp, _pinv, Shift(BendBy));
        if (LayUp) LayNow(rig);
        for (int k = 0; k < Chains.Length; k++) if (_needLm[k]) Local(k);
        if (_slab != null) SlabFirst();
        PlaceAll(Inner);
        PlaceAll(Outer);
        FillOuter();
        PivotPre();
        if ((Deficit() | Caps()) && Shove())
        {
            Apply();
            for (int r = 1; r < Reps && _acc2 != null && Again(); r++) { }
        }
        if (_pvK != null) _pvGate = Smooth(PivLiftLo, PivLiftHi, rig.MaxThighLift());
        Ease(dt);
    }

    /// 这一帧不重新量：会被让的链按上次让开的总量摆在这一帧的物理上；有链没活着 = false（照常走一遍，由那边收）
    /// ⚠️ 一遍里「头一次让的」和「再让一次的」混着时（莉丝贝特的空袖 / 披肩），头一次让的也得摆：漏了的话 170 帧以上每隔一帧停在上一帧的朝向，袖子来回跳两厘米
    bool Reuse(Quaternion pel, float dt)
    {
        foreach (SimChain c in _order) if (!c.Live) return false;
        if (_acc2 != null && !Prev._live) return false;
        if (EaseOut > 0f)
        {
            TurnWith(pel, true);
            _prot = pel;
            Ease(dt);
            return _live = _reused = true;
        }
        for (int j = 0; j < _show.Length; j++)
            if (_acc2?[_showK[j]] == null && !PoseSlab(_showK[j])) Pose(_show[j], _show[j].ShowTot, true);      // 再让一次的不用摆：前一遍摆的就是两遍加起来的
        return _live = _reused = true;
    }

    /// 慢收（EaseOut）：留着的让开量跟着胯一起转（不然一转身还朝着原来那边）；want = 上次量出来「要让的」也转（这一帧没重新量，接着往它走）
    void TurnWith(Quaternion pel, bool want)
    {
        if (EaseOut <= 0f) return;
        if (_easeHas && pel != _easeR)
        {
            Quaternion t = Quaternion.Normalize(pel * Quaternion.Inverse(_easeR));
            for (int j = 0; j < _show.Length; j++)
            {
                int k = _showK[j];
                Spin(_ofs2?[k] ?? _show[j].ShowOff, t);
                if (want) Spin(_acc2?[k] ?? _show[j].ShowAcc, t);
            }
        }
        _easeR = pel;
        _easeHas = true;
    }

    static void Spin(Vector3[] v, Quaternion t)
    {
        for (int i = 0; i < v.Length; i++) if (v[i] != Vector3.Zero) v[i] = Vector3.Transform(v[i], t);
    }

    bool _reused;                       // 这一帧没重新量

    /// 按已经要让的量把外层重摆一次，再量还露着多少、不够再让；够了 = false
    bool Again()
    {
        foreach (int k in _showK)
        {
            if (_acc2[k] == null) continue;
            Vector3[] sum = _sum2[k], own = Chains[k].ShowTot, acc = _acc2[k];
            for (int i = 1; i < sum.Length; i++) sum[i] = own[i] + acc[i];
            Vector3[] keep = Chains[k].ShowTot;
            Pose(Chains[k], sum, false);
            Chains[k].ShowTot = keep;
            if (_needLm[k]) Local(k);
        }
        PlaceAll(Outer);
        FillOuter();
        if (!Deficit() || !Shove()) return false;
        Apply();
        return true;
    }

    /// 这一帧要让的记进每条链让的总量（按它摆显示在 Ease 里一起做）
    void Apply()
    {
        if (_tieL != null) Tied();
        for (int k = 0; k < Chains.Length; k++)
        {
            Vector3[] acc = _acc2?[k] ?? Chains[k].ShowAcc, push = _push[k];
            for (int i = 1; i < acc.Length; i++) acc[i] += push[i];
        }
    }

    /// 两条要连着的链：让开以后比站好时离得远的，各往中间拉一半
    void Tied()
    {
        SimChain a = Chains[Tie[0]], b = Chains[Tie[1]];
        Vector3[] xa = a.ShowPhys ? a.X : a.ShowX, xb = b.ShowPhys ? b.X : b.ShowX, pa = _push[Tie[0]], pb = _push[Tie[1]];
        for (int i = 1; i < _tieL.Length; i++)
        {
            Vector3 d = xb[i] + pb[i] - xa[i] - pa[i];
            float m = d.Length();
            if (m <= _tieL[i] || m < 1e-6f) continue;
            d *= 0.5f * (1f - _tieL[i] / m);
            pa[i] += d; pb[i] -= d;
        }
    }

    /// 这些链都睡着了
    bool AllAsleep()
    {
        if (_shared != null && !_first.AllAsleep()) return false;
        foreach (SimChain c in _order) if (!c.Asleep) return false;
        return true;
    }

    /// 收回来的平滑：这一帧要让的比上一帧少的节，从上一帧的量往这一帧走 dt / ShowEase；多的立刻到位。然后按平滑后的量定显示
    void Ease(float dt)
    {
        float k = MathF.Min(1f, dt / ShowEase);
        bool slow = EaseOut > 0f;
        float kIn = slow ? 1f - MathF.Exp(-dt / MathF.Max(1e-3f, EaseIn)) : 1f, kOut = slow ? 1f - MathF.Exp(-dt / EaseOut) : k;
        TurnWith(_prot, false);
        for (int j = 0; j < _show.Length; j++)
        {
            SimChain c = _show[j];
            Vector3[] acc = _acc2?[_showK[j]] ?? c.ShowAcc, off = _ofs2?[_showK[j]] ?? c.ShowOff;
            float most = 0f;
            for (int i = 1; i < c.N; i++)
            {
                Vector3 o = acc[i], prev = off[i];
                off[i] = o.LengthSquared() >= prev.LengthSquared() ? (slow ? prev + (o - prev) * kIn : o) : prev + (o - prev) * kOut;
                most = MathF.Max(most, off[i].LengthSquared());
            }
            _still[j] = _lean && most < 1e-10f && (_slabOf == null || _slabOf[_showK[j]] < 0 && _folOf[_showK[j]] < 0) && _ofs2?[_showK[j]] == null && c.PivAxisLocal == Vector3.Zero && c.Parent == null;     // 不到 0.01 毫米：开头按物理摆的那份就是它
        }
        if (_pvK != null) PivotEase(dt);
        if (_ofs2 != null) More();
        if (_slab != null) foreach (Slab g in _slab) EaseSlab(g, kIn, kOut);
        for (int j = 0; j < _show.Length; j++)
        {
            if (PoseSlab(_showK[j])) continue;
            if (!_still[j]) Pose(_show[j], _sum2?[_showK[j]] ?? _show[j].ShowOff, true, Shift(_showK[j], false));
            else _show[j].ShowTot = _show[j].ShowOff;
        }
    }

    /// 前一遍让过、这一遍又让的链：两遍的量加起来；这一遍都收完了就记下（下一帧门关着可以整个跳过）
    void More()
    {
        _more = false;
        foreach (int k in _showK)
        {
            if (_ofs2[k] == null) continue;
            Vector3[] off = _ofs2[k], sum = _sum2[k], own = Chains[k].ShowTot;
            for (int i = 1; i < off.Length; i++)
            {
                if (off[i].LengthSquared() < 1e-10f) off[i] = Vector3.Zero;     // 不到 0.01 毫米 = 收完了
                else _more = true;
                sum[i] = own[i] + off[i];
            }
        }
    }

    /// 一条链的显示：链根 / 起点朝向（顶层 = 物理的，pivot 时挂点转开了链根跟着挪；分叉的跟父链显示出来的那根骨）→ 按物理的骨朝向接原长摆好 → 加上自己往外让的量 → 重算骨朝向（也重新接原长 = 游戏里画出来的）
    static void Pose(SimChain c, Vector3[] off, bool pivot, Vector3 shift = default)
    {
        SimChain q = c.Parent;
        c.ShowTot = off;
        bool moved = q != null && q.Shown;
        Vector3 root = moved ? q.ShowX[c.ParentAt] + Vector3.Transform(c.RootOff, q.ShowR[c.ParentAt]) : c.X[0];
        Quaternion drive = moved ? Quaternion.Normalize(q.ShowR[c.ParentAt] * c.RootRot) : c.Drive;
        c.PivOn = pivot && q == null && c.PivAngle > PivEps && c.Anchor != null && c.PivAxisLocal != Vector3.Zero;
        if (c.PivOn)        // 挂点绕自己的头转开，链根跟着挪（链根以下整条跟着链根平移，各骨朝向照物理）
        {
            c.PivR = M.AngleAxis(c.PivAngle, Vector3.Transform(c.PivAxisLocal, c.Anchor.R));
            root = c.Anchor.P + Vector3.Transform(root - c.Anchor.P, c.PivR);
            moved = true;
        }
        Vector3[] x = c.ShowX;
        x[0] = root;
        for (int i = 1; i < c.N; i++) x[i] = x[i - 1] + Vector3.Transform(c.Off[i], c.Rot[i - 1]);
        Array.Copy(x, c.ShowB, c.N);
        if (shift != Vector3.Zero) { x[0] += shift; if (c.N == 2) x[1] += shift; moved = true; }          // 只挪链根，下面几节还奔原来的地方去（再接原长）；只有一节的整条平移
        for (int i = 1; i < c.N; i++)
        {
            x[i] += off[i];
            moved |= off[i].LengthSquared() > 1e-12f;
        }
        c.Shown = moved;
        if (!moved) { Array.Copy(c.Rot, c.ShowR, c.N); return; }
        Quaternion b = drive;
        for (int i = 1; i < c.N; i++)
        {
            Vector3 tdir = M.Dir(Vector3.Transform(c.Off[i], b), Vector3.UnitY);
            Quaternion fin = Quaternion.Normalize(M.FromTo(tdir, M.Dir(x[i] - x[i - 1], tdir)) * b);
            c.ShowR[i - 1] = fin;
            x[i] = x[i - 1] + Vector3.Transform(c.Off[i], fin);
            b = Quaternion.Normalize(fin * c.LocalRot[i]);
        }
        c.ShowR[c.N - 1] = b;
    }

    /// 调试核对用：第 s 个采样点现在（按显示的骨）在哪；没准备好 = false
    internal bool Sample(bool outer, int s, out Vector3 v)
    {
        Layer L = outer ? Outer : Inner;
        v = default;
        if (!_ready || L == null || s < 0 || s >= L.N) return false;
        v = _pp + Vector3.Transform(Skin(L, s), _prot);
        return true;
    }

    /// 第 k 条链显示的骨（和挂点）换到这一帧的骨盆局部
    void Local(int k)
    {
        SimChain c = Chains[k];
        bool phys = _far[k] == null ? c.ShowPhys : !c.Shown;
        Vector3[] x = phys ? c.X : c.ShowX;
        Quaternion[] rot = phys ? c.Rot : c.ShowR;
        Vector3 pp = _pp - Shift(k);
        for (int i = 0; i < c.N; i++)
        {
            _lp[k][i] = Vector3.Transform(x[i] - pp, _pinv);
            _lr[k][i] = _pinv * rot[i];
            _lm[k][i] = Affine(_lr[k][i], _lp[k][i]);
        }
        if (c.Anchor == null || !c.Anchor.Ok) return;
        _ap[k] = Vector3.Transform(c.Anchor.P - pp, _pinv);
        _ar[k] = _pinv * c.Anchor.R;
        _am[k] = Affine(_ar[k], _ap[k]);
    }

    /// 一层的点全部蒙好、记进表的坐标
    void PlaceAll(Layer L)
    {
        if (L.Direct) for (int s = 0; s < L.N; s++) Place(L, s, SkinDirect(L, s));
        else for (int s = 0; s < L.N; s++) Place(L, s, Skin(L, s));
    }

    /// 点稀的层：按骨的位置 / 朝向直接蒙皮（先减去胯再按权重加，离世界原点再远也不丢精度），最后换到骨盆局部
    Vector3 SkinDirect(Layer L, int s)
    {
        Vector3 v = Vector3.Zero;
        for (int e = s * 4; e < s * 4 + 4 && L.BC[e] >= 0; e++)
        {
            SimChain c = Chains[L.BC[e]];
            int n = L.BN[e];
            Vector3 p = n < 0 ? c.Anchor.P : c.ShowPhys ? c.X[n] : c.ShowX[n];
            Quaternion r = n < 0 ? c.Anchor.R : c.ShowPhys ? c.Rot[n] : c.ShowR[n];
            v += (p - _pp + Vector3.Transform(L.BL[e], r)) * L.BW[e];
        }
        return Vector3.Transform(v, _pinv);
    }

    /// 三层配置：哪些层点稀、哪些链还要先换成矩阵（两层的 B 全照原来）
    void PickDirect()
    {
        _needLm = new bool[Chains.Length];
        foreach (Layer L in new[] { Inner, Outer })
        {
            var on = new bool[Chains.Length];
            int uses = 0, nodes = 0;
            for (int e = 0; e < L.BC.Length; e++) if (L.BC[e] >= 0) { uses++; on[L.BC[e]] = true; }
            for (int k = 0; k < on.Length; k++) if (on[k]) nodes += Chains[k].N;
            bool far = false;
            for (int k = 0; k < on.Length; k++) far |= on[k] && _far[k] != null;
            L.Direct = _lean && uses < nodes * 2 && !far;
            for (int k = 0; k < on.Length; k++) _needLm[k] |= !_lean || (on[k] && !L.Direct);
        }
    }

    /// 先转 r 再挪 p 的矩阵
    static Matrix4x4 Affine(Quaternion r, Vector3 p)
    {
        Matrix4x4 m = Matrix4x4.CreateFromQuaternion(r);
        m.Translation = p;
        return m;
    }

    /// 一个采样点现在（按显示的骨）在骨盆局部哪里
    Vector3 Skin(Layer L, int s)
    {
        Vector3 v = Vector3.Zero;
        for (int e = s * 4; e < s * 4 + 4 && L.BC[e] >= 0; e++)
        {
            int k = L.BC[e], n = L.BN[e];
            v += Vector3.Transform(L.BL[e], n < 0 ? _am[k] : _lm[k][n]) * L.BW[e];
        }
        return v;
    }

    /// 一个点记成骨盆局部：水平离竖轴（向量 / 距离）、表里的位置（方位格 ∈ [0, _na)、高格 ∈ [0, _nh]）；不在表管的高度里 = Ok false
    void Place(Layer L, int s, Vector3 q)
    {
        if (Bend) { PlaceBend(L, s, q); return; }
        float y = Vector3.Dot(q, _up);
        Vector3 hz = q - _up * y;
        float r = hz.Length(), fb = ((Sphere ? Atan2Deg(y - Center, r) : y) - BandLo) / CellH;
        L.Ok[s] = fb >= 0f && fb <= _nh && r >= 1e-4f;
        if (!L.Ok[s]) return;
        float fa = (Atan2Deg(Vector3.Dot(hz, _az), Vector3.Dot(hz, _ax)) + 180f) / CellAz;
        if (Sphere) { hz += _up * (y - Center); r = hz.Length(); }      // 往四面推：方向、远近都从那一点量
        L.Hz[s] = hz; L.R[s] = r; L.Fa[s] = fa >= _na ? fa - _na : fa; L.Fb[s] = fb;
        L.Wb[s] = MathF.Min(1f, MathF.Min(fb, _nh - fb) / EdgeFade);
    }

    /// 胸口中心这一帧在哪（骨盆局部）：胸口那根骨 + 沿胸口的「上」BendUp 米
    void BendNow(Vector3 pp, Quaternion pinv, Vector3 shift)
    {
        _bc = Vector3.Transform(_chest.P + Vector3.Transform(_chestUp, _chest.R) * BendUp + shift - pp, pinv);
        float y = Vector3.Dot(_bc, _up);
        _bh = _bc - _up * y;
        _by = MathF.Max(y, 0.05f);
    }

    /// bendBy 的 Place：胸口中心以下按过它的竖轴水平往外量，以上从它往四面量（高 = 仰角 × BendR 米，两截在它那一层接上）。
    /// ⚠️ 肩膀顶上是斜的：按竖轴水平量的话，头发低一点就要被推出去十几厘米、翘成钩子；从胸口中心看过去肩膀 / 披肩 / 头发都只有一层
    void PlaceBend(Layer L, int s, Vector3 q)
    {
        if (L.P != null) L.P[s] = q;
        Vector3 p = q - _bc;
        if (_laid) { PlaceLaid(L, s, p); return; }
        float y = Vector3.Dot(p, _up);
        Vector3 hz = p - _up * y;
        if (y < 0f && BendHip) hz += _bh * Math.Clamp(-y / _by, 0f, 1f);       // 胸口往下轴慢慢斜到胯，胯以下竖直
        float r = hz.Length(), fa = (Atan2Deg(Vector3.Dot(hz, _az), Vector3.Dot(hz, _ax)) + 180f) / CellAz;
        if (y > 0f) { y = Atan2Deg(y, r) * M.Rad * BendR; hz = p; r = p.Length(); }
        float fb = (y - BandLo) / CellH;
        L.Ok[s] = fb >= 0f && fb <= _nh && r >= 1e-4f;
        if (!L.Ok[s]) return;
        L.Hz[s] = hz; L.R[s] = r; L.Fa[s] = fa >= _na ? fa - _na : fa; L.Fb[s] = fb;
        L.Wb[s] = MathF.Min(1f, MathF.Min(fb, _nh - fb) / EdgeFade);
    }

    /// 长发铺在背上几成过半 = 这一帧往上量：上 = 地面的法线，沿身体 = 胯的「上」贴着地面那一份
    void LayNow(SimRig rig)
    {
        float back = 0f;
        foreach (SimChain c in _show) back = MathF.Max(back, c.Back);
        _laid = back > 0.5f && rig.GroundOn;
        if (!_laid) return;
        _ln = Vector3.Normalize(Vector3.Transform(rig.GroundN, _pinv));
        _ly = M.Dir(_up - _ln * Vector3.Dot(_up, _ln), Vector3.Zero);
        _lx = Vector3.Cross(_ly, _ln);
        if (_ly == Vector3.Zero) _laid = false;
    }

    /// 往上量的 Place：表的两边 = 左右、沿身体，「离轴多远」= 有多高
    void PlaceLaid(Layer L, int s, Vector3 p)
    {
        float r = Vector3.Dot(p, _ln) + LayBase, fa = Vector3.Dot(p, _lx) / LayCell + 0.5f * _na, fb = (Vector3.Dot(p, _ly) - BandLo) / CellH;
        L.Ok[s] = fb >= 0f && fb <= _nh && fa >= 0f && fa < _na && r > 1e-3f;
        if (!L.Ok[s]) return;
        L.Hz[s] = _ln * r; L.R[s] = r; L.Fa[s] = fa; L.Fb[s] = fb;
        L.Wb[s] = MathF.Min(1f, MathF.Min(fb, _nh - fb) / EdgeFade);
    }

    /// 快速 atan2（度，误差 < 0.01°）：每个采样点每帧要一次
    static float Atan2Deg(float y, float x)
    {
        float ax = MathF.Abs(x), ay = MathF.Abs(y), a = MathF.Min(ax, ay) / MathF.Max(MathF.Max(ax, ay), 1e-12f), q = a * a;
        float r = ((-0.0464964749f * q + 0.15931422f) * q - 0.327622764f) * q * a + a;
        if (ay > ax) r = 1.57079637f - r;
        if (x < 0f) r = 3.14159274f - r;
        return (y < 0f ? -r : r) * M.Deg;
    }

    /// (fa, fb) 周围四个格点和各占几成（双线性；方位绕一圈接上）
    void Corners(float fa, float fb, Span<int> idx, Span<float> w)
    {
        int a0 = Math.Min((int)fa, _na - 1), b0 = Math.Min((int)fb, _nh - 1), a1 = (a0 + 1) % _na;
        float ta = fa - a0, tb = fb - b0;
        idx[0] = b0 * _na + a0; idx[1] = b0 * _na + a1; idx[2] = (b0 + 1) * _na + a0; idx[3] = (b0 + 1) * _na + a1;
        w[0] = (1f - ta) * (1f - tb); w[1] = ta * (1f - tb); w[2] = (1f - ta) * tb; w[3] = ta * tb;
    }

    /// 外层的点摊到格点上（格点 = 摊到它上面的外层点离竖轴距离的加权平均；靠表上下沿的点按 Wb 少算）
    void FillOuter()
    {
        Array.Clear(_hw);
        Array.Clear(_hr);
        Span<int> idx = stackalloc int[4];
        Span<float> w = stackalloc float[4];
        for (int s = 0; s < Outer.N; s++)
        {
            if (!Outer.Ok[s]) continue;
            Corners(Outer.Fa[s], Outer.Fb[s], idx, w);
            for (int j = 0; j < 4; j++) { float ww = w[j] * Outer.Wb[s]; _hw[idx[j]] += ww; _hr[idx[j]] += ww * Outer.R[s]; }
        }
        for (int i = 0; i < _hw.Length; i++)            // 每个格点一帧算一次：外层离竖轴多远（加权平均）、满几成（不到 HwFull 按比例）—— 查表时就不用每次做除法
        {
            float hw = _hw[i];
            _hr[i] = hw >= 1e-6f ? _hr[i] / hw : 0f;
            _hw[i] = hw >= 1e-6f ? MathF.Min(1f, hw * (1f / HwFull)) : 0f;
        }
    }

    /// 表里 (fa, fb) 处外层离竖轴多远（四个格点按双线性插，格点摊到的外层不到 HwFull 的按比例少算）；cov = 被外层盖着几成（0～1）；一点外层都没有 = -1
    float OuterAt(float fa, float fb, out float cov)
    {
        Span<int> idx = stackalloc int[4];
        Span<float> w = stackalloc float[4];
        Corners(fa, fb, idx, w);
        float sw = 0f, sr = 0f;
        for (int j = 0; j < 4; j++)
        {
            float c = w[j] * _hw[idx[j]];      // FillOuter 已经换成：_hw = 满几成、_hr = 离竖轴多远
            sw += c;
            sr += c * _hr[idx[j]];
        }
        cov = sw;
        return sw > 1e-6f ? sr / sw : -1f;
    }

    /// 盖着几成 → 算几成（CovLo 以下 0、CovHi 以上 1，中间平滑）
    static float CoverW(float cov)
    {
        float x = Math.Clamp((cov - CovLo) / (CovHi - CovLo), 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    /// 里层每个点：露到外层外面（+ 缝、扣掉站着本来就露的）多少（× 盖着几成 × 离上下沿多近），记到周围格点上（Splat，每格留最大的）；有露出来的 = true
    bool Deficit()
    {
        Array.Clear(_dn);
        if (_dnNear != null) Array.Clear(_dnNear);
        bool any = DeficitOf(Inner, Inner.Excess, _laid ? null : _nearPt);
        if (_shared != null && _first._live) any |= DeficitOf(_shared, _shEx, null);
        return any;
    }

    bool DeficitOf(Layer L, float[] excess, bool[] near)
    {
        bool any = false;
        for (int s = 0; s < L.N; s++)
        {
            if (!L.Ok[s]) continue;
            float m = OuterAt(L.Fa[s], L.Fb[s], out float cov);
            float f = CoverW(cov) * L.Wb[s];
            if (m < 0f || f <= 0f) continue;
            float need = (_laid ? (L.R[s] + Gap + LayMore - m) * f : (L.R[s] + Gap - m) * f - excess[s]) - NeedEps;
            bool by = near != null && near[s];
            if (by) need -= NearSlack;
            if (need <= 0f) continue;
            Splat(by ? _dnNear : _dn, L.Fa[s], L.Fb[s], need);
            any = true;
        }
        return any;
    }

    /// 胶囊顶布：外层每个点沿「轴心 → 它」这条线要离胶囊的轴 ColR 那么远，差多少就要让多少（最多 CapMost）
    bool Caps()
    {
        if (_cols == null) return false;
        Array.Clear(_capNeed);
        bool any = false;
        foreach (SimCol col in _cols)
        {
            if (col == null || !col.Live || col.Box) continue;
            Vector3 a = Vector3.Transform(col.ANow - _pp, _pinv), ab = Vector3.Transform(col.AbNow, _pinv);
            for (int s = 0; s < Outer.N; s++)
            {
                if (!Outer.Ok[s] || _slabPt != null && _slabPt[s]) continue;
                float r = ColR[s];
                Vector3 u = Outer.Hz[s] / Outer.R[s], o = Outer.P[s] - Outer.Hz[s] - a;
                float t = SimRig.ExitAlong(o, u, ab, r), k = Vector3.Dot(o + u * t, ab);
                if (t <= 0f || k < 0f || k > col.DenNow) t = MathF.Max(SimRig.ExitAlong(o, u, Vector3.Zero, r), SimRig.ExitAlong(o - ab, u, Vector3.Zero, r));
                float need = MathF.Min(t - Outer.R[s] - NeedEps, CapMost);
                if (need <= _capNeed[s]) continue;
                _capNeed[s] = need;
                any = true;
            }
        }
        return any;
    }

    // ───────────────────────── 整块抬起来 ─────────────────────────

    const int SlabIters = 5;            // 找平移 + 转动来回几遍
    const float SlabIdle = 0.1f;       // 没陷着的点往原来的地方拉的分量（别为了抬前沿把别处翘飞）
    const float SlabStay = 0.05f;       // 总的平移 / 转动往 0 拉的分量（占点数的几成）
    const float SlabArm = 0.08f;        // 转一弧度算挪这么多米
    const float SlabNear = 15f, SlabFar = 40f;          // 胳膊离静止方向多少度以内按静止时那么近、多少度以外按胶囊全粗
    const float SlabMax = 0.14f, SlabTurn = 1.2f;       // 最多挪几米、转几弧度

    /// 换装那一刻：每块有哪些外层点（挂在这块上过半的）
    void Slabs()
    {
        _slab = null; _slabOf = null; _slabPt = null;
        if (Free == null || _cols == null) return;
        var list = new List<Slab>();
        _slabOf = new int[Chains.Length];
        Array.Fill(_slabOf, -1);
        _slabPt = new bool[Outer.N];
        foreach (int[] ks in Free)
        {
            if (ks == null || ks.Length == 0 || Array.Exists(ks, k => k < 0 || k >= Chains.Length || Chains[k].N != 2 || Chains[k].Parent != null || _far[k] != null)) continue;
            var on = new List<int>(); var w = new List<float>();
            for (int s = 0; s < Outer.N; s++)
            {
                float m = 0f;
                for (int e = s * 4; e < s * 4 + 4 && Outer.BC[e] >= 0; e++) if (Outer.BN[e] >= 0 && Array.IndexOf(ks, Outer.BC[e]) >= 0) m += Outer.BW[e];
                if (m < 0.5f) continue;
                _slabPt[s] = true;
                on.Add(s); w.Add(m);
            }
            foreach (int k in ks) { _slabOf[k] = list.Count; Chains[k].RootFree = true; Chains[k].ShowPhys = false; }
            SimBone at = Chains[ks[0]].Anchor;
            Vector3 mid = Vector3.Zero;
            foreach (int s in on) mid += _restAt[s];
            list.Add(new Slab { K = ks, S = on.ToArray(), W = w.ToArray(), Of = Chains[ks[0]], Rest = _colDir == null ? null : Array.ConvertAll(_colDir, v => Vector3.Transform(v, Quaternion.Inverse(at.R))), C = on.Count == 0 ? Vector3.Zero : Vector3.Transform(mid / on.Count - at.P, Quaternion.Inverse(at.R)) });
        }
        if (list.Count == 0) { _slabOf = null; _slabPt = null; return; }
        _slab = list.ToArray();
        _folOf = new int[Chains.Length];
        Array.Fill(_folOf, -1);
        for (int i = 0; Follow != null && i < Follow.Length; i++)
        {
            float[] f = Follow[i];
            int k = f is { Length: 3 } ? (int)f[0] : -1;
            if (k < 0 || k >= Chains.Length || (int)f[1] < 0 || (int)f[1] >= _slab.Length || Chains[k].Parent != null || _far[k] != null || _slabOf[k] >= 0 || Array.IndexOf(_show, Chains[k]) < 0) continue;
            _folOf[k] = i;
            Chains[k].RootFree = true;
        }
    }

    /// 每次重新量时最先做：每块要怎么抬 → 链根跟着它的那些链先按要抬的摆好，后面再量它们自己还陷不陷在胳膊里
    void SlabFirst()
    {
        foreach (Slab g in _slab)
        {
            g.T1 = g.V1 = Vector3.Zero;
            foreach (int s in g.S) Place(Outer, s, Outer.Direct ? SkinDirect(Outer, s) : Skin(Outer, s));
            FitSlab(g);
        }
        for (int k = 0; k < Chains.Length; k++)
        {
            Vector3 d = Shift(k, true);
            if (d == Vector3.Zero) continue;
            Pose(Chains[k], Chains[k].ShowTot, false, d);
            if (_needLm[k]) Local(k);
        }
    }

    /// 第 k 条链的链根跟着它那块挪多少（世界）：want = 这一帧量出来要的，否则 = 平滑后画出来的；不跟 = 0
    Vector3 Shift(int k, bool want)
    {
        if (_slab == null || _folOf[k] < 0) return Vector3.Zero;
        float[] f = Follow[_folOf[k]];
        Slab g = _slab[(int)f[1]];
        Vector3 t = want ? g.T1 : g.T, v = want ? g.V1 : g.V;
        if (t == Vector3.Zero && v == Vector3.Zero) return Vector3.Zero;
        Vector3 arm = Vector3.Transform(Chains[k].X[0] - g.A.P, Quaternion.Inverse(g.A.R)) - g.C;
        float a = v.Length();
        Vector3 to = a < 1e-6f ? arm : Vector3.Transform(arm, Quaternion.CreateFromAxisAngle(v / a, a));
        return Vector3.Transform((t + to - arm) * f[2], g.A.R);
    }

    /// 离这根胶囊的轴有 r 那么远还差多少：p 沿 u 走到出口（0 = 已经够远）
    float CapExit(SimCol col, Vector3 p, Vector3 u, float r)
    {
        {
            Vector3 a = Vector3.Transform(col.ANow - _pp, _pinv), ab = Vector3.Transform(col.AbNow, _pinv), o = p - a;
            float t0 = Math.Clamp(Vector3.Dot(o, ab) / MathF.Max(1e-8f, col.DenNow), 0f, 1f);
            if ((o - ab * t0).LengthSquared() >= r * r) return 0f;       // 这一点就不在里面
            float t = SimRig.ExitAlong(o, u, ab, r), k = Vector3.Dot(o + u * t, ab);
            if (t <= 0f || k < 0f || k > col.DenNow) t = MathF.Max(SimRig.ExitAlong(o, u, Vector3.Zero, r), SimRig.ExitAlong(o - ab, u, Vector3.Zero, r));
            return MathF.Max(0f, t);
        }
    }

    /// 这一块该让哪根胶囊顶（离它中心最近的那根 = 同侧的胳膊）、朝哪顶（胯局部）；胳膊没活着 = null
    /// full = 胳膊离开静止方向几成（0 = 就在静止那样，每点按静止时离得多近；1 = 抬开了，都按胶囊全粗）
    SimCol SlabArmOf(Slab g, Vector3 c, out Vector3 u, out float full)
    {
        SimCol best = null;
        float near = float.MaxValue;
        int at = -1;
        for (int i = 0; i < _cols.Length; i++)
        {
            SimCol col = _cols[i];
            if (col == null || !col.Live || col.Box) continue;
            float d = (Vector3.Transform(col.ANow - _pp, _pinv) - c).LengthSquared();
            if (d < near) { near = d; best = col; at = i; }
        }
        u = Vector3.Zero;
        full = 1f;
        if (best == null) return null;
        Vector3 out0 = M.Dir(g.C - _chestUp * BendUp, _chestUp), e = M.Dir(Vector3.Transform(best.AbNow, Quaternion.Inverse(g.A.R)), Vector3.Zero);
        u = Vector3.Transform(M.Dir(out0 - e * Vector3.Dot(out0, e), out0), Quaternion.Normalize(_pinv * g.A.R));
        if (g.Rest != null) full = Smooth(SlabNear, SlabFar, M.Angle(e, g.Rest[at]));
        return best;
    }

    /// 一块：找一个平移 + 转动，把陷在胶囊里的点都抬到外面，别的点尽量不动（每遍：各点还差多少 → 6 个数的最小二乘 → 挪过去再量）
    void FitSlab(Slab g)
    {
        int n = g.S.Length;
        if (n < 3) return;
        Vector3 c = Vector3.Transform(g.A.P + Vector3.Transform(g.C, g.A.R) - _pp, _pinv);
        SimCol by = SlabArmOf(g, c, out Vector3 u, out float away);
        if (by == null) return;
        float thick = by.Radius + Gap;
        Vector3 t = Vector3.Zero;
        Quaternion q = Quaternion.Identity;
        Span<double> A = stackalloc double[42];
        for (int it = 0; it < SlabIters; it++)
        {
            A.Clear();
            bool more = false;
            for (int j = 0; j < n; j++)
            {
                int s = g.S[j];
                Vector3 arm = Vector3.Transform(Outer.P[s] - c, q), full = c + t + arm, p = Vector3.Lerp(Outer.P[s], full, g.W[j]);
                float need = CapExit(by, p, u, ColR[s] + (thick - ColR[s]) * away), w = need > 0f ? 1f : SlabIdle;
                more |= need > 0.001f;
                AddRow(A, arm, need > 0f ? u * (need / g.W[j]) : Outer.P[s] - full, w);
            }
            if (!more) break;
            double keep = SlabStay * n, turn = keep * SlabArm * SlabArm, now = 2f * MathF.Atan2(MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z), q.W);
            Vector3 v0 = now < 1e-6 ? Vector3.Zero : Vector3.Normalize(new Vector3(q.X, q.Y, q.Z)) * (float)now;
            for (int i = 0; i < 6; i++) A[i * 7 + i] += i < 3 ? keep : turn;
            A[6] -= keep * t.X; A[13] -= keep * t.Y; A[20] -= keep * t.Z;
            A[27] -= turn * v0.X; A[34] -= turn * v0.Y; A[41] -= turn * v0.Z;
            if (!Solve6(A, out Vector3 dt, out Vector3 dv)) break;
            t += dt;
            float a = dv.Length();
            if (a > 1e-6f) q = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(dv / a, a) * q);
        }
        float tl = t.Length(), half = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z), ang = 2f * MathF.Atan2(half, MathF.Abs(q.W));
        if (tl > SlabMax) t *= SlabMax / tl;
        Quaternion back = Quaternion.Inverse(g.A.R) * _prot;
        g.T1 = Vector3.Transform(t, back);
        g.V1 = half < 1e-7f ? Vector3.Zero : Vector3.Transform(new Vector3(q.X, q.Y, q.Z) * ((q.W < 0f ? -1f : 1f) * MathF.Min(ang, SlabTurn) / half), back);
    }

    /// 最小二乘的一行：这一点（离中心 arm）想挪 d，分量 w（挪动 = 平移 + 转动 × arm）
    static void AddRow(Span<double> A, Vector3 a, Vector3 d, float w)
    {
        // J = [I | −[a]×]：挪动 = t + v × a
        Span<double> J = stackalloc double[18];
        J[0] = 1; J[7] = 1; J[14] = 1;
        J[4] = a.Z; J[5] = -a.Y; J[9] = -a.Z; J[11] = a.X; J[15] = a.Y; J[16] = -a.X;
        Span<double> b = stackalloc double[3] { d.X, d.Y, d.Z };
        for (int r = 0; r < 3; r++)
            for (int i = 0; i < 6; i++)
            {
                double x = J[r * 6 + i] * w;
                if (x == 0) continue;
                for (int j = 0; j < 6; j++) A[i * 7 + j] += x * J[r * 6 + j];
                A[i * 7 + 6] += x * b[r];
            }
    }

    /// 解 6 个数（对称正定，带主元的消元）；解不出来 = false
    static bool Solve6(Span<double> A, out Vector3 t, out Vector3 v)
    {
        t = v = Vector3.Zero;
        for (int i = 0; i < 6; i++)
        {
            int p = i;
            for (int r = i + 1; r < 6; r++) if (Math.Abs(A[r * 7 + i]) > Math.Abs(A[p * 7 + i])) p = r;
            if (Math.Abs(A[p * 7 + i]) < 1e-12) return false;
            if (p != i) for (int k = i; k < 7; k++) (A[i * 7 + k], A[p * 7 + k]) = (A[p * 7 + k], A[i * 7 + k]);
            for (int r = 0; r < 6; r++)
            {
                if (r == i) continue;
                double f = A[r * 7 + i] / A[i * 7 + i];
                if (f != 0) for (int k = i; k < 7; k++) A[r * 7 + k] -= f * A[i * 7 + k];
            }
        }
        t = new Vector3((float)(A[6] / A[0]), (float)(A[13] / A[8]), (float)(A[20] / A[16]));
        v = new Vector3((float)(A[27] / A[24]), (float)(A[34] / A[32]), (float)(A[41] / A[40]));
        return true;
    }

    /// 一块的平滑：要的比现在多 = 让出去（kIn），少 = 收回来（kOut）；量存在胸口局部，人转身 / 弯腰跟着走
    static void EaseSlab(Slab g, float kIn, float kOut)
    {
        bool grow = g.T1.LengthSquared() + g.V1.LengthSquared() * SlabArm * SlabArm >= g.T.LengthSquared() + g.V.LengthSquared() * SlabArm * SlabArm;
        float k = grow ? kIn : kOut;
        g.T += (g.T1 - g.T) * k;
        g.V += (g.V1 - g.V) * k;
        if (g.T.LengthSquared() + g.V.LengthSquared() * SlabArm * SlabArm < 1e-9f) g.T = g.V = Vector3.Zero;
    }

    /// 第 k 条链在能挪的块里：显示 = 物理那份再整块挪 / 转；不在 = false
    bool PoseSlab(int k)
    {
        if (_slabOf == null || _slabOf[k] < 0) return false;
        Slab g = _slab[_slabOf[k]];
        SimChain c = Chains[k];
        Array.Clear(c.ShowOff);
        Pose(c, c.ShowOff, true);
        if (g.T == Vector3.Zero && g.V == Vector3.Zero) return true;
        float a = g.V.Length();
        Quaternion q = a < 1e-6f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Transform(g.V / a, g.A.R), a);
        Vector3 mid = g.A.P + Vector3.Transform(g.C, g.A.R), to = mid + Vector3.Transform(g.T, g.A.R);
        for (int i = 0; i < c.N; i++)
        {
            c.ShowX[i] = to + Vector3.Transform(c.ShowX[i] - mid, q);
            c.ShowR[i] = Quaternion.Normalize(q * c.ShowR[i]);
        }
        c.Shown = true;
        return true;
    }

    const float CapMost = 0.12f;        // 胶囊最多把一个点顶出去多少（米）

    /// 一个点要让的量记到格点上：离它 1 格以内（方位 / 高都算）满、再往外到 Spread 格减到 0（点跨过格子边界时格点上的量连续变，不整格换）
    void Splat(float[] dn, float fa, float fb, float need)
    {
        int bLo = Math.Max(0, (int)MathF.Floor(fb - Spread) + 1), bHi = Math.Min(_nh, (int)MathF.Ceiling(fb + Spread) - 1);
        int aLo = (int)MathF.Floor(fa - Spread) + 1, n = Math.Min(8, (int)MathF.Ceiling(fa + Spread) - aLo);
        Span<float> wa = stackalloc float[8];           // 这几列（方位）各占几成 × need，先算好
        Span<int> ia = stackalloc int[8];
        for (int j = 0; j < n; j++)
        {
            int a = aLo + j;
            wa[j] = need * MathF.Min(1f, Spread - MathF.Abs(fa - a));
            ia[j] = a < 0 ? a + _na : a >= _na ? a - _na : a;          // 方位绕一圈接上（Spread < 一圈的一半，加减一次就够）
        }
        for (int b = bLo; b <= bHi; b++)
        {
            float vb = need * MathF.Min(1f, Spread - MathF.Abs(fb - b));
            int row = b * _na;
            for (int j = 0; j < n; j++)
            {
                float v = MathF.Min(vb, wa[j]);
                if (v > dn[row + ia[j]]) dn[row + ia[j]] = v;
            }
        }
    }

    /// 外层每个点：周围四个格点的「要让」按双线性插（连续，不取最大）× 离上下沿多近 = 它要往外让多少（沿它自己的水平径向），量按它挂的骨分给能动的节点（每节留最大的那一份）；有要让的 = true
    bool Shove()
    {
        foreach (Vector3[] p in _push) Array.Clear(p);
        bool any = false;
        Span<int> idx = stackalloc int[4];
        Span<float> w = stackalloc float[4];
        for (int s = 0; s < Outer.N; s++)
        {
            if (!Outer.Ok[s]) continue;
            Corners(Outer.Fa[s], Outer.Fb[s], idx, w);
            float need = (w[0] * _dn[idx[0]] + w[1] * _dn[idx[1]] + w[2] * _dn[idx[2]] + w[3] * _dn[idx[3]]) * Outer.Wb[s] - NeedEps;
            if (_cols != null && _capNeed[s] > need) need = _capNeed[s];
            float close = _dnNear == null ? 0f : (w[0] * _dnNear[idx[0]] + w[1] * _dnNear[idx[1]] + w[2] * _dnNear[idx[2]] + w[3] * _dnNear[idx[3]]) * Outer.Wb[s] - NeedEps;
            if (need <= 0f && close <= 0f) continue;
            if (_gate < 1f) { need *= _gate; close *= _gate; }
            float lain = Chains[Outer.Home[s]].Back;          // 趴着、铺在背上的长发不按「身体中线往外」让：袖子摊在身体两边半米远，会把它从背上掀起来
            if (lain > 0f && !_laid) { need *= 1f - lain; close *= 1f - lain; }
            Vector3 u = Vector3.Transform(Outer.Hz[s] / Outer.R[s], _prot);       // 这个点往外的方向（单位长）
            if (_pvK != null && _pvK[s] >= 0) PivotPoint(s, need, u);
            if (_shGain[s] <= 0f || _slabPt != null && _slabPt[s]) continue;
            float mag = need * _shGain[s];
            for (int j = s * ShMax, end = j + _shCnt[s]; j < end; j++)
            {
                float m = mag * _shA[j];
                if (close > 0f) m = MathF.Max(m, close * _shGain[s] * _shRaw[j]);
                if (m <= 1e-7f) continue;
                int k = _shK[j], n = _shN[j];
                if (_slabOf != null && _slabOf[k] >= 0) continue;
                _push[k][n] += u * (m * m * m);       // 方向按各份量的平方加权（两份差不多大、轮流当最大时方向不一帧翻过去）
                if (m > _pmax[k][n]) _pmax[k][n] = m;
                _contrib.Add((k, n, u, m));
            }
            any = true;
        }
        foreach (var (k, i, _, _) in _contrib)          // 大小 = 最大那一份（只过收到过的节；收完把 _pmax 清零 = 收过了）
        {
            float pm = _pmax[k][i];
            if (pm <= 0f) continue;
            float l = _push[k][i].Length();
            _push[k][i] = l > 1e-12f ? _push[k][i] * (pm / l) : Vector3.Zero;
            _pmax[k][i] = 0f;
        }
        foreach (var (k, i, u, m) in _contrib)          // 再补够：每一份沿它自己的方向让得不够它要的，差多少补多少（连续；平均方向那一下打的折补回来）
        {
            float lack = m - Vector3.Dot(_push[k][i], u);
            if (lack > 0f) _push[k][i] += u * lack;
        }
        _contrib.Clear();
        return any;
    }

    readonly List<(int K, int N, Vector3 U, float M)> _contrib = new(256);     // 这一帧每节收到的每一份：方向（单位长）/ 大小（Shove 补够用）

    /// 外层一个点挂的骨 → 能动的节点各占几成：挂在第 n 节上、沿这一节往下 t 处 = 第 n 节 (1 − t) + 第 n + 1 节 t；链根 / 挂点不动。
    /// 按换装那一刻的静止形状算一次存起来（点是钉在骨上的，静止时的比例就够用；每帧不再现算投影）
    void ShareRest(Vector3[][] rx)
    {
        _shK = new int[Outer.N * ShMax]; _shN = new int[Outer.N * ShMax]; _shA = new float[Outer.N * ShMax];
        _shCnt = new int[Outer.N]; _shGain = new float[Outer.N];
        _shRaw = Near == null ? null : new float[Outer.N * ShMax];
        for (int s = 0; s < Outer.N; s++)
        {
            _share.Clear();
            Vector3 v = Outer.Rest[s];
            for (int e = s * 4; e < s * 4 + 4 && Outer.BC[e] >= 0; e++)
            {
                int k = Outer.BC[e], n = Outer.BN[e];
                if (n < 0) continue;
                float w = Outer.BW[e], t = 0f;
                if (n + 1 < Chains[k].N)
                {
                    Vector3 seg = rx[k][n + 1] - rx[k][n];
                    t = Math.Clamp(Vector3.Dot(v - rx[k][n], seg) / MathF.Max(1e-8f, seg.LengthSquared()), 0f, 1f);
                    if (t > 0f) ShareAdd(k, n + 1, w * t);
                }
                if (n > 0 && t < 1f) ShareAdd(k, n, w * (1f - t));
            }
            float sum = 0f;
            int cnt = Math.Min(ShMax, _share.Count);
            for (int j = 0; j < cnt; j++)
            {
                _shK[s * ShMax + j] = _share[j].K; _shN[s * ShMax + j] = _share[j].N; _shA[s * ShMax + j] = _share[j].A;
                sum += _share[j].A * _share[j].A;
            }
            _shCnt[s] = cnt;
            for (int j = 0; _shRaw != null && j < cnt; j++) _shRaw[s * ShMax + j] = _share[j].A * (NearBy != null && _share[j].K < NearBy.Length ? NearBy[_share[j].K] : 1f);
            _shGain[s] = sum < 1e-6f ? 0f : MathF.Min(1f / sum, Gain);      // 0 = 几乎全挂在链根 / 挂点上，让不动
            for (int j = 0; RootSoft > 0f && j < cnt; j++) _shA[s * ShMax + j] *= Smooth(0f, RootSoft, (rx[_share[j].K][_share[j].N] - rx[_share[j].K][0]).Length());     // 放大几倍先按没收的算，收了就是真的少让
        }
    }

    const int ShMax = 8;                // 一个外层点最多分给几节（4 根骨 × 相邻两节）
    int[] _shK, _shN, _shCnt;           // ShareRest 算好的：第 s 个点的第 j 份（s × ShMax + j）给哪条链哪一节
    float[] _shA, _shGain;              // 各占几成、这个点分的时候放大几倍

    /// 同一个节点出现两次（挂在相邻两节上）就合成一份
    void ShareAdd(int k, int n, float a)
    {
        for (int j = 0; j < _share.Count; j++)
            if (_share[j].K == k && _share[j].N == n) { _share[j] = (k, n, _share[j].A + a); return; }
        _share.Add((k, n, a));
    }

    const float PivEps = 0.01f;         // 转不到这么多度 = 不转

    /// 换装那一刻：能转的链往外转的轴（挂点局部 = 挂点头 → 链根那条线 × 往外侧；往外侧 = 另一条能转的链链根 → 这条链根的水平方向，只有一条时 = 胯 → 链根的水平方向）；
    /// 外层每点主要挂在哪条能转的链上、按「挂了几成 + 节点分不到几成」折好的系数（ShareRest 之后调）
    void PivotInit(Vector3[][] rx, Vector3 pelP)
    {
        _pvK = null;
        if (Pivot == null || Pivot.Length == 0) return;
        _pvWant = new float[Chains.Length];
        _pvLev = new Vector3[Chains.Length];
        foreach (int k in Pivot)
        {
            SimChain c = Chains[k];
            c.PivAxisLocal = Vector3.Zero;
            if (c.Parent != null || c.Anchor == null) continue;
            Vector3 side = rx[k][0] - pelP;
            foreach (int j in Pivot) if (j != k && Chains[j].Parent == null) { side = rx[k][0] - rx[j][0]; break; }
            side.Y = 0f;            // 换装那一刻站着：世界的上 = Y
            Vector3 ax = Vector3.Cross(rx[k][0] - c.Anchor.P, side);
            if (side.LengthSquared() < 1e-8f || ax.LengthSquared() < 1e-10f) continue;
            c.PivAxisLocal = Vector3.Transform(Vector3.Normalize(ax), Quaternion.Inverse(c.Anchor.R));
        }
        PivotPoints(rx);
    }

    /// 外层每点：主要挂在哪条能转的链（含它的挂点）上；系数 = 挂在挪不动处几成的渐变 × 挂了几成的渐变 ÷ 挂了几成（挂一半就得转两倍才挪到位）
    void PivotPoints(Vector3[][] rx)
    {
        _pvK = new int[Outer.N];
        _pvF = new float[Outer.N];
        bool any = false;
        for (int s = 0; s < Outer.N; s++)
        {
            _pvK[s] = -1;
            float best = 0f;
            foreach (int k in Pivot)
            {
                if (Chains[k].PivAxisLocal == Vector3.Zero) continue;
                float w = 0f;
                for (int e = s * 4; e < s * 4 + 4 && Outer.BC[e] >= 0; e++) if (Outer.BC[e] == k) w += Outer.BW[e];
                if (w > best) { best = w; _pvK[s] = k; }
            }
            float rem = 0f;             // 挪节点挪不动的几成：挂在挂点上的 + 挂在链根那根骨上、离链根近的那段（第 0 节的 (1 − t)）
            for (int e = s * 4; e < s * 4 + 4 && Outer.BC[e] >= 0; e++)
            {
                if (_pvK[s] < 0 || Outer.BC[e] != _pvK[s]) continue;
                if (Outer.BN[e] < 0) { rem += Outer.BW[e]; continue; }
                if (Outer.BN[e] != 0) continue;
                Vector3[] x = rx[_pvK[s]];
                Vector3 seg = x[1] - x[0];
                float t = Math.Clamp(Vector3.Dot(Outer.Rest[s] - x[0], seg) / MathF.Max(1e-8f, seg.LengthSquared()), 0f, 1f);
                rem += Outer.BW[e] * (1f - t);
            }
            // 网格采样点稀，离链根最近的那几个点也在第 0 节中段：真正让不开的那截（第 0 节靠根 / 挂点）没采到点 —— 它们要让的量就当整截要让的，
            // 只要这点有一定比例挂在挂不动的地方（PivRemLo～PivRemHi 渐变）就按全量算转角；转一弧度这点挪 best × 杠杆
            _pvF[s] = _pvK[s] < 0 || best <= 1e-6f ? 0f : Smooth(PivRemLo, PivRemHi, rem / best) * Smooth(PivWLo, PivWHi, best) / MathF.Max(best, PivWLo);
            if (_pvF[s] <= 1e-4f) _pvK[s] = -1;
            any |= _pvK[s] >= 0;
        }
        if (!any) _pvK = null;
    }

    float[] _pvF;                       // 外层每点：要的角度 = 要让的量 × 它 ÷ 转一弧度挪多少

    /// 每帧（物理那份摆好后）：要转的角度清零、算每条能转的链「挂点每转一弧度链根往哪挪多少」
    void PivotPre()
    {
        if (_pvK == null) return;
        foreach (int k in Pivot)
        {
            SimChain c = Chains[k];
            _pvWant[k] = 0f;
            _pvLev[k] = c.PivAxisLocal == Vector3.Zero || c.Anchor == null ? Vector3.Zero
                : Vector3.Cross(Vector3.Transform(c.PivAxisLocal, c.Anchor.R), c.X[0] - c.Anchor.P);
        }
    }

    /// 外层一点要往外让 need（沿 u）：它那条链的挂点要转多少弧度才挪得到（节点分不到的那几成），记最大的
    void PivotPoint(int s, float need, Vector3 u)
    {
        int k = _pvK[s];
        float lev = Vector3.Dot(_pvLev[k], u);
        if (lev <= 0f) return;
        float th = need * _pvF[s] * Smooth(0f, PivLev, lev) / MathF.Max(lev, PivLev);
        if (th > _pvWant[k]) _pvWant[k] = th;
    }

    /// 转的角度：要的多了按 PivRise 秒追上、少了按 PivFall 秒收回；不超过「上限 × 门」（大腿放下来门关上，跟着合上；跑冲刺门不开 = 一直 0）
    void PivotEase(float dt)
    {
        foreach (int j in Pivot)
        {
            SimChain c = Chains[j];
            float cap = PivotMax * _pvGate, want = MathF.Min(cap, _pvWant[j] * PivGain * M.Deg);
            float tau = want >= c.PivAngle ? PivRise : PivFall;
            c.PivAngle = MathF.Min(cap, c.PivAngle + (want - c.PivAngle) * MathF.Min(1f, dt / tau));
        }
    }

    /// lo 以下 0、hi 以上 1，中间平滑
    static float Smooth(float lo, float hi, float v)
    {
        float x = Math.Clamp((v - lo) / (hi - lo), 0f, 1f);
        return x * x * (3f - 2f * x);
    }
}

/// 新物理用的几个数学小工具（System.Numerics 的四元数乘法和 Unity 一样：先转右边的再转左边的）
static class M
{
    internal const float Rad = MathF.PI / 180f, Deg = 180f / MathF.PI;

    internal static Quaternion AngleAxis(float deg, Vector3 axis) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), deg * Rad);

    /// 两个单位向量的夹角（度）
    internal static float Angle(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f)) * Deg;

    /// 把 a 转到 b 的最短旋转（都是单位向量）
    internal static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.999999f) return Quaternion.Identity;
        if (d < -0.999999f)
        {
            Vector3 ax = Vector3.Cross(Vector3.UnitX, a);
            if (ax.LengthSquared() < 1e-6f) ax = Vector3.Cross(Vector3.UnitY, a);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ax), MathF.PI);
        }
        Vector3 c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    /// 方向：太短就用 fallback
    internal static Vector3 Dir(Vector3 v, Vector3 fallback)
    {
        float m = v.Length();
        return m > 1e-6f ? v / m : fallback;
    }

    /// 从 from 挪到 to，最多挪 maxd
    internal static Vector3 CapMove(Vector3 from, Vector3 to, float maxd)
    {
        Vector3 d = to - from;
        float m = d.Length();
        return m > maxd ? from + d * (maxd / m) : to;
    }

    /// 线段 a→b 上离 q 最近的点
    internal static Vector3 OnSegment(Vector3 q, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        return a + ab * Math.Clamp(Vector3.Dot(q - a, ab) / MathF.Max(1e-8f, ab.LengthSquared()), 0f, 1f);
    }

    /// 同上，b − a 和 max(1e-8, |b − a|²) 已经算好（SimCol.Seg）
    internal static Vector3 OnSegment(Vector3 q, Vector3 a, Vector3 ab, float den) => a + ab * Math.Clamp(Vector3.Dot(q - a, ab) / den, 0f, 1f);

    internal static bool Bad(Vector3 v) => !float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z);

    internal static bool Bad(Quaternion q) => !float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W);
}
