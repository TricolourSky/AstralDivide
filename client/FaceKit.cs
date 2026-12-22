using System;
using System.Collections.Generic;

namespace AstralDivide.Client;

/// 二阶弹簧（照 4.1.6 的 FaceSpring）：数值跟着目标走。f 越低越慢；阻尼 1 = 刚好不冲过头，<1 = 轻微冲过再回稳。
/// Aim 换目标时可以顺便换速度，但保留当前位置和速度，所以中途换挡不会跳；Seek 只换目标。战局表情（RaidMix）每一路一个。
sealed class FaceSpring
{
    readonly float f, z;
    float k1, k2, target, v;

    public float Y { get; private set; }

    public FaceSpring(float f, float z)
    {
        this.f = f;
        this.z = z;
        Aim(0f, 1f);
    }

    public void Seek(float target) => this.target = target;

    public void Aim(float target, float speed)
    {
        this.target = target;
        float w = 2f * MathF.PI * f * speed;
        k1 = 2f * z / w;
        k2 = 1f / (w * w);
    }

    /// 往前走一小步。k2 的下限是半隐式欧拉的稳定条件（步长再大也不会炸）
    public void Step(float dt)
    {
        float k = MathF.Max(k2, MathF.Max(dt * dt / 2f + dt * k1 / 2f, dt * k1));
        Y += dt * v;
        v += dt * (target - Y - k1 * v) / k;
    }
}

/// 眨眼的间隔和曲线（照 4.1.6 的 FaceBlink）：随机隔 2.5～6 秒眨一次。
/// 菜单里的随机眨眼用 MmdBlink 自己那条匀速开合的；战局表情用这里带缓动的 Curve。
static class FaceBlink
{
    public const float GapMin = 2.5f, GapMax = 6f;

    /// 随机数在插件这边取，不绕游戏
    static System.Random rng = System.Random.Shared;

    /// 下一次眨眼排在几秒之后
    public static float NextGap() => Between(GapMin, GapMax);

    /// a～b 之间随机取一个数
    public static float Between(float a, float b) => a + (b - a) * rng.NextSingle();

    /// 0~1：闭眼 u² 加速合上 → 停一下 → 睁眼 (1-v)² 减速睁开；u = 这次眨眼开始后过了几秒。slow = 濒死眨得更慢更重
    public static float Curve(float u, bool slow = false)
    {
        float close = slow ? 0.12f : 0.08f, hold = slow ? 0.06f : 0.04f, open = slow ? 0.32f : 0.16f;
        if (u < 0f || u >= close + hold + open) return 0f;
        if (u < close) return (u / close) * (u / close);
        if (u < close + hold) return 1f;
        float v = 1f - (u - close - hold) / open;
        return v * v;
    }
}

