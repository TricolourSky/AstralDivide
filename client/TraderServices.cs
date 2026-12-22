using System;
using System.Collections.Generic;
using System.Linq;
using EFT;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using TypeTable = Il2CppSystem.Collections.Generic.Dictionary<EFT.MongoID, EFT.Profile.ETraderType>;

namespace AstralDivide.Client;

/// 让 SORA、Abyss 的「服务」页（卖衣服）点得开：原生服务页按「商人类型表」（Profile.TraderInfo.TraderIdToType）找服务，Ragman 这一类挂的是服装页，
/// 自定义商人不在表里 → 标签灰。这里只在服务页判断能不能点（CheckAvailableServices）和打开（Show）的那一下临时登记成 Ragman 一类，原生代码跑完立刻撤掉；
/// 服装页本身、买、穿全走原生 Ragman 那一套。
/// ⚠️ 别永久登记：VisitAPI 5.0 靠「不在这张表里」认自定义商人（访问按钮、定时任务自动接），永久登记会把 SORA 的访问弄坏。
static class TraderServices
{
    /// 我们临时登记的商人 id → 登记时的帧号
    static readonly Dictionary<string, int> added = new();
    static readonly HashSet<string> warned = new();

    public static void Apply(Harmony harmony)
    {
        Hook(harmony, nameof(ServicesScreen.CheckAvailableServices));
        Hook(harmony, nameof(ServicesScreen.Show));
    }

    static void Hook(Harmony harmony, string method)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(ServicesScreen), method),
                prefix: new HarmonyMethod(typeof(TraderServices), nameof(Prefix)),
                postfix: new HarmonyMethod(typeof(TraderServices), nameof(Postfix)));
            Plugin.L.LogInfo($"AstralDivide: hooked ServicesScreen.{method}.");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not hook ServicesScreen.{method}, the clothing tab of custom traders stays grey: {e.GetBaseException().Message}");
        }
    }

    /// 卖衣服、又不在类型表里的商人：临时登记成 Ragman 一类；__state 记下这次是我们加的，后缀撤掉
    static void Prefix(Trader trader, out bool __state)
    {
        __state = false;
        try
        {
            var table = Table();
            if (table == null) return;
            DropLeftovers(table);
            if (trader?.Settings == null || !trader.Settings.CustomizationSeller) return;
            MongoID id = trader.Id;
            if (table.ContainsKey(id)) return;
            table[id] = Profile.ETraderType.Ragman;
            added[id.ToString()] = Time.frameCount;
            __state = true;
        }
        catch (Exception e) { ErrorOnce(e); }
    }

    static void Postfix(Trader trader, bool __state)
    {
        if (!__state) return;
        try
        {
            MongoID id = trader.Id;
            Table()?.Remove(id);
            added.Remove(id.ToString());
        }
        catch (Exception e) { ErrorOnce(e); }
    }

    /// 原生那一下抛了异常、后缀没跑到的话，登记会留下来（VisitAPI 就会把 SORA 当成原生商人）：不是这一帧加的一律撤掉
    static void DropLeftovers(TypeTable table)
    {
        if (added.Count == 0) return;
        foreach (var (id, frame) in added.ToArray())
        {
            if (frame == Time.frameCount) continue;
            MongoID key = id;
            table.Remove(key);
            added.Remove(id);
        }
    }

    /// 原生把表声明成只读接口，底下是普通 Dictionary：按指针包一层就能改
    static TypeTable Table()
    {
        var ro = Profile.TraderInfo.TraderIdToType;
        return ro == null ? null : new TypeTable(((Il2CppObjectBase)(object)ro).Pointer);
    }

    static void ErrorOnce(Exception e)
    {
        if (warned.Add(e.GetType().Name)) Plugin.L.LogError($"AstralDivide: clothing tab of custom traders: {e}");
    }
}
