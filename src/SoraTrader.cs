using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;

namespace AstralDivide;

/// SORA 商店的总入口：登记 SORA 本人，再挂衣服、登记头（OutfitLoader）。
/// OnLoadOrder.TraderRegistration 是 SPT 专门给商人注册留的档位：排在数据库导入之后、路由和跳蚤生成之前，正好是往商人表里塞人的时机。
/// ⚠️ 衣服是挂在已经进表的商人身上的，所以必须排在 registrar.Register 之后。
[Injectable(typePriority: OnLoadOrder.TraderRegistration)]
public class SoraTrader(
    ISptLogger<SoraTrader> log,
    TraderRegistrar registrar,
    TraderDialogue dialogue,
    TraderLocales localeText,
    TraderRules rules,
    OutfitLoader outfits) : IOnLoad
{
    /// 先登记 SORA 本人（base / assort / dialogue），再上架衣服、登记头；出错只跳过出错的那一块、Error 点名（SPT 不接 IOnLoad 抛出来的异常，抛出去整个服务端起不来）。
    /// SORA 本人没登记上也照样登记头：头不在表里时 SPT 读档会把玩家的头换成默认头
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var assembly = Assembly.GetExecutingAssembly();
        try
        {
            var trader = registrar.Register(assembly, dialogue.Load(assembly));
            localeText.Apply(trader);
            rules.Apply(trader);
        }
        catch (Exception e)
        {
            log.Error($"[AstralDivide] SORA 没登记上：{e.Message}；SORA 的商店这次不登记，挂在她身上卖的衣服也上不了架（下面逐件 Warning），头照常登记");
        }
        try { outfits.Load(assembly); }
        catch (Exception e) { log.Error($"[AstralDivide] 衣服 / 头登记到一半出错，后面的没登记：{e.Message}"); }
        return Task.CompletedTask;
    }
}
