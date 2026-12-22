using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;

namespace AstralDivide;

/// LL1 货架像 Fence 一样随机（照 4.1 版 BinaryDimensionStore\src\RandomShelf.cs）：每次 SORA 到点补货（NextResupply 变了）就把 1 级商品全部扔掉重抽。
/// 货源直接用 Fence 启动时建好的全物品池，但只要整枪预设，且只从价格高的那一半（好枪）里抽；耐久 95%~100%。
/// 2~4 级商品是 assort.json 里写死的，不动。
[Injectable(InjectionType.Singleton)]
public class RandomShelf(ISptLogger<RandomShelf> log, TradersTable traders, ItemHelper itemHelper, RandomUtil random, ICloner cloner) : IOnUpdate
{
    const int ShelfSize = 6;
    static readonly MongoId SoraId = new("90726f6a656374536f726132");
    long lastResupply = -1;

    public Task<bool> OnUpdateAsync(long _, CancellationToken __)
    {
        if (!traders.TryGetValue(SoraId, out var sora) || !traders.TryGetValue(Traders.FENCE, out var fence)) return Task.FromResult(false);
        var resupply = sora.Base?.NextResupply ?? 0;
        if (resupply == lastResupply) return Task.FromResult(true);
        lastResupply = resupply;

        try { Restock(sora, fence); }
        catch (Exception e) { log.Error($"[AstralDivide] LL1 货架重抽失败，这轮货架可能是空的：{e}"); }
        return Task.FromResult(true);
    }

    void Restock(Trader sora, Trader fence)
    {
        var assort = sora.Assort;
        if (assort?.Items == null || assort.BarterScheme == null || assort.LoyalLevelItems == null) return;
        var fenceAssort = fence.Assort;
        if (fenceAssort?.Items == null || fenceAssort.BarterScheme == null) return;

        var oldRoots = assort.LoyalLevelItems.Where(kv => kv.Value == 1).Select(kv => kv.Key).ToList();
        var doomed = oldRoots.SelectMany(r => assort.Items.GetItemWithChildren(r)).ToHashSet();
        assort.Items.RemoveAll(doomed.Contains);
        foreach (var root in oldRoots) { assort.BarterScheme.Remove(root); assort.LoyalLevelItems.Remove(root); }

        // ⚠️ 只要有价的整枪预设：缺价的进了池会在排序时抛异常，整轮货架空着到下次补货
        var pool = fenceAssort.Items
            .Where(i => i.SlotId == "hideout" && i.Upd?.SptPresetId != null
                && itemHelper.IsOfBaseclass(i.Template, BaseClasses.WEAPON)
                && Price(fenceAssort, i.Id) != null)
            .OrderByDescending(i => Price(fenceAssort, i.Id))
            .ToList();
        pool = pool.Take(pool.Count / 2).ToList();

        for (var n = 0; n < ShelfSize && pool.Count > 0; n++)
        {
            var pick = random.GetArrayValue(pool);
            pool.Remove(pick);
            var source = cloner.Clone(fenceAssort.Items.GetItemWithChildren(pick.Id));
            var items = source?.ReplaceIDs().ToList();
            if (items == null || items.Count == 0) continue;
            items.RemapRootItemId();
            var root = items[0];
            var max = itemHelper.GetItem(pick.Template).Value?.Properties?.MaxDurability ?? 100;
            var upd = root.Upd ??= new Upd();
            upd.Repairable = new UpdRepairable { Durability = Math.Round(random.GetDouble(max * 0.95, max)), MaxDurability = max };
            upd.StackObjectsCount = 1;
            upd.UnlimitedCount = false;
            assort.Items.AddRange(items);
            assort.BarterScheme[root.Id] = cloner.Clone(fenceAssort.BarterScheme[pick.Id]) ?? new();
            assort.LoyalLevelItems[root.Id] = 1;
        }
        sora.Base.RefreshTraderRagfairOffers = true;
    }

    /// Fence 池里这件的卢布价；没有价的返回 null
    static double? Price(TraderAssort fenceAssort, MongoId id) =>
        fenceAssort.BarterScheme!.TryGetValue(id, out var schemes) && schemes is { Count: > 0 } && schemes[0] is { Count: > 0 }
            ? schemes[0][0].Count
            : null;
}
