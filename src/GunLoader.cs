using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Utils.Cloners;
using Path = System.IO.Path;

namespace AstralDivide;

/// 少前 2 专属武器：db/CustomWeapons 里一把枪一个文件（枪 + 它自带的弹匣 / 消音器 / 前握把 + 整枪预设），都照一件原版物品复制、只改写在文件里的几项。
/// 挂点能装什么也照原版抄，再加上我们自己的配件；模型包由 SPT 照 bundles.json 自己加载。
/// ⚠️ 必须排在读存档之前：存档里有这把枪、物品表里却没有的话，SPT 会把它收走。所以排在商人登记前面（SPT 自己也只许在读档前加物品）。
[Injectable(typePriority: OnLoadOrder.TraderRegistration - 10)]
public class GunLoader(ISptLogger<GunLoader> log, TemplateTable templates, GlobalTable globals, CustomItemService items, ItemConfig config, ICloner cloner, ModHelper mod) : IOnLoad
{
    const string Folder = "db/CustomWeapons";

    /// 写了 sell 的整枪，等商人登记完由 GunShelf 上架
    internal static readonly List<GunFile> Selling = [];

    /// 登记过的枪和配件的编号，FenceGuard 照它从 Fence 的货池里剔
    internal static readonly HashSet<MongoId> Ids = [];

    /// 一个文件坏了只跳过那把枪，Error 点名，别的照常
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var root = mod.GetAbsolutePathToModFolder(assembly);
        if (!Directory.Exists(Path.Combine(root, Folder))) return Task.CompletedTask;
        foreach (var path in Directory.GetFiles(Path.Combine(root, Folder), "*.json").Order())
        {
            var relative = $"{Folder}/{Path.GetFileName(path)}";
            try { Load(DbFile.Read<GunFile>(mod, root, relative), assembly); }
            catch (Exception e) { log.Error($"[AstralDivide] {relative} 这把枪没登记全：{e.Message}"); }
        }
        return Task.CompletedTask;
    }

    /// 先登记所有物品，再放整枪预设（发枪、检视、武器架都照预设来）
    void Load(GunFile file, Assembly assembly)
    {
        foreach (var entry in file.Items) Add(entry, assembly);
        if (file.Preset is not { } preset) return;
        globals.ItemPresets[preset.Id] = preset;
        if (file.Sell != null) Selling.Add(file);
    }

    /// 一件物品：照原版复制，换掉文件里写的属性和挂点；不进跳蚤、不进随机掉落（专属）
    void Add(GunItem entry, Assembly assembly)
    {
        if (!templates.Items.TryGetValue(entry.Source, out var source)) throw new InvalidDataException($"原版物品 {entry.Source} 不在（{entry.Name}）");
        if (entry.Slots is { } slots) entry.Props.Slots = slots.Select(s => MakeSlot(entry.Id, s)).ToList();
        if (source.Properties?.Chambers is { } chambers) entry.Props.Chambers = chambers.Select(c => Own(entry.Id, c)).ToList();
        var made = items.CreateItemFromClone(new NewItemFromCloneDetails
        {
            NewId = entry.Id, NewItemName = entry.Name, ItemTplToClone = entry.Source, ParentId = source.Parent, OverrideProperties = entry.Props,
            HandbookParentId = entry.Handbook, HandbookPriceRoubles = entry.Price, AddToFleaPriceDb = false, Locales = entry.Locales,
        }, assembly);
        if (made.Success != true) throw new InvalidDataException(string.Join("；", made.Errors ?? []));
        Ids.Add(entry.Id);
        config.RewardItemBlacklist.Add(entry.Id);      // Scav 箱子、每日任务、邪教徒祭坛的随机奖励都看这一张
        foreach (var m in globals.Configuration.Mastering.Where(m => m.Templates.Contains(entry.Source))) m.Templates = m.Templates.Append(entry.Id).ToList();      // 熟练度和原版那把算一起
    }

    /// 挂点：照原版那件的同名挂点抄一份能装的清单，加上我们自己的配件；写了 only 的不要原版那些（装上去会穿模）
    Slot MakeSlot(MongoId owner, GunSlot want)
    {
        var source = templates.Items.TryGetValue(want.From[0], out var item) ? item.Properties?.Slots?.FirstOrDefault(s => s.Name == want.From[1]) : null;
        var slot = Own(owner, source ?? throw new InvalidDataException($"原版 {want.From[0]} 没有挂点 {want.From[1]}"));
        slot.Name = want.Name;
        var fits = slot.Properties.Filters.First().Filter;
        if (want.Only) fits.Clear();
        foreach (var id in want.Add) fits.Add(id);
        return slot;
    }

    /// 抄一个挂点给新物品：主人和编号换成自己的（编号按「物品 + 挂点名」算，重启不变）
    Slot Own(MongoId owner, Slot source)
    {
        var slot = cloner.Clone(source) ?? throw new InvalidDataException($"挂点 {source.Name} 复制不了");
        slot.Parent = owner;
        slot.Id = Derive($"{owner}/{source.Name}");
        return slot;
    }

    /// 一段文字 → 固定的编号（重启不变）
    internal static MongoId Derive(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..24];
}

