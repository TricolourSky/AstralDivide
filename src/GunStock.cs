using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Commerce;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Trade;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace AstralDivide;

/// 专属武器整枪的库存，全服共用：每种枪每次补货前一共只卖几把（数据里的 sell.limit），在哪位商人那里买都算在一起。
/// 几家货架上的同一把枪指着同一份 Upd，一家卖掉一把、几家一起少；扣数和「卖光了不给买」是 SPT 自己做的。
/// ⚠️ SPT 补货只是把货架照原样抄一份（TraderAssortHelper.ResetExpiredTrader）：卖掉的不会回来，抄完几家也不再是同一份 → 都在这里接回去、补满。
[Injectable(InjectionType.Singleton)]
public class GunStock(TradersTable traders) : IOnUpdate
{
    /// 一种枪：每轮几把 + 几家货架共用的那份数字 + 这一轮谁买了几把（只给购买页面的横幅用）
    sealed record Stock(int Limit, Upd Upd)
    {
        public readonly ConcurrentDictionary<MongoId, int> Bought = [];
    }

    /// 枪的编号 → 库存 / 货架条目的编号 → 库存
    static readonly Dictionary<MongoId, Stock> Guns = [], Offers = [];

    /// 卖枪的商人，照摆上货架的先后（第一家是 SORA）
    static readonly List<MongoId> Sellers = [];

    int? last;

    /// 一家摆上一把整枪：第一家定下库存，后面几家用同一份
    internal static void Share(MongoId trader, Item root, int limit)
    {
        if (!Guns.TryGetValue(root.Template, out var stock))
        {
            Guns[root.Template] = stock = new Stock(limit, root.Upd ?? new Upd());
            stock.Upd.UnlimitedCount = false;
            stock.Upd.StackObjectsCount = limit;
        }
        root.Upd = stock.Upd;
        Offers[root.Id] = stock;
        if (!Sellers.Contains(trader)) Sellers.Add(trader);
    }

    /// 这条货架还剩几把；不是专属整枪给 null
    internal static double? Left(MongoId offer) => Offers.TryGetValue(offer, out var stock) ? stock.Upd.StackObjectsCount ?? 0 : null;

    /// 有人买到了，记在他名下
    internal static void Took(MongoId offer, MongoId who, int count)
    {
        if (Offers.TryGetValue(offer, out var stock)) stock.Bought.AddOrUpdate(who, count, (_, had) => had + count);
    }

    /// 给某个玩家看的那份货架上补两个数：这一轮已经买了几把、最多能买到几把（买了的 + 还剩的），购买页面那条红色横幅靠它们亮。
    /// ⚠️ 只写在 SPT 抄给客户端的这一份上。写进真货架的话 SPT 会另外按人记一份账：重开服务端库存满了、那份账还在，有货也不给买
    internal static void Label(TraderAssort shelf, MongoId trader, MongoId who)
    {
        if (!Sellers.Contains(trader)) return;
        foreach (var item in shelf.Items)
        {
            if (!Offers.TryGetValue(item.Id, out var stock) || item.Upd is not { } upd || ReferenceEquals(upd, stock.Upd)) continue;
            var had = stock.Bought.GetValueOrDefault(who);
            upd.BuyRestrictionCurrent = had;
            upd.BuyRestrictionMax = had + (int)(stock.Upd.StackObjectsCount ?? 0);
        }
    }

    /// 每几秒看一次：把几家的货架接回同一份库存，第一家补过货了就全部补满。别家的补货时间跟着第一家走，不然「每次补货」对不上
    public Task<bool> OnUpdateAsync(long _, CancellationToken __)
    {
        if (Sellers.Count == 0 || !traders.TryGetValue(Sellers[0], out var first) || first?.Base is not { } lead) return Task.FromResult(true);
        var next = lead.NextResupply;
        foreach (var id in Sellers)
        {
            if (!traders.TryGetValue(id, out var seller) || seller?.Assort?.Items is not { } items) continue;
            foreach (var item in items) if (Offers.TryGetValue(item.Id, out var stock)) item.Upd = stock.Upd;
            seller.Base.NextResupply = next;
        }
        if (last != null && last != next) foreach (var stock in Guns.Values) { stock.Upd.StackObjectsCount = stock.Limit; stock.Bought.Clear(); }
        last = next;
        return Task.FromResult(true);
    }
}

/// 买之前先看库存够不够，不够整单退回。
/// ⚠️ SPT 是放一把扣一把：只剩 1 把却买 3 把的话，先放进仓库 1 把，第 2 把才报错，最后一分钱不收。
/// 真会碰到：客户端 20 秒内不重新要同一位商人的货架，在 Abyss 那里买完马上切回 SORA，看到的还是旧数字；联机时两个人一起买也会。
static class BuyGuard
{
    /// 挂在 SPT 的买东西函数前后、发货架的函数后面；挂不上只报一句，货架照常卖
    internal static void Hook(ISptLogger<GunShelf> log)
    {
        try
        {
            var harmony = new Harmony("com.tricoloursky.astraldivide.server.stock");
            harmony.Patch(Find(typeof(TradeHelper), nameof(TradeHelper.BuyItem)), prefix: new HarmonyMethod(typeof(BuyGuard), nameof(Prefix)), postfix: new HarmonyMethod(typeof(BuyGuard), nameof(Postfix)));
            harmony.Patch(Find(typeof(TraderAssortHelper), nameof(TraderAssortHelper.GetAssort)), postfix: new HarmonyMethod(typeof(BuyGuard), nameof(Shown)));
        }
        catch (Exception e) { log.Error($"[AstralDivide] 专属武器的库存检查没挂全，库存不够时一次买几把会少收钱、购买页面少一条横幅：{e.Message}"); }
    }

    /// 按名字找 SPT 的函数，没有就抛
    static MethodInfo Find(Type type, string name) => AccessTools.Method(type, name) ?? throw new MissingMethodException($"{type.Name}.{name} 不在了");

    /// 不够就写一条错误、不让 SPT 往下走。⚠️ 参数名必须和 BuyItem 的一样（Harmony 按名字对）
    static bool Prefix(ProcessBuyTradeRequestData buyRequestData, ItemEventRouterResponse output)
    {
        if (GunStock.Left(buyRequestData.ItemId) is not { } left || (buyRequestData.Count ?? 1) <= left) return true;
        var text = left > 0
            ? $"库存不够了，这一轮只剩 {left} 把。刷新一下货架再买。 / Only {left} left this restock. Refresh the shelf and try again."
            : "这把枪这一轮卖完了，等下次补货。 / Sold out until the next restock.";
        (output.Warnings ??= []).Add(new Warning { Index = 0, ErrorMessage = text, Code = BackendErrorCodes.OfferOutOfStock });
        return false;
    }

    /// 买成了（没有报错）就记在这个人名下
    static void Postfix(ProcessBuyTradeRequestData buyRequestData, MongoId sessionId, ItemEventRouterResponse output)
    {
        if (output.Warnings is not { Count: > 0 }) GunStock.Took(buyRequestData.ItemId, sessionId, buyRequestData.Count ?? 1);
    }

    /// 货架发给玩家之前补上横幅要的两个数
    static void Shown(MongoId sessionId, MongoId traderId, TraderAssort __result)
    {
        if (__result?.Items != null) GunStock.Label(__result, traderId, sessionId);
    }
}
