using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Utils;

namespace AstralDivide;

/// SPT 侧对自定义商人的两项登记（刷新时间、保险归还率）。base.json 里写了没用；不登记的话 SPT 用到时打 Warning、退回它自己的默认值。
[Injectable]
public class TraderRules(
    TraderConfig traderConfig,
    InsuranceConfig insuranceConfig,
    TimeUtil time)
{
    const double ReturnChancePercent = 95;

    public void Apply(TraderBase trader)
    {
        SetRefreshInterval(trader.Id);
        SetInsuranceReturnChance(trader.Id);
    }

    /// 货架多久补一次货：SPT 开服时和每次补完货，都在这里的 min～max 秒里随机定下一次（SORA 1～2 小时）。
    /// 不登记的话 SPT 第一次用到时打一行 Warning、自己补一条默认的（trader.json 的 updateTimeDefault，固定 3600 秒），开服后马上补一次货。
    void SetRefreshInterval(MongoId traderId) =>
        traderConfig.UpdateTime.Add(new UpdateTime
        {
            Name = "SORA",
            TraderId = traderId,
            Seconds = new MinMax<int>(time.GetHoursAsSeconds(1), time.GetHoursAsSeconds(2))
        });

    /// 保险归还率：原生 insurance.json 只有 Prapor 和 Therapist 两条；不登记的话 SPT 5.0 返程结算时打一行 Warning、
    /// 按 75% 算（InsuranceController 里是 TryGetValue），所以 SORA 的 95% 要在这里登记。
    void SetInsuranceReturnChance(MongoId traderId) =>
        insuranceConfig.ReturnChancePercent[traderId] = ReturnChancePercent;
}
