using System;
using System.Collections.Generic;
using EFT;
using HarmonyLib;
using PlayerIcons;
using UnityEngine;

namespace AstralDivide.Client;

/// 头像卡片的身体（离屏拍一张图就丢）：出生那一刻打标记，眨眼不给它们（会拍到半闭眼的卡片）；摆到镜头前那一刻把头发的物理算好（不然拍到的是粘在头上的原形）
static class IconBodies
{
    const float SettleSeconds = 2f;         // 拍照前一口气算多久（够头发垂好、晃停）
    static readonly HashSet<nint> bodies = new();

    /// 挂 PlayerIconCreatorModelView.CreateBody + PlayerIconCreator 摆模型那一步（插件加载时调一次）
    public static void Apply(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(PlayerIconCreatorModelView), nameof(PlayerIconCreatorModelView.CreateBody)),
                postfix: new HarmonyMethod(typeof(IconBodies), nameof(CreateBodyPostfix)));
            Plugin.L.LogInfo("AstralDivide: hooked PlayerIconCreatorModelView.CreateBody (head cards).");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("AstralDivide: could not hook PlayerIconCreatorModelView.CreateBody; heads on head cards may be caught mid-blink: " + e.GetBaseException().Message);
        }
        // ⚠️ 别挂 PoseModelByPivot：1.3.5 里是空方法、和 9921 个方法共用函数体，挂上启动就崩
        try
        {
            harmony.Patch(AccessTools.Method(typeof(EFT.PlayerIcons.PlayerIconCreator), "PoseModelByBounds"), postfix: new HarmonyMethod(typeof(IconBodies), nameof(PosePostfix)));
            Plugin.L.LogInfo("AstralDivide: hooked PlayerIconCreator.PoseModelByBounds (head-card hair settles before the photo).");
        }
        catch (Exception e) { Plugin.L.LogWarning("AstralDivide: could not hook PlayerIconCreator.PoseModelByBounds; hair on head cards may look stiff: " + e.GetBaseException().Message); }
    }

    /// 卡片模型摆到镜头前（马上要拍）：它底下的物理按这一刻的姿势算好、头发垂好
    static void PosePostfix(GameObject __0)
    {
        try
        {
            if (__0 == null) return;
            KeepProp.SolveUnder(__0.transform);     // 新路线的衣服先按这一刻的姿势摆好骨架
            SimLive.Settle(__0.transform, SettleSeconds);
        }
        catch (Exception e) { Once.Error("AstralDivide: settling hair on a head card failed: " + e.GetBaseException().Message, "icon settle"); }
    }

    /// 卡片的身体刚建好：记下来
    static void CreateBodyPostfix(PlayerIconCreatorModelView __instance)
    {
        try
        {
            var body = __instance._playerBody;
            if (body != null) bodies.Add(body.Pointer);
        }
        catch (Exception e) { Once.Error("AstralDivide: marking a head-card body failed: " + e.GetBaseException().Message, "icon"); }
    }

    /// 这个身体是头像卡片用的
    public static bool Is(PlayerBody body) => bodies.Contains(body.Pointer);

    /// 身体销毁了：从表里拿掉
    public static void Gone(PlayerBody body) => bodies.Remove(body.Pointer);
}
