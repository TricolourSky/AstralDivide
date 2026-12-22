using System;
using System.Reflection;

namespace AstralDivide.Client;

/// FIKA（联机模组）装没装都要能跑：不引用它的 DLL，运行时按名字找；没装 / 名字变了 = 当单机跑，什么都不改。
/// 只问它一件事：这边是不是无头主机（专门开房、没有画面）—— 是的话衣服的渲染、摆骨、物理、表情都不用做，自定义兵种照做（AI 在主机上算）。
static class FikaLink
{
    static Func<bool> headless;
    static bool told;

    /// 插件加载时调一次（Plugin 上写了软依赖，装了的话 FIKA 一定先加载）
    internal static void Init()
    {
        try
        {
            Assembly fika = Array.Find(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == "Fika.Core");
            if (fika == null)
            {
                Plugin.L.LogInfo("AstralDivide: FIKA is not installed, running single-player.");
                return;
            }
            MethodInfo get = fika.GetType("Fika.Core.Main.Utils.FikaBackendUtils")?.GetProperty("IsHeadless", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            if (get != null) headless = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), get);
            else Plugin.L.LogWarning("AstralDivide: this FIKA version has no FikaBackendUtils.IsHeadless; a headless host will also run outfit visuals.");
            Plugin.L.LogInfo($"AstralDivide: FIKA {fika.GetName().Version} found, co-op support is on.");
        }
        catch (Exception e) { Plugin.L.LogWarning("AstralDivide: could not look FIKA up, running as single-player: " + e.GetBaseException().Message); }
    }

    /// 这边是无头主机。⚠️ 无头插件比我们晚加载，所以每次现问，别在插件加载时记下来
    internal static bool Headless
    {
        get
        {
            if (headless == null) return false;
            try
            {
                if (!headless()) return false;
                if (!told) Plugin.L.LogInfo("AstralDivide: FIKA headless host, outfit visuals are off (custom bots stay on).");
                told = true;
                return true;
            }
            catch (Exception e)
            {
                headless = null;
                Plugin.L.LogWarning("AstralDivide: asking FIKA for headless mode failed, outfit visuals stay on: " + e.GetBaseException().Message);
                return false;
            }
        }
    }
}
