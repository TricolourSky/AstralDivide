using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace AstralDivide;

/// 商人的邮件文案。
/// ⚠️ 开了保险就必须有：InsuranceService 对 dialogue["insuranceStart"] / dialogue["insuranceFound"] 是直接索引（没有 TryGetValue），
/// 缺 key 会让 /client/match/local/end 整个崩掉、玩家结算不了战局（原生只有开保险的 Prapor 和 Therapist 带 dialogue.json）。
[Injectable]
public class TraderDialogue(LocaleTable locales, ModHelper mod)
{
    record Line(string Id, Dictionary<string, string> Text);

    const string FileName = "db/dialogue.json";

    /// 返回给 Trader.Dialogue 用的「分类 -> 文案id 列表」，同时把文案本身挂进各语言 locale；文件缺了、读不懂、格式不对就抛出去（消息里点名 db/dialogue.json）
    public Dictionary<string, List<string>?> Load(Assembly assembly)
    {
        var root = mod.GetAbsolutePathToModFolder(assembly);
        var raw = DbFile.Read<Dictionary<string, JsonElement>>(mod, root, FileName);
        Dictionary<string, List<Line>> lines;
        try
        {
            lines = raw.Where(kv => kv.Value.ValueKind == JsonValueKind.Array)
                .ToDictionary(kv => kv.Key, kv => kv.Value.EnumerateArray().Select(Parse).ToList());
        }
        catch (Exception e) { throw new InvalidDataException($"{FileName} 的格式不对（{e.Message}）", e); }

        ApplyLocales(lines.Values.SelectMany(l => l).ToList());
        return lines.ToDictionary(kv => kv.Key, kv => (List<string>?)kv.Value.Select(l => l.Id).ToList());
    }

    static Line Parse(JsonElement e) => new(
        e.GetProperty("id").GetString()!,
        e.EnumerateObject().Where(p => p.Name != "id").ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty));

    void ApplyLocales(List<Line> lines)
    {
        foreach (var (code, lazyLocale) in locales.Global)
            lazyLocale.AddTransformer(data =>
            {
                if (data == null) return data;
                foreach (var line in lines)
                    data[line.Id] = line.Text.GetValueOrDefault(code) ?? line.Text.GetValueOrDefault("en") ?? line.Id;
                return data;
            });
    }
}