/// 整枪上架：写了 sell 的枪照整枪预设摆到那几位商人的货架上（现在是 SORA 和 Abyss），整枪的库存全服共用（GunStock）。
/// 排在两位商人登记之后、SPT 给货架乘价格倍率和定补货时间（TraderCallbacks）之前。
[Injectable(typePriority: OnLoadOrder.TraderRegistration + 10)]
public class GunShelf(ISptLogger<GunShelf> log, TradersTable traders, ICloner cloner) : IOnLoad
{
    /// 一位商人摆不上只跳过那一家
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        foreach (var file in GunLoader.Selling)
        foreach (var id in file.Sell!.Traders)
        {
            try
            {
                Put(file.Preset!, file.Sell, id);
                foreach (var part in file.Sell.Parts) PutPart(part, file.Sell.Level, id);
            }
            catch (Exception e) { log.Error($"[AstralDivide] {file.Preset!.Name} 没摆上商人 {id} 的货架：{e.Message}"); }
        }
        if (GunLoader.Selling.Count > 0) BuyGuard.Hook(log);
        return Task.CompletedTask;
    }

    /// 摆一把整枪：编号按「商人 + 预设里的编号」算，重启不变
    void Put(Preset preset, GunSale sale, MongoId trader)
    {
        if (!traders.TryGetValue(trader, out var t) || t?.Assort is not { } assort) throw new InvalidDataException("商人不在表里");
        var ids = preset.Items.ToDictionary(i => i.Id.ToString(), i => GunLoader.Derive($"{trader}/{i.Id}"));
        foreach (var part in preset.Items)
        {
            var item = cloner.Clone(part) ?? throw new InvalidDataException("预设复制不了");
            item.Id = ids[part.Id.ToString()];
            if (part.ParentId is { } parent) item.ParentId = ids[parent].ToString();
            else
            {
                item.ParentId = item.SlotId = "hideout";
                GunStock.Share(trader, item, sale.Limit);
            }
            assort.Items.Add(item);
        }
        var root = ids[preset.Parent.ToString()];
        assort.BarterScheme[root] = [[new BarterScheme { Count = sale.Price, Template = Money.ROUBLES }]];
        assort.LoyalLevelItems[root] = sale.Level;
        ListForSale(t.Base, sale.Level, preset.Items[0].Template);
    }

    /// 单独卖的零件（只认自己弹匣的枪，弹匣得另外买得到）：不限库存，每人每轮限购几件
    void PutPart(GunPart part, int level, MongoId trader)
    {
        if (!traders.TryGetValue(trader, out var t) || t?.Assort is not { } assort) throw new InvalidDataException("商人不在表里");
        var item = new Item
        {
            Id = GunLoader.Derive($"{trader}/{part.Id}"), Template = part.Id, ParentId = "hideout", SlotId = "hideout",
            Upd = new Upd { UnlimitedCount = true, StackObjectsCount = 9999999, BuyRestrictionMax = part.Limit, BuyRestrictionCurrent = 0 },
        };
        assort.Items.Add(item);
        assort.BarterScheme[item.Id] = [[new BarterScheme { Count = part.Price, Template = Money.ROUBLES }]];
        assort.LoyalLevelItems[item.Id] = level;
    }

    /// 商人的「可售清单」（武器预设编辑器照它找谁卖这把枪）。⚠️ 有一档就得每档都有：客户端从你的好感等级往下逐档直接取，缺一档编辑器就空白
    static void ListForSale(TraderBase trader, int level, MongoId gun)
    {
        var rows = trader.ItemsSell ??= new Dictionary<string, ItemSellData>();
        for (var i = 1; i <= (trader.LoyaltyLevels?.Count ?? 0); i++)
            if (!rows.ContainsKey(i.ToString())) rows[i.ToString()] = new ItemSellData { Category = [], IdList = [] };
        if (rows.TryGetValue(level.ToString(), out var row)) row.IdList?.Add(gun);
    }
}

