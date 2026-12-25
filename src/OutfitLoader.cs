using System.Collections.Generic;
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
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using ItemRequirement = SPTarkov.Server.Core.Models.Eft.Common.Tables.ItemRequirement;

namespace AstralDivide;

/// 服装 / 头部注入（替掉 4.1.6 用的 WTT-CommonLib，照它 CustomClothingService / CustomHeadService 的写法）：往 customization 表（套装 + 部件 / 头）、
/// 商人的 suits（SORA 卖）、文案三处塞数据；头和语音另外进「所有档案默认拥有」（customisationStorage，1.3 的换头菜单读它，选声音也在那页）和建角色可选（character）。
/// 配置照 4.1.6 原样：db/CustomClothing/clothing.json、db/CustomHeads/heads.json，语音是 db/CustomVoices/voices.json；模型包、语音包由 SPT 开服时按模组目录里的 bundles.json 自己加载。
/// 光有这些数据还穿不上：少前 2 的模型带 MMD 物理骨，要客户端插件补骨头、挂骨（client\BoneGraft.cs）。
[Injectable]
public class OutfitLoader(
    ISptLogger<OutfitLoader> log,
    TemplateTable templates,
    TradersTable traders,
    LocaleTable locales,
    ModHelper mod)
{
    const string UpperSuite = "5cd944ca1388ce03a44dc2a4", LowerSuite = "5cd944d01388ce000a659df9";
    const string BodyPart = "5cc0868e14c02e000c6bea68", HandsPart = "5cc086a314c02e000c6bea69";
    const string FeetPart = "5cc0869814c02e000a4cad94", HeadPart = "5cc085e214c02e000c6bea67", VoicePart = "5fc100cf95572123ae738483";

    /// 挂了衣服的商人（AbyssOutfits 照它抄一份给 Abyss）
    internal static MongoId? Seller { get; private set; }

    /// 文案：键 → 各语言的字（没有的语言退英文，同 WTT）
    readonly Dictionary<string, Dictionary<string, string>> text = new();

    public void Load(Assembly assembly)
    {
        var root = mod.GetAbsolutePathToModFolder(assembly);
        var outfits = Read<List<OutfitEntry>>(root, "db/CustomClothing/clothing.json") ?? [];
        var heads = Read<Dictionary<string, HeadEntry>>(root, "db/CustomHeads/heads.json") ?? [];
        var voices = Read<Dictionary<string, VoiceEntry>>(root, "db/CustomVoices/voices.json") ?? [];
        foreach (var o in outfits) AddOutfit(o);
        foreach (var (id, head) in heads) AddHead(id, head);
        foreach (var (id, voice) in voices) AddVoice(id, voice);
        ApplyText();
    }

    /// 配置文件没有就当空的（打一条 Warning）；有但读不懂也当空的（Error 点名哪个文件、坏在哪），不让整个商人加载失败
    T? Read<T>(string root, string relative) where T : class
    {
        if (!System.IO.File.Exists(System.IO.Path.Combine(root, relative)))
        {
            log.Warning($"[AstralDivide] 找不到 {relative}，这部分不登记");
            return null;
        }
        try { return DbFile.Read<T>(mod, root, relative); }
        catch (System.Exception e)
        {
            log.Error($"[AstralDivide] {e.Message}，这部分不登记");
            return null;
        }
    }

    // ───────────────────────── 衣服 ─────────────────────────

    bool AddOutfit(OutfitEntry o)
    {
        if (!Valid(o, out var why)) return Skip($"服装 {o.SuiteId}：{why}");
        if (!traders.TryGetValue(o.TraderId, out var trader) || trader?.Base == null)
            return Skip($"服装 {o.SuiteId}：商人 {o.TraderId} 不在表里");
        var items = o.IsTop
            ? new[] { Part(o.TopId!, BodyPart, "Body", o.TopBundlePath!, UsecBear(), "5cde95d97d6c8b647a3769b0"),
                      Part(o.HandsId!, HandsPart, "Hands", o.HandsBundlePath!, UsecBear(), "5cde95fa7d6c8b04737c2d13"),
                      Suite(o) }
            : new[] { Part(o.BottomId!, FeetPart, "Feet", o.BottomBundlePath!, All(), "5cdea3c47d6c8b0475341734"),
                      Suite(o) };
        var taken = items.FirstOrDefault(c => templates.Customization.ContainsKey(c.Id));
        if (taken != null) return Skip($"服装 {o.SuiteId}：id {taken.Id} 已经被占了");
        foreach (var c in items) templates.Customization[c.Id] = c;
        trader.Base.CustomizationSeller = true;
        (trader.Suits ??= []).Add(Offer(o, trader.Base.Id));
        Seller = trader.Base.Id;
        var names = (o.Locales ?? []).ToDictionary(l => l.Key, l => l.Value.Name ?? "");
        Text(o.SuiteId, names);
        Text(o.SuiteId + " Name", names);
        Text(o.SuiteId + " Description", (o.Locales ?? []).ToDictionary(l => l.Key, l => l.Value.Description ?? ""));
        return true;
    }

    /// 上装要上身件 + 手件 + 两个包，下装要下身件 + 包；id 都得是 24 位十六进制
    static bool Valid(OutfitEntry o, out string why)
    {
        var ids = o.IsTop ? new[] { o.SuiteId, o.OutfitId, o.TopId, o.HandsId } : new[] { o.SuiteId, o.OutfitId, o.BottomId };
        var paths = o.IsTop ? new[] { o.TopBundlePath, o.HandsBundlePath } : new[] { o.BottomBundlePath };
        why = !o.IsTop && !o.IsBottom ? $"type 只能是 top / bottom（现在是 {o.Type}）"
            : ids.Any(i => i == null || !MongoId.IsValidMongoId(i)) ? "缺 id 或 id 不是 24 位十六进制"
            : paths.Any(string.IsNullOrEmpty) ? "缺模型包路径"
            : !MongoId.IsValidMongoId(o.TraderId) ? "traderId 不对" : "";
        return why == "";
    }

    /// 套装条目（上装挂上身件 + 手件，下装挂下身件）；Game 照 1.3 原生写 regular / arena（WTT 写的是 eft / arena），下装补上原生都有的 DisableForMannequin
    static CustomizationItem Suite(OutfitEntry o)
    {
        var p = Props(o.SuiteId, All());
        p.Game = ["regular", "arena"];
        if (o.IsTop)
        {
            p.Body = o.TopId!;          // Valid() 已经查过不为空
            p.Hands = o.HandsId!;
        }
        else
        {
            p.Feet = o.BottomId!;
            p.DisableForMannequin = false;
        }
        return Item(o.SuiteId, o.IsTop ? UpperSuite : LowerSuite, p, o.IsTop ? "5cde9ec17d6c8b04723cf479" : "5cd946231388ce000d572fe3");
    }

    /// 部件条目（上身 / 手 / 下身），模型就是包路径
    static CustomizationItem Part(string id, string parent, string bodyPart, string bundle, List<string> side, string proto)
    {
        var p = Props(id, side);
        p.BodyPart = bodyPart;
        p.IntegratedArmorVest = false;
        p.Prefab = new Prefab { Path = bundle, Rcid = "" };
        p.WatchPrefab = new Prefab { Path = "", Rcid = "" };
        p.WatchPosition = new Vector3(0, 0, 0);
        p.WatchRotation = new Vector3(0, 0, 0);
        return Item(id, parent, p, proto);
    }

    /// 商人货架上的那一项：233 卢布、LL1（数都来自配置）；售卖条件补上原生都有的空 skillRequirements
    static Suit Offer(OutfitEntry o, MongoId trader) => new()
    {
        Id = o.OutfitId,
        Tid = trader,
        SuiteId = o.SuiteId,
        IsActive = true,
        IsHiddenInPVE = false,
        ExternalObtain = false,
        InternalObtain = true,
        Requirements = new SuitRequirements
        {
            LoyaltyLevel = o.LoyaltyLevel,
            ProfileLevel = o.ProfileLevel,
            Standing = o.Standing,
            SkillRequirements = [],
            QuestRequirements = [],
            AchievementRequirements = [],
            ItemRequirements = [new ItemRequirement { Id = null, Type = "ItemRequirement", Count = o.Price, Tpl = o.CurrencyId, OnlyFunctional = true }],
            RequiredTid = trader,
        },
    };

    // ───────────────────────── 头 ─────────────────────────

    /// 照 WTT：进 customization；addHeadToPlayer 的再进「默认拥有」和建角色可选；文案只有「名字」一条
    bool AddHead(string id, HeadEntry h)
    {
        if (!MongoId.IsValidMongoId(id) || string.IsNullOrEmpty(h.Path)) return Skip($"头 {id}：id 不对或缺模型包路径");
        if (templates.Customization.ContainsKey(id)) return Skip($"头 {id}：id 已经被占了");
        var p = new CustomizationProperties
        {
            AvailableAsDefault = h.AvailableAsDefault ?? true,
            Name = "", ShortName = "", Description = "",
            Side = h.Side ?? ["Bear", "Usec"],
            BodyPart = "Head",
            IntegratedArmorVest = false,
            ProfileVersions = [],
            Prefab = new Prefab { Path = h.Path, Rcid = "" },
            WatchPrefab = new Prefab { Path = "", Rcid = "" },
            WatchPosition = new Vector3(0, 0, 0),
            WatchRotation = new Vector3(0, 0, 0),
        };
        templates.Customization[id] = new CustomizationItem { Id = id, Name = "", Parent = HeadPart, Type = "Item", Properties = p, Prototype = "5cc2e4d014c02e000d0115f8" };
        if (h.AddHeadToPlayer)
        {
            templates.Character.Add(id);
            templates.CustomisationStorage.Add(new CustomisationStorage { Id = id, Source = "default", Type = "head" });
        }
        Text(id + " Name", h.Locales ?? []);
        return true;
    }

    // ───────────────────────── 语音 ─────────────────────────

    /// 和头一样白送：进 customization + 「默认拥有」+ 建角色可选。name 是声音的名字，客户端照它找语音包（client\Plugin.cs 的 Voices），两边要写一样
    bool AddVoice(string id, VoiceEntry v)
    {
        if (!MongoId.IsValidMongoId(id) || string.IsNullOrEmpty(v.Name)) return Skip($"语音 {id}：id 不对或没写 name");
        if (templates.Customization.ContainsKey(id)) return Skip($"语音 {id}：id 已经被占了");
        var p = new CustomizationProperties
        {
            Name = v.Name, ShortName = v.Name, Description = v.Name, Prefab = v.Name,
            Side = ["Bear", "Usec"],
            AvailableAsDefault = true,
            IsNotRandom = true,
            ProfileVersions = [],
            ProfileVersionsIgnoresSide = [],
            ShopCustomizationUrl = "",
        };
        templates.Customization[id] = new CustomizationItem { Id = id, Name = v.Name, Parent = VoicePart, Type = "Item", Properties = p, Prototype = VoicePart };
        templates.Character.Add(id);
        templates.CustomisationStorage.Add(new CustomisationStorage { Id = id, Source = "default", Type = "voice" });
        Text(id + " Name", v.Locales ?? []);
        Text(id + " ShortName", v.Locales ?? []);
        return true;
    }

    // ───────────────────────── 公用 ─────────────────────────

    static CustomizationProperties Props(string id, List<string> side) => new()
    {
        Name = id + "_name",
        ShortName = id + "_shortName",
        Description = id + "_desc",
        Side = side,
        AvailableAsDefault = false,
        ProfileVersions = [],
        ProfileVersionsIgnoresSide = [],
        ShopCustomizationUrl = "",
    };

    static CustomizationItem Item(string id, string parent, CustomizationProperties props, string proto) => new()
    {
        Id = id, Name = id + "_name", Parent = parent, Type = "Item", Properties = props, Prototype = proto,
    };

    /// WTT 的默认阵营：上身件、手件只给 PMC，其余三边都给
    static List<string> UsecBear() => ["Usec", "Bear"];
    static List<string> All() => ["Usec", "Bear", "Savage"];

    void Text(string key, Dictionary<string, string> byLanguage) => text[key] = byLanguage;

    /// 每种语言挂一个转换器：游戏要哪种语言的文案时才写进去（同 TraderLocales）
    void ApplyText()
    {
        foreach (var (code, lazyLocale) in locales.Global)
        {
            lazyLocale.AddTransformer(data =>
            {
                if (data == null) return data;
                foreach (var (key, byLanguage) in text)
                    if (byLanguage.TryGetValue(code, out var value) || byLanguage.TryGetValue("en", out value))
                        data[key] = value;
                return data;
            });
        }
    }

    bool Skip(string why)
    {
        log.Warning($"[AstralDivide] {why}，跳过");
        return false;
    }
}

