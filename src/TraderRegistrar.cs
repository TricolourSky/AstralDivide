using System.Collections.Generic;
using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers;
using Path = System.IO.Path;

namespace AstralDivide;

/// 把 SORA 塞进商人表：base.json ＋ assort.json（货架）＋ 邮件文案 ＋ 头像路由。
[Injectable]
public class TraderRegistrar(
    ISptLogger<TraderRegistrar> log,
    TradersTable traders,
    ImageRouter images,
    ModHelper mod)
{
    /// 读 base.json / assort.json（缺了或读不懂就抛出去、消息里点名是哪个文件，这时商人表还没动），进商人表、挂头像
    public TraderBase Register(Assembly assembly, Dictionary<string, List<string>?> dialogue)
    {
        var root = mod.GetAbsolutePathToModFolder(assembly);
        var traderBase = DbFile.Read<TraderBase>(mod, root, "db/base.json");
        var assort = DbFile.Read<TraderAssort>(mod, root, "db/assort.json");

        EnsureSellItemsPerLevel(traderBase);
        traders[traderBase.Id] = new Trader
        {
            Base = traderBase,
            Assort = assort,
            QuestAssort = new() { ["Started"] = new(), ["Success"] = new(), ["Fail"] = new() },
            Dialogue = dialogue
        };

        RegisterAvatar(traderBase, root);
        return traderBase;
    }

    /// items_sell 每一档忠诚补齐一条（哪怕是空的）：少哪档补哪档，并打 Warning 喊出来（原版 12 个商人都是 1~4 齐全的）。
    /// ⚠️ 客户端打开武器预设编辑器时对每个商人做 for (lvl = 你的忠诚; lvl > 0; lvl--) Settings.SellItems[lvl]，直接索引：
    /// 缺一档就 KeyNotFoundException，整个预设编辑器一片空白。
    void EnsureSellItemsPerLevel(TraderBase traderBase)
    {
        var levels = traderBase.LoyaltyLevels?.Count ?? 0;
        traderBase.ItemsSell ??= new Dictionary<string, ItemSellData>();
        var missing = new List<string>();
        for (var i = 1; i <= levels; i++)
        {
            var key = i.ToString();
            if (traderBase.ItemsSell.ContainsKey(key)) continue;
            traderBase.ItemsSell[key] = new ItemSellData { Category = [], IdList = [] };
            missing.Add(key);
        }
        if (missing.Count > 0)
            log.Warning($"[AstralDivide] base.json 的 items_sell 缺第 {string.Join("/", missing)} 档，已补空档 —— "
                + "缺档会让高忠诚存档打开武器预设编辑器时崩成空白，请补进 base.json");
    }

    /// 头像路由。⚠️ 路由键不能带扩展名：SPT 收到请求会先把扩展名切掉再查表，带着 .png 注册永远匹配不上，商人头像一片空白
    void RegisterAvatar(TraderBase traderBase, string root)
    {
        var route = (traderBase.Avatar ?? string.Empty).Replace(".png", string.Empty);
        images.AddRoute(route, Path.Combine(root, "res", "SORA.png"));
    }
}