/// 战局表情的算数（照 4.1.6 的 RaidFace 第 5 版，数值一个没动，按 OTs-14 的受损立绘调的）：每帧算出每一路表情键该是多少（Values），写键在 RaidFace。
/// 「少女前线中破风」：轻微 = 眯一只眼 + 嘴一抿；重度 = 一只眼快闭上 + 张嘴急喘；濒死 = 一只眼闭紧 + 另一只半闭 + 小圆嘴喘；中弹一缩 0.2~0.3 秒回来；死亡慢慢闭眼、嘴闭上。
/// 有少前 2 表情数据的头：平时（活着、0 级）= 少前 2 待机那张原样（和菜单一样，眨眼也是少前 2 的）；1 级起 / 死了它约 0.7 秒淡掉、换成伤情脸。
/// ⚠️ 这个文件不碰 Unity / 游戏，可以和 GF2Face.cs 一起单独拿出来测。
sealed class RaidMix
{
    internal static readonly string[] Shapes = { "ウィンク２", "ｷﾘｯ", "口横縮げ", "口角下げ", "あ", "あ２", "瞳小右", "ウィンク２右", "お" };
    internal const int Wink = 0, WinkR = 7, Lid = 9, Channels = 10;   // ウィンク２ / ウィンク２右 / 眨眼键（第 10 路只算，由 MmdBlink 去写）；再往后是少前 2 脸多出来的键
    static readonly float[][] Levels =
    {
        //    ウィンク２ ｷﾘｯ 口横縮げ 口角下げ  あ   あ２ 瞳小右 ウィンク２右 お 眨眼
        new[] {   0f,  0f,   0f,    0f,   0f,  0f,   0f,   0f,     0f,   0f },   // 0 健康
        new[] {  25f, 20f,  20f,    0f,   0f,  0f,   0f,   0f,     0f,   0f },   // 1 轻微：眯一只眼、嘴一抿
        new[] {  60f, 30f,   0f,   30f,   0f,  0f,   0f,   0f,     0f,   0f },   // 2 重度：一只眼痛得快闭上（嘴由喘气管）
        new[] {  90f, 35f,   0f,   40f,   0f,  0f,  15f,  50f,     0f,   0f },   // 3 濒死：一只眼闭紧、另一只半闭、嘴角下（嘴由喘气管）
    };
    static readonly float[] Dead =  {   0f,  0f,   0f,    0f,   0f,  0f,   0f,   0f,     0f, 100f };   // 慢慢闭眼，嘴闭上
    static readonly float[] Wince = { 100f, 60f,   0f,   30f,   0f, 40f,   0f,   0f,     0f,  35f };   // 中弹那一下
    // 喘气（只有第 2、3 级）：哪个嘴型、底、幅度、Hz —— 重度 あ 28±12 急喘，濒死 お 40±10 小圆嘴喘；换级时两种嘴型交叉淡入淡出
    internal static readonly int[] BreathCh = { 4, 8 };
    static readonly int[] BreathLevel = { 2, 3 };
    static readonly float[] BreathBase = { 28f, 40f }, BreathAmp = { 12f, 10f }, BreathHz = { 0.6f, 0.5f };
    static readonly float[] Up = { 0.15f, 0.45f, 0.70f };       // 掉血比例到这就进下一级
    const float Margin = 0.05f, SubStep = 1f / 240f;
    const float FaceHz = 0.8f, BreathFadeHz = 0.5f, IdleBreathHz = 0.5f;   // 换级 ≈0.7 秒；喘气幅度淡入淡出
    const float WinceHz = 2.5f, WinceDamp = 0.9f;               // 中弹：绷紧时快一倍，回状态正常速度
    const float HitFull = 40f;                                  // 掉 40 以上缩满，以下按比例（至少一半）
    const float Settled = 0.05f, WinceBusy = 0.2f;              // 受伤份量落回这以下、没在缩，少前 2 才准开始眨眼；缩到这以上不眨眼

    public readonly string[] Keys;                              // 每一路的表情键名：Shapes 9 个、眨眼键、少前 2 脸多出来的
    public readonly float[] Values;                             // 这一帧每一路的值
    readonly FaceSpring[] face = new FaceSpring[Channels];
    readonly FaceSpring[] breath = new FaceSpring[BreathLevel.Length];
    readonly FaceSpring wince = new(WinceHz, WinceDamp);
    readonly FaceSpring hurt = new(FaceHz, 1f);                 // 受伤份量：0 = 平时那张，1 = 伤情脸；和伤情脸同速，正好交叉淡过去
    readonly GF2Face gf2;                                       // 少前 2 平时那张；没有表情数据的头 = null（平时 = MMD 原脸，和以前一样）
    readonly int[] gf2At;                                       // 少前 2 的第几个键 → 第几路
    readonly float[] floor, rest;                               // 平时闭着眼的脸：伤情脸那几路不低于 floor；多出来的那几路受伤后停在 rest
    bool closedEyes;                                            // 平时闭着眼：不眨眼、眨眼键一直 0
    int level;
    float phase, lastBlink;
    float hitStrength, hitUntil = -10f;                         // 中弹力度、绷到什么时候（游戏时间）
    float blinkAt, blinkStart = -10f;
    bool blinkSlow;

