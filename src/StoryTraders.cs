using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;
using Path = System.IO.Path;

namespace AstralDivide;

/// 剧情商人 ？？？ 和 Abyss（剧情在 VisitAPI 的 AstralDivide 内容包里；VisitAPI 不登记商人，由本模组登记）。
/// `db\traders\<商人id>\` 一位一个文件夹：base.json（_id = 文件夹名）+ avatar.png + locales.json（各语言的名字）。货架从空的开始（Abyss 的专属武器由 GunShelf 上架，补货时间跟着 SORA，见 GunStock），空任务货架、空邮件文案。
/// ⚠️ 要在 TraderRegistration 这档：VisitAPI 在 PostLoad 灌对话时要找得到商人，才能把入口对话挂上去。
[Injectable(typePriority: OnLoadOrder.TraderRegistration)]
public class StoryTraders(ISptLogger<StoryTraders> log, TradersTable traders, ImageRouter images, LocaleTable locales,
    TraderConfig traderConfig, ModHelper mod) : IOnLoad
{
    /// 扫 db\traders\ 逐个登记；一位出错只跳过它（SPT 不接 IOnLoad 抛出来的异常，抛出去整个服务端起不来）
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var root = Path.Combine(mod.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly()), "db", "traders");
        if (!Directory.Exists(root)) return Task.CompletedTask;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            try { Register(dir); }
            catch (Exception e) { log.Error($"[AstralDivide] 剧情商人 db/traders/{Path.GetFileName(dir)} 登记出错，跳过：{e.Message}"); }
        }
        return Task.CompletedTask;
    }

    /// 一位商人：进商人表、刷新时间、头像路由、名字
    void Register(string dir)
    {
        var id = Path.GetFileName(dir);
        var b = mod.GetJsonDataFromFile<TraderBase>(dir, "base.json");
        if (b == null || !string.Equals(b.Id.ToString(), id, StringComparison.OrdinalIgnoreCase))
        {
            log.Error($"[AstralDivide] db/traders/{id}：base.json 读不到或 _id 和文件夹名对不上，跳过");
            return;
        }
        if (traders.ContainsKey(b.Id)) { log.Warning($"[AstralDivide] 商人 {id} 已经被别的模组登记了，这里不再登记"); return; }
        traders[b.Id] = new Trader
        {
            Base = b,
            Assort = new TraderAssort
            {
                Items = new List<Item>(),
                BarterScheme = new Dictionary<MongoId, List<List<BarterScheme>>>(),
                LoyalLevelItems = new Dictionary<MongoId, int>(),
                NextResupply = b.NextResupply
            },
            QuestAssort = new() { ["Started"] = new(), ["Success"] = new(), ["Fail"] = new() },
            Dialogue = new Dictionary<string, List<string>?>()
        };
        // 不登记 SPT 开服时打一行 Warning、自己补一条默认的 1 小时；这里先登记同样的 1 小时，省掉那行 Warning
        if (!traderConfig.UpdateTime.Any(u => u.TraderId == b.Id))
            traderConfig.UpdateTime.Add(new UpdateTime { Name = b.Nickname ?? id, TraderId = b.Id, Seconds = new MinMax<int>(3600, 3600) });
        RegisterAvatar(b, dir);
        ApplyNames(b.Id, dir);
    }

    /// 头像：base.json 的 avatar 网址 → 文件夹里的 avatar.png。⚠️ 路由键不能带扩展名：SPT 收到请求会先切掉扩展名再查表
    void RegisterAvatar(TraderBase b, string dir)
    {
        var file = Path.Combine(dir, "avatar.png");
        if (!File.Exists(file) || string.IsNullOrEmpty(b.Avatar))
        {
            log.Warning($"[AstralDivide] db/traders/{b.Id}：没有 avatar.png（或 base.json 没写 avatar），聊天和任务页会显示默认头像");
            return;
        }
        var key = b.Avatar;
        var dot = key.LastIndexOf('.');
        if (dot > key.LastIndexOf('/')) key = key[..dot];
        images.AddRoute(key, file);
    }

    /// 名字：locales.json 的「语言 → { Nickname / FirstName / FullName / Location … }」写成文案键 `<商人id> <字段>`，没写的语言用 en
    void ApplyNames(MongoId id, string dir)
    {
        if (!File.Exists(Path.Combine(dir, "locales.json")))
        {
            log.Warning($"[AstralDivide] db/traders/{id}：没有 locales.json，游戏里这位商人的名字会显示成键名");
            return;
        }
        var raw = mod.GetJsonDataFromFile<Dictionary<string, Dictionary<string, string>>>(dir, "locales.json");
        var names = new Dictionary<string, Dictionary<string, string>>(raw, StringComparer.OrdinalIgnoreCase);
        var en = names.GetValueOrDefault("en") ?? names.Values.First();
        foreach (var (code, lazyLocale) in locales.Global)
        {
            var rows = names.GetValueOrDefault(code) ?? en;
            lazyLocale.AddTransformer(data =>
            {
                if (data == null) return data;
                foreach (var (field, text) in rows) data[$"{id} {field}"] = text;
                return data;
            });
        }
    }
}