/// Fence 不卖专属武器：SPT 建他的货池时单件零件看黑名单、整枪预设不看，所以等它建完（TraderCallbacks）再剔，剔完重抽一遍货架。
/// 玩家自己卖给 Fence 的照常挂出来。
[Injectable(typePriority: OnLoadOrder.TraderCallbacks + 10)]
public class FenceGuard(ISptLogger<FenceGuard> log, TradersTable traders, FenceService fence) : IOnLoad
{
    /// 剔不掉只报一句，不挡开服
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { Clean(); }
        catch (Exception e) { log.Error($"[AstralDivide] Fence 的货池没剔干净，他可能会卖到专属武器：{e}"); }
        return Task.CompletedTask;
    }

    void Clean()
    {
        if (!traders.TryGetValue(Traders.FENCE, out var t) || t?.Assort is not { } pool) return;
        var roots = pool.Items.Where(i => i.SlotId == "hideout" && GunLoader.Ids.Contains(i.Template)).Select(i => i.Id).ToList();
        if (roots.Count == 0) return;
        var gone = roots.SelectMany(id => pool.Items.GetItemWithChildren(id)).Select(i => i.Id).ToHashSet();
        pool.Items.RemoveAll(i => gone.Contains(i.Id));
        foreach (var id in roots)
        {
            pool.BarterScheme?.Remove(id);
            pool.LoyalLevelItems?.Remove(id);
        }
        fence.GenerateFenceAssorts();
    }
}

/// db/CustomWeapons 的一个文件
public record GunFile
{
    [JsonPropertyName("items")] public List<GunItem> Items { get; init; } = [];
    [JsonPropertyName("preset")] public Preset? Preset { get; init; }
    [JsonPropertyName("sell")] public GunSale? Sell { get; init; }
}

/// 整枪卖给玩家：哪几位商人、要几级好感、多少卢布、全服每次补货前一共卖几把（limit，见 GunStock）
public record GunSale
{
    [JsonPropertyName("traders")] public List<MongoId> Traders { get; init; } = [];
    [JsonPropertyName("level")] public int Level { get; init; } = 1;
    [JsonPropertyName("price")] public double Price { get; init; }
    [JsonPropertyName("limit")] public int Limit { get; init; } = 1;
    [JsonPropertyName("parts")] public List<GunPart> Parts { get; init; } = [];
}

/// 跟着枪一起上架、单独卖的一件零件（和枪同一级），limit = 每人每轮限购几件
public record GunPart
{
    [JsonPropertyName("id")] public MongoId Id { get; init; }
    [JsonPropertyName("price")] public double Price { get; init; }
    [JsonPropertyName("limit")] public int Limit { get; init; } = 1;
}

/// 一件物品：照 clone 复制，props 里写了什么就换什么
public record GunItem
{
    [JsonPropertyName("id")] public MongoId Id { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("clone")] public MongoId Source { get; init; }
    [JsonPropertyName("handbook")] public string Handbook { get; init; } = "";
    [JsonPropertyName("price")] public double Price { get; init; }
    [JsonPropertyName("props")] public TemplateItemProperties Props { get; init; } = new();
    /// 不写 = 照原版，写了空的 = 一个挂点都不要
    [JsonPropertyName("slots")] public List<GunSlot>? Slots { get; init; }
    [JsonPropertyName("locales")] public Dictionary<string, LocaleDetails> Locales { get; init; } = new();
}

/// 一个挂点：from = [抄哪件原版物品, 它的哪个挂点]，add = 另外能装的，only = 只能装 add 里的
public record GunSlot
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("from")] public List<string> From { get; init; } = [];
    [JsonPropertyName("add")] public List<MongoId> Add { get; init; } = [];
    [JsonPropertyName("only")] public bool Only { get; init; }
}