    /// lidKey：眨眼键名；gf2：少前 2 平时那张（没有 = null）
    internal RaidMix(string lidKey, GF2Face gf2, float now)
    {
        var keys = new List<string>(Shapes) { lidKey };
        gf2At = gf2 == null ? Array.Empty<int>() : new int[gf2.Morphs.Length];
        for (int i = 0; i < gf2At.Length; i++)
        {
            int c = keys.IndexOf(gf2.Morphs[i]);
            if (c < 0) { c = keys.Count; keys.Add(gf2.Morphs[i]); }
            gf2At[i] = c;
        }
        Keys = keys.ToArray();
        Values = new float[Keys.Length];
        floor = new float[Keys.Length];
        rest = new float[Keys.Length];
        for (int c = 0; c < Channels; c++) face[c] = new FaceSpring(FaceHz, 1f);
        for (int i = 0; i < breath.Length; i++) breath[i] = new FaceSpring(BreathFadeHz, 1f);
        this.gf2 = gf2;
        blinkAt = now + FaceBlink.NextGap();
    }

    /// 有没有少前 2 平时那张
    internal bool HasBase => gf2 != null;

    /// 平时闭着眼的脸：不再眨眼；伤情脸那几路按住不低于它，多出来的那几路受伤后停在它。返回每个键落在第几路（眨眼键 / 不在这里 = -1）
    internal int[] CloseEyes(string[] keys, float[] values)
    {
        closedEyes = true;
        var at = new int[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            int c = Array.IndexOf(Keys, keys[i]);
            at[i] = c == Lid ? -1 : c;
            float v = Math.Clamp(values[i], 0f, 100f);
            if (c >= 0 && c < Lid) floor[c] = v;
            else if (c > Lid) rest[c] = v;
        }
        return at;
    }

    /// 伤势 0~1 → 等级：进下一级要到 Up[i]；已经在这一级，要掉回 Up[i] - Margin 以下才退回去（不来回闪）
    internal static int LevelFor(float severity, int current)
    {
        int level = 0;
        for (int i = 0; i < Up.Length; i++)
            if (severity >= Up[i] - (current > i ? Margin : 0f)) level = i + 1;
        return level;
    }

    /// 中弹（RaidFace 照游戏的痛哼规则筛过）：力度 = 伤害 / 40，至少 0.5、最多 1；绷 0.08 + 0.12×力度 秒。同一帧几处受伤取最大、窗口往后延
    internal void Hit(float damage, float now)
    {
        float s = Math.Clamp(damage / HitFull, 0.5f, 1f);
        hitStrength = now < hitUntil ? MathF.Max(hitStrength, s) : s;
        hitUntil = MathF.Max(hitUntil, now + 0.08f + 0.12f * s);
    }

    /// 往前走 dt 秒、算好 Values。level 0～3；平时 = 有少前 2 那张、活着、0 级
    internal void Step(int level, bool dead, float now, float dt)
    {
        this.level = level;
        bool calm = gf2 != null && !dead && level == 0;
        Aim(dead, now);
        float hz = dead ? IdleBreathHz : BreathHzFor(level);
        for (float left = dt; left > 1e-6f; left -= SubStep)
        {
            float h = MathF.Min(SubStep, left);
            foreach (FaceSpring s in face) s.Step(h);
            foreach (FaceSpring s in breath) s.Step(h);
            wince.Step(h);
            hurt.Step(h);
            phase = (phase + 2f * MathF.PI * hz * h) % (2f * MathF.PI);
        }
        StepBase(calm, dead, dt);
        Compose(dead, now, calm);
    }