/// Abyss 也卖同一批衣服（照 4.1.6 的 AbyssSuits）：排在 PostLoad + 30，SORA 挂完衣服、StoryTraders 登记的 Abyss 也进了表再抄。
/// 套装（suiteId）不变 —— 同一件衣服两家卖；只换卖家，记录 id 按「SORA 那条的 id + abyss」取 MD5 前 24 位，重启不变。
/// Abyss 没登记上只打一行日志、不影响 SORA；这是 AstralDivide 开服的最后一步，做完打「加载成功」。
[Injectable(typePriority: OnLoadOrder.PostLoad + 30)]
public class AbyssOutfits(ISptLogger<AbyssOutfits> log, TradersTable traders) : IOnLoad
{
    const string AbyssId = "f23a0e560d75fd42f4794d9b";

    /// AstralDivide 开服的最后一步：给 Abyss 抄衣服，然后打整个模组唯一的一行 Info「加载成功」
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        CopySuits();
        log.Info("[AstralDivide] 加载成功");
        return Task.CompletedTask;
    }

    /// SORA 的衣服照抄一份给 Abyss；Abyss 没登记上、SORA 没衣服都只打一行 Warning
    void CopySuits()
    {
        if (!traders.TryGetValue(AbyssId, out var abyss) || abyss?.Base == null)
        {
            log.Warning("[AstralDivide] Abyss 不在商人表里（db\\traders 里它没登记上，看上面的报错），衣服只有 SORA 卖");
            return;
        }
        if (OutfitLoader.Seller is not { } seller || !traders.TryGetValue(seller, out var sora) || sora?.Suits is not { Count: > 0 })
        {
            log.Warning("[AstralDivide] SORA 没有衣服可抄给 Abyss");
            return;
        }
        abyss.Suits ??= [];
        var have = abyss.Suits.Select(s => s.SuiteId).ToHashSet();
        foreach (var s in sora.Suits.Where(s => have.Add(s.SuiteId)))
            abyss.Suits.Add(CopyFor(s, abyss.Base.Id));
        abyss.Base.CustomizationSeller = true;
    }

    /// 同一套衣服换成 Abyss 卖：只换卖家和记录 id，别的照抄
    static Suit CopyFor(Suit s, MongoId seller) => new()
    {
        Id = Derive(s.Id),
        Tid = seller,
        SuiteId = s.SuiteId,
        IsActive = s.IsActive,
        IsHiddenInPVE = s.IsHiddenInPVE,
        ExternalObtain = s.ExternalObtain,
        InternalObtain = s.InternalObtain,
        Requirements = s.Requirements == null ? null : s.Requirements with { RequiredTid = seller },
    };

    static MongoId Derive(MongoId soraSuitId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(soraSuitId.ToString() + "abyss"));
        var sb = new StringBuilder(24);
        foreach (var b in hash.Take(12)) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}

