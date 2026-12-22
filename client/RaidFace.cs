using System;
using EFT;
using EFT.Ballistics;
using EFT.HealthSystem;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace AstralDivide.Client;

/// 战局表情（游戏这一头）：头上有表情键的都挂，BOT / 队友穿着也生效。伤势和中弹从游戏读，每一路该是多少由 RaidMix 算（表情组合、分级规则都在那），这里写到头上。
/// 伤势 = 总血量、头、胸口三者里掉得最多的比例；中弹 = 游戏的受伤事件，规则照游戏自己的痛哼（Player.OnAudioHealthApplyDamage）。
sealed class RaidFace
{
    const float Poll = 0.25f, PainkillerIgnore = 4f;            // 每 0.25 秒看一次伤势；吃了止痛药 4 点以下不缩

    readonly RaidMix mix;
    readonly FaceMorphs morphs;                                 // mix.Keys 每一路在头上的形态键（眨眼键那一路不在这写）
    Il2CppSystem.Action<EBodyPart, float, DamageInfo> onDamage; // 转成游戏那边的回调，一直存着（退订要用同一个）
    IHealthController bound;                                    // 订阅了谁的受伤事件
    nint boundId;
    int level;
    float nextPoll;

    /// 两只眼（ウィンク２ / ウィンク２右）和两个喘气嘴型（あ / お）必须都有，缺任何一个 = 这张脸撑不起这套表情，返回 null。
    /// lidKey = 眨眼键名；gf2 = 少前 2 平时那张（有表情数据的头才有）
    internal static RaidFace Create(Component head, string lidKey, GF2Face gf2, float now)
    {
        var mix = new RaidMix(lidKey, gf2, now);
        var morphs = new FaceMorphs(head, mix.Keys);
        if (!morphs.Has(RaidMix.Wink) || !morphs.Has(RaidMix.WinkR) || !morphs.Has(RaidMix.BreathCh[0]) || !morphs.Has(RaidMix.BreathCh[1])) return null;
        return new RaidFace(mix, morphs);
    }

    RaidFace(RaidMix mix, FaceMorphs morphs)
    {
        this.mix = mix;
        this.morphs = morphs;
    }

    /// 少前 2 平时那张归这里写（菜单那头交出来时就别把它写过的键归 0）
    internal bool HasBase => mix.HasBase;

    /// 平时闭着眼的脸：交给 RaidMix 按住；返回每个键归不归这里写（是这里的一路、头上也有）
    internal bool[] CloseEyes(string[] keys, float[] values)
    {
        int[] at = mix.CloseEyes(keys, values);
        var mine = new bool[keys.Length];
        for (int i = 0; i < keys.Length; i++) mine[i] = at[i] >= 0 && morphs.Has(at[i]);
        return mine;
    }

    /// 每帧由 MmdBlink 调（找到 Player 之后）：看伤势、算、写键。返回眨眼键该是多少（0~100）
    internal float Tick(IHealthController health, bool dead, float now, float dt)
    {
        Bind(health);
        if (!dead && now >= nextPoll)
        {
            nextPoll = now + Poll;
            level = RaidMix.LevelFor(Severity(health), level);
        }
        mix.Step(level, dead, now, dt);
        for (int c = 0; c < mix.Keys.Length; c++)
            if (c != RaidMix.Lid) morphs.Set(c, mix.Values[c]);
        return Math.Clamp(mix.Values[RaidMix.Lid], 0f, 100f);
    }

    /// 订阅这个人的受伤事件；换了人先退订旧的。订不上只报一次：伤情、眨眼照常，只是中弹那一下不缩
    void Bind(IHealthController health)
    {
        nint id = health.Pointer;
        if (id == boundId) return;
        Unbind();
        bound = health;
        boundId = id;
        try
        {
            onDamage ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<EBodyPart, float, DamageInfo>>(
                new Action<EBodyPart, float, DamageInfo>(OnDamage));
            health.add_ApplyDamageEvent(onDamage);
        }
        catch (Exception e)
        {
            Once.Error("AstralDivide: could not subscribe to damage events, faces will not wince when hit: " + e.GetBaseException().Message, "face bind");
        }
    }

    /// 脸从名单里摘掉（换头、身体销毁）时调：别让游戏那边一直挂着我们
    internal void Unbind()
    {
        if (bound != null && onDamage != null)
        {
            try { bound.remove_ApplyDamageEvent(onDamage); }
            catch (Exception e) { Once.Warn("AstralDivide: unsubscribing a face from damage events failed: " + e.GetBaseException().Message, "face unbind"); }
        }
        bound = null;
        boundId = 0;
    }

    /// 中弹：流血 / 脱水 / 中毒这类自身掉血不算（另外排掉 Undefined 和用药回血），吃了止痛药 4 点以下不算；力度和绷多久在 RaidMix.Hit。
    /// ⚠️ 这是游戏的事件，在这里抛异常会打断游戏自己的伤害流程 —— 整个包在 try 里
    void OnDamage(EBodyPart part, float damage, DamageInfo info)
    {
        try
        {
            EDamageType type = info.DamageType;
            if (damage <= 0f || type.IsSelfInflicted() || type == EDamageType.Undefined || type == EDamageType.Medicine) return;
            if (damage <= PainkillerIgnore && bound != null && bound.FindActiveEffect<IPainKiller>() != null) return;
            mix.Hit(damage, Time.time);
        }
        catch (Exception e) { Once.Error("AstralDivide: damage event handler error: " + e, "face damage"); }
    }

    /// 伤势 0~1：总血量、头、胸口三者里掉得最多的比例（头 / 胸口归零就死，所以单独算）
    static float Severity(IHealthController health)
    {
        float s = Lost(health, EBodyPart.Common);
        s = MathF.Max(s, Lost(health, EBodyPart.Head));
        return MathF.Max(s, Lost(health, EBodyPart.Chest));
    }

    static float Lost(IHealthController health, EBodyPart part)
    {
        ValueStruct v = health.GetBodyPartHealth(part);
        return v.Maximum > 0f ? Math.Clamp(1f - v.Current / v.Maximum, 0f, 1f) : 0f;
    }
}