    /// 各路弹簧的目标：伤情脸跟等级（死了 = Dead）；受伤份量 1 级起 / 死了 = 1；喘气幅度只开当前等级那一路；中弹窗口里绷紧（快一倍），过了窗口回来
    void Aim(bool dead, float now)
    {
        float[] target = dead ? Dead : Levels[level];
        for (int c = 0; c < Channels; c++) face[c].Seek(target[c]);
        for (int i = 0; i < breath.Length; i++) breath[i].Seek(!dead && BreathLevel[i] == level ? 1f : 0f);
        hurt.Seek(dead || level > 0 ? 1f : 0f);
        float w = !dead && now < hitUntil ? hitStrength : 0f;
        wince.Aim(w, w > wince.Y ? 2f : 1f);
    }

    /// 少前 2 那张走一步：平时、受伤份量落回去了、没在缩才准它开始眨眼（两套眨眼不重叠）；死了又完全淡掉就不再算
    void StepBase(bool calm, bool dead, float dt)
    {
        if (gf2 == null || (dead && hurt.Y >= 0.999f)) return;
        gf2.AllowBlink = calm && hurt.Y < Settled && wince.Y < WinceBusy;
        gf2.Tick(dt);
    }

    /// 合成：伤情脸 + 喘气 + 少前 2 那张 ×（1 − 受伤份量）→ 按中弹程度往「中弹脸」混 → 眨眼（平时归少前 2；中弹绷着、死了、平时闭着眼都不眨）
    /// → 闭着眼的脸按住眼睛 → ウィンク２ / ウィンク２右 都不超过 100 − 眨眼键（同一只眼的单眼闭和双眼闭叠起来眼皮会穿插）
    void Compose(bool dead, float now, bool calm)
    {
        float w = Math.Clamp(wince.Y, 0f, 1f), keep = 1f - Math.Clamp(hurt.Y, 0f, 1f);
        for (int c = 0; c < Values.Length; c++) Values[c] = c < Channels ? face[c].Y : (1f - keep) * rest[c];
        float wave = MathF.Sin(phase);
        for (int i = 0; i < breath.Length; i++) Values[BreathCh[i]] += breath[i].Y * (BreathBase[i] + BreathAmp[i] * wave);
        for (int i = 0; i < gf2At.Length; i++) Values[gf2At[i]] += keep * gf2.Weights[i];
        for (int c = 0; c < Values.Length; c++) Values[c] = (1f - w) * Values[c] + w * (c < Channels ? Wince[c] : 0f);
        float blink = Blink(now, dead, calm);
        if (dead || w > WinceBusy || closedEyes) blink = 0f;
        lastBlink = blink;
        if (closedEyes) Values[Lid] = 0f;
        Values[Lid] += (100f - Values[Lid]) * blink;
        for (int c = 0; c < Lid; c++) Values[c] = MathF.Max(Values[c], floor[c]);
        Values[Wink] = MathF.Min(Values[Wink], 100f - Values[Lid]);
        Values[WinkR] = MathF.Min(Values[WinkR], 100f - Values[Lid]);
    }

    static float BreathHzFor(int level)
    {
        for (int i = 0; i < BreathLevel.Length; i++)
            if (BreathLevel[i] == level) return BreathHz[i];
        return IdleBreathHz;
    }

    /// 0~1。到点开始一次（死了不开新的；平时让给少前 2，下次至少排在 2.5 秒后）；濒死眨得慢而沉、间隔更长（越专注眨得越少）
    float Blink(float now, bool dead, bool calm)
    {
        if (calm)
        {
            if (blinkAt < now + FaceBlink.GapMin) blinkAt = now + FaceBlink.NextGap();
        }
        else if (!dead && now >= blinkAt)
        {
            blinkStart = now;
            blinkSlow = level == 3;
            blinkAt = now + (blinkSlow ? FaceBlink.Between(4f, 8f) : FaceBlink.NextGap());
        }
        return FaceBlink.Curve(now - blinkStart, blinkSlow);
    }

    /// 现在的状态（调试看）：等级、受伤份量、中弹、这边的眨眼、少前 2 那张在放什么
    internal string State => $"level {level}, hurt {hurt.Y:0.00}, wince {wince.Y:0.00}, blink {lastBlink:0.00}" + (gf2 != null ? $"; gf2 {gf2.State}" : "");
}