/// clothing.json 的一条（4.1.6 WTT 格式，原样读）
public record OutfitEntry
{
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("suiteId")] public string SuiteId { get; init; } = "";
    [JsonPropertyName("outfitId")] public string OutfitId { get; init; } = "";
    [JsonPropertyName("topId")] public string? TopId { get; init; }
    [JsonPropertyName("handsId")] public string? HandsId { get; init; }
    [JsonPropertyName("bottomId")] public string? BottomId { get; init; }
    [JsonPropertyName("topBundlePath")] public string? TopBundlePath { get; init; }
    [JsonPropertyName("handsBundlePath")] public string? HandsBundlePath { get; init; }
    [JsonPropertyName("bottomBundlePath")] public string? BottomBundlePath { get; init; }
    [JsonPropertyName("locales")] public Dictionary<string, OutfitText>? Locales { get; init; }
    [JsonPropertyName("traderId")] public string TraderId { get; init; } = "";
    [JsonPropertyName("loyaltyLevel")] public int LoyaltyLevel { get; init; } = 1;
    [JsonPropertyName("profileLevel")] public int ProfileLevel { get; init; } = 1;
    [JsonPropertyName("standing")] public double Standing { get; init; }
    [JsonPropertyName("currencyId")] public string CurrencyId { get; init; } = "5449016a4bdc2d6f028b456f";
    [JsonPropertyName("price")] public double Price { get; init; }

    /// WTT 比较前先转小写，这里同样不分大小写
    [JsonIgnore] public bool IsTop => string.Equals(Type, "top", System.StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsBottom => string.Equals(Type, "bottom", System.StringComparison.OrdinalIgnoreCase);
}

public record OutfitText
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
}

/// heads.json 的一条（键是头的 id）
public record HeadEntry
{
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("addHeadToPlayer")] public bool AddHeadToPlayer { get; init; }
    [JsonPropertyName("availableAsDefault")] public bool? AvailableAsDefault { get; init; }
    [JsonPropertyName("side")] public List<string>? Side { get; init; }
    [JsonPropertyName("locales")] public Dictionary<string, string>? Locales { get; init; }
}

/// voices.json 的一条（键是语音的 id）
public record VoiceEntry
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("locales")] public Dictionary<string, string>? Locales { get; init; }
}
