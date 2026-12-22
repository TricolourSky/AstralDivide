using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;
using Path = System.IO.Path;

namespace AstralDivide;

/// 自定义兵种的服务端这一半：开服时按 db/bots/*.json 往兵种表里登记 SORA = 191518（底子 bossZryachiy）、Abyss = 191519（底子 bossWedge），都是 BOSS 类，
/// 游戏按编号要档案时照它生成（客户端那一半在 client\CustomBots.cs）；另外把黑色军团每批生成数压到 5。
/// ⚠️ 兵种名用数字字符串（"191518"）：1.3 客户端是 IL2CPP，加不了枚举成员；数字字符串在生成请求、撤离结算（DeathCause.Role 是枚举）里都通。
/// ⚠️ 排在 PostLoad - 1：服装 / 头（OutfitLoader）已经进外观表、外观 id 查得到；又在 VisitAPI 的 PackLoader（PostLoad）之前，它的 botloot 按兵种名找模板时已经有了。
[Injectable(typePriority: OnLoadOrder.PostLoad - 1)]
public class CustomBots(
    ModHelper mod,
    BotTable bots,
    BotConfig config,
    TemplateTable templates,
    JsonUtil json,
    ICloner cloner,
    ISptLogger<CustomBots> log) : IOnLoad
{
    internal sealed class Def
    {
        public string Role = "", Base = "", Name = "", ToPlayer = "neutral", File = "";
        public MongoId? Body, Feet, Hands, Head, Voice;
        /// 部位 → 血量（写一个数 = 每个部位都是它）；空 = 照底子
        public readonly Dictionary<string, double> Health = new();
        /// 通用技能名 → 数值（最小 = 最大）；没写的照底子
        public readonly Dictionary<string, double> Skills = new();
        public readonly Dictionary<EquipmentSlots, MongoId> Equipment = new();
        public readonly Dictionary<string, MongoId> Ammo = new();
        public Dictionary<double, double>? Magazines;
        public readonly List<List<Item>> Weapons = new();
    }

    static readonly string[] Parts = ["Head", "Chest", "Stomach", "LeftArm", "RightArm", "LeftLeg", "RightLeg"];
    /// 对玩家的态度（客户端照这个判；剧情分支写到了再按条件切换，见 client\CustomBots.cs）
    static readonly string[] PlayerModes = ["neutral", "ally", "enemy"];
    static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    /// 原版兵种编号 0～85（1.3），自定义的要比它大
    const int NativeMax = 85;

    /// 登记上了的（CustomBotsRouter 回给客户端）
    internal static readonly List<Def> Registered = new();

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        LimitBlackDivisionBatch();
        var dir = Path.Combine(mod.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly()), "db", "bots");
        if (!Directory.Exists(dir))
        {
            log.Warning("[AstralDivide] 找不到 db/bots，自定义兵种不登记");
            return Task.CompletedTask;
        }
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            // SPT 启动回调不接异常：这里抛出去整个服务端起不来，所以每个文件各自兜住
            try { Register(file); }
            catch (Exception e) { log.Error($"[AstralDivide] 自定义兵种 {Path.GetFileName(file)} 没登记上：{e.Message}"); }
        }
        return Task.CompletedTask;
    }

    /// 黑色军团（blackDivision）每批最多生成 5 个，只改内存里的 bot.json（SPT 默认一批 40 个，这个兵种的档案又特别大，剧情刷它时一批要等一分多钟）
    void LimitBlackDivisionBatch()
    {
        const string role = "blackDivision";
        const int most = 5;
        try
        {
            var key = config.PresetBatch.Keys.FirstOrDefault(k => string.Equals(k, role, StringComparison.OrdinalIgnoreCase));
            if (key == null) log.Warning($"[AstralDivide] bot.json 的 presetBatch 里没有 {role}，这个兵种按 SPT 默认数量生成");
            else if (config.PresetBatch[key] > most) config.PresetBatch[key] = most;
        }
        catch (Exception e) { log.Warning($"[AstralDivide] 改 {role} 每批生成数失败，按 SPT 默认数量生成：{e.Message}"); }
    }

    /// 一份 db/bots/*.json 进兵种表：底子整份深拷，换成这一份写的名字 / 外观 / 血量 / 技能 / 装备 / 武器（同 VisitAPI 的 Companions.Dress）。
    /// ⚠️ 难度变体要去掉：不然 easy 档整套换成底子的 easy 装备
    void Register(string file)
    {
        using var doc = JsonDocument.Parse(DbFile.WithoutBom(file), Lenient);
        var errors = new List<string>();
        var d = Read(doc.RootElement, Path.GetFileName(file), errors);
        if (errors.Count > 0)
        {
            log.Error($"[AstralDivide] 自定义兵种 {d.File} 没登记上：{string.Join("；", errors)}");
            return;
        }
        var from = d.Base.ToLowerInvariant();
        if (!bots.Types.TryGetValue(from, out var src) || src == null)
        {
            log.Error($"[AstralDivide] 自定义兵种 {d.File}：兵种表里没有底子 {d.Base}，没登记");
            return;
        }
        if (bots.Types.ContainsKey(d.Role)) log.Warning($"[AstralDivide] 兵种 {d.Role} 已经有了（别的模组也登记了？），用 {d.File} 盖掉");
        var t = cloner.Clone(src)!;
        t.DifficultyVariants = null;
        Dress(t, d);
        bots.Types[d.Role] = t;
        Configure(d.Role, from);
        Registered.RemoveAll(x => x.Role == d.Role);
        Registered.Add(d);
    }

    /// 装备规则（必须有，不然整套装备都不生成）、物品上限、耐久照底子；每批只生成 1 个；进 BOSS 名单（服务端只影响耐久）
    void Configure(string role, string from)
    {
        if (config.Equipment.TryGetValue(from, out var eq)) config.Equipment[role] = cloner.Clone(eq)!;
        else log.Error($"[AstralDivide] 兵种 {role}：bot.json 里没有 {from} 的装备规则，生成时会没有装备");
        config.PresetBatch[role] = 1;
        if (!config.Bosses.Contains(role)) config.Bosses.Add(role);
        config.ItemSpawnLimits[role] = config.ItemSpawnLimits.TryGetValue(from, out var lim) && lim != null
            ? cloner.Clone(lim)! : new Dictionary<MongoId, double>();
        if (config.Durability.BotDurabilities.TryGetValue(from, out var dur) && dur != null)
            config.Durability.BotDurabilities[role] = cloner.Clone(dur)!;
    }

    // ───────────────────────── 读 db/bots/*.json ─────────────────────────

    Def Read(JsonElement r, string file, List<string> errors)
    {
        var d = new Def { File = file, Role = Str(r, "role")?.Trim() ?? "", Base = Str(r, "base")?.Trim() ?? "", Name = Str(r, "name")?.Trim() ?? "" };
        if (!int.TryParse(d.Role, out var n) || n <= NativeMax || d.Role != n.ToString())
            errors.Add($"role 要写数字编号、比原版的 0～{NativeMax} 大（如 191518）");
        if (d.Base.Length == 0) errors.Add("没写 base（底子兵种，如 bossZryachiy）");
        if (d.Name.Length == 0) errors.Add("没写 name");
        d.ToPlayer = (Str(r, "toPlayer")?.Trim() ?? "neutral").ToLowerInvariant();
        if (!PlayerModes.Contains(d.ToPlayer)) errors.Add($"toPlayer 只能写 {string.Join(" / ", PlayerModes)}");
        ReadLook(r, d, errors);
        ReadHealth(r, d, errors);
        ReadSkills(r, d, errors);
        ReadEquipment(r, d, errors);
        ReadAmmo(r, d, errors);
        d.Magazines = ReadWeights(r, "magazines", errors);
        ReadWeapons(r, d, errors);
        return d;
    }

    static void ReadLook(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("appearance", out var a) || a.ValueKind != JsonValueKind.Object) return;
        d.Body = Id(a, "body", errors);
        d.Feet = Id(a, "feet", errors);
        d.Hands = Id(a, "hands", errors);
        d.Head = Id(a, "head", errors);
        d.Voice = Id(a, "voice", errors);
    }

    /// `health`：一个数 = 每个部位都是它；或者按部位写（Head / Chest / Stomach / LeftArm / RightArm / LeftLeg / RightLeg），没写的部位照底子
    static void ReadHealth(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("health", out var h)) return;
        if (h.ValueKind == JsonValueKind.Number)
        {
            foreach (var p in Parts) d.Health[p] = h.GetDouble();
            return;
        }
        if (h.ValueKind != JsonValueKind.Object) { errors.Add("health 写一个数，或者按部位写"); return; }
        foreach (var p in h.EnumerateObject())
        {
            var part = Parts.FirstOrDefault(x => string.Equals(x, p.Name, StringComparison.OrdinalIgnoreCase));
            if (part == null || p.Value.ValueKind != JsonValueKind.Number || p.Value.GetDouble() <= 0)
                errors.Add($"health 里的 {p.Name} 不是部位名或者血量不对（部位：{string.Join(" / ", Parts)}）");
            else d.Health[part] = p.Value.GetDouble();
        }
    }

    /// `skills`：{ "技能名": 数值 }，盖在底子的通用技能上（SPT 兵种文件 skills.Common）。
    /// 例：底子 Zryachiy 的 BotSound 5000 把移动声音压到 0（走路没声），写 0 就和普通兵一样
    static void ReadSkills(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("skills", out var s)) return;
        if (s.ValueKind != JsonValueKind.Object) { errors.Add("skills 写成 { \"技能名\": 数值 }"); return; }
        foreach (var p in s.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.GetDouble() >= 0) d.Skills[p.Name] = p.Value.GetDouble();
            else errors.Add($"skills 里的 {p.Name} 要写 0 或更大的数");
    }

    static void ReadEquipment(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("equipment", out var e) || e.ValueKind != JsonValueKind.Object) return;
        foreach (var p in e.EnumerateObject())
        {
            if (!Enum.TryParse<EquipmentSlots>(p.Name, out var slot)) { errors.Add($"equipment 里的 {p.Name} 不是装备格的名字"); continue; }
            if (Id(e, p.Name, errors) is { } tpl) d.Equipment[slot] = tpl;
        }
        if (!d.Equipment.ContainsKey(EquipmentSlots.Pockets)) errors.Add("equipment 要有 Pockets（SPT 生成时口袋不能空）");
    }

    static void ReadAmmo(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("ammo", out var a) || a.ValueKind != JsonValueKind.Object) return;
        foreach (var p in a.EnumerateObject())
            if (Id(a, p.Name, errors) is { } tpl) d.Ammo[p.Name] = tpl;
    }

    /// `{ "2": 1, "3": 2 }`（几个 → 权重），同 SPT 兵种文件 generation 的 weights
    static Dictionary<double, double>? ReadWeights(JsonElement r, string key, List<string> errors)
    {
        if (!r.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        var map = new Dictionary<double, double>();
        foreach (var p in w.EnumerateObject())
            if (double.TryParse(p.Name, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n)
                && p.Value.ValueKind == JsonValueKind.Number) map[n] = p.Value.GetDouble();
            else errors.Add($"{key} 里的「{p.Name}」看不懂（写成 \"几个\": 权重）");
        return map;
    }

    /// `weapons`：几套武器预设（每套第一件是枪本身），按枪的模板对上 equipment 里那一格（SPT 的兵种武器预设 weaponBuilds）
    void ReadWeapons(JsonElement r, Def d, List<string> errors)
    {
        if (!r.TryGetProperty("weapons", out var ws) || ws.ValueKind != JsonValueKind.Array) return;
        foreach (var w in ws.EnumerateArray())
        {
            var items = w.ValueKind == JsonValueKind.Array ? json.Deserialize<List<Item>>(w.GetRawText()) : null;
            if (items == null || items.Count == 0) { errors.Add("weapons 里有一套是空的"); continue; }
            if (!string.IsNullOrEmpty(items[0].ParentId)) { errors.Add($"weapons 里 {items[0].Template} 那一套：第一件要是枪本身（不写 parentId）"); continue; }
            if (!d.Equipment.ContainsValue(items[0].Template)) errors.Add($"weapons 里的枪 {items[0].Template} 不在 equipment 的任何一格里（这套预设用不上）");
            d.Weapons.Add(items);
        }
    }

    static MongoId? Id(JsonElement o, string key, List<string> errors)
    {
        var s = Str(o, key)?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (MongoId.IsValidMongoId(s)) return new MongoId(s);
        errors.Add($"{key} 的「{s}」不是 24 位 id");
        return null;
    }

    static string? Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ───────────────────────── 换模板（同 VisitAPI Companions.Dress） ─────────────────────────

    void Dress(BotType t, Def d)
    {
        t.FirstNames = new List<string> { d.Name };   // SPT 起名 = 名 + 空格 + 姓（BotNameService），姓留空 = 名字就是全名
        t.LastNames = new List<string>();
        Look(t.BotAppearance, d);
        Health(t, d);
        Skills(t, d);
        Gear(t, d);
        if (d.Magazines != null) t.BotGeneration.Items.Magazines = new GenerationData { Weights = new(d.Magazines), Whitelist = new() };
    }

    /// 外观：外观表里没有的那一格不换（SPT 按身体 id 查外观表，查不到整只兵生成失败）
    void Look(Appearance a, Def d)
    {
        a.Body = One(a.Body, d.Body, "上衣", d);
        a.Feet = One(a.Feet, d.Feet, "下装", d);
        a.Hands = One(a.Hands, d.Hands, "手", d);
        a.Head = One(a.Head, d.Head, "头", d);
        a.Voice = One(a.Voice, d.Voice, "语音", d);
    }

    Dictionary<MongoId, double> One(Dictionary<MongoId, double> was, MongoId? id, string what, Def d)
    {
        if (id == null) return was;
        if (templates.Customization.ContainsKey(id.Value)) return new Dictionary<MongoId, double> { [id.Value] = 1 };
        log.Warning($"[AstralDivide] 兵种 {d.Role}：{what} {id} 不在外观表里（服装没注册上？），这一格照 {d.Base} 原样");
        return was;
    }

    /// 血量：底子的每一套血量（SPT 随机挑一套）里写了的部位换成这个数，没写的照底子
    static void Health(BotType t, Def d)
    {
        if (d.Health.Count == 0) return;
        foreach (var set in t.BotHealth.BodyParts)
            foreach (var (part, hp) in d.Health)
            {
                var v = new MinMax<double>(hp, hp);
                switch (part)
                {
                    case "Head": set.Head = v; break;
                    case "Chest": set.Chest = v; break;
                    case "Stomach": set.Stomach = v; break;
                    case "LeftArm": set.LeftArm = v; break;
                    case "RightArm": set.RightArm = v; break;
                    case "LeftLeg": set.LeftLeg = v; break;
                    case "RightLeg": set.RightLeg = v; break;
                }
            }
    }

    /// 技能：写了的换成这个数（最小 = 最大），没写的照底子
    static void Skills(BotType t, Def d)
    {
        if (d.Skills.Count == 0 || t.BotSkills?.Common is not { } common) return;
        foreach (var (name, v) in d.Skills) common[name] = new MinMax<double>(v, v);
    }

    /// 装备：写了的格子只给那一样（必出），没写的格子清空、不出；子弹只给写的；武器用写的预设（SPT 的 weaponBuilds，按枪的模板对）
    static void Gear(BotType t, Def d)
    {
        var inv = t.BotInventory;
        foreach (var slot in inv.Equipment.Keys.ToList()) inv.Equipment[slot] = new Dictionary<MongoId, double>();
        foreach (var (slot, tpl) in d.Equipment) inv.Equipment[slot] = new Dictionary<MongoId, double> { [tpl] = 1 };
        var chances = t.BotChances.EquipmentChances;
        foreach (var key in chances.Keys.ToList())
            chances[key] = Enum.TryParse<EquipmentSlots>(key, out var s) && d.Equipment.ContainsKey(s) ? 100 : 0;
        foreach (var slot in d.Equipment.Keys) chances[slot.ToString()] = 100;
        if (d.Ammo.Count > 0) inv.Ammo = d.Ammo.ToDictionary(kv => kv.Key, kv => new Dictionary<MongoId, double> { [kv.Value] = 1 });
        if (d.Weapons.Count == 0) return;
        inv.WeaponBuilds = new Dictionary<MongoId, List<BotItemBuild>>();
        foreach (var w in d.Weapons) inv.WeaponBuilds[w[0].Template] = new List<BotItemBuild> { new() { Weight = 1, Items = w } };
    }
}

public class CustomBotsRequest : IRequestData { }

/// GET /astraldivide/bots：登记上了的自定义兵种（编号、名字、底子、对玩家的态度），客户端插件每局开打时问一次（client\CustomBots.cs）。
/// 剧情分支写到了以后，「对玩家的态度」在这里按这个会话的存档算（条件还没写，现在原样回数据里的 toPlayer）。
[Injectable]
public class CustomBotsRouter(JsonUtil jsonUtil, HttpResponseUtil http)
    : StaticRouter(jsonUtil,
    [
        new RouteAction("/astraldivide/bots",
            (url, info, sessionId, output, ct) => ValueTask.FromResult<object>(http.GetBody(
                CustomBots.Registered.Select(d => new { role = d.Role, name = d.Name, @base = d.Base, toPlayer = d.ToPlayer }).ToList())),
            typeof(CustomBotsRequest))
    ])
{
}
