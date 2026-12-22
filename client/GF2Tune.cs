using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UnityEngine;

namespace AstralDivide.Client;

/// 每套服装自己的「塔科夫微调」（照 4.1.6 的 GF2Tune 发布版那部分）：渲染所有套装共用、参数照少前 2 原版，个别要偏离原版的只写进这一套自己的表，
/// 表 = plugins\AstralDivide\gf2\<模型>.json：{ "材质名": { "参数名": 值 } }，只记和原版不一样的；没有表的套装 = 全是原版。
/// 换上部位时套到这个部位的材质上（材质是包里的，同一套衣服所有人共用）；模型名 = 部位包名去掉最后一段（lenna_upper → lenna，asteria_w_upper → asteria_w）。
static class GF2Tune
{
    /// 模型 → 材质名 → 参数 → 值
    static readonly Dictionary<string, Dictionary<string, Dictionary<string, float>>> tables = new(StringComparer.OrdinalIgnoreCase);
    static string dir;

    public static void Init(string folder) => dir = folder;

    /// 换上一个部位：把这一套的表套到这个部位的少前 2 材质上。key = 部位包名（lenna_upper）
    public static void OnSkin(string key, List<Material> mats)
    {
        var table = Table(ModelOf(key));
        if (table == null || table.Count == 0) return;
        foreach (var m in mats)
        {
            if (!table.TryGetValue(GF2Render.BaseName(m), out var props)) continue;
            foreach (var kv in props) m.SetFloat(kv.Key, kv.Value);
        }
    }

    /// 这一套的表（第一次用时读；没有文件 = 空表 = 全是原版）
    static Dictionary<string, Dictionary<string, float>> Table(string model)
    {
        if (model == null) return null;
        if (tables.TryGetValue(model, out var table)) return table;
        table = new();
        var path = Path.Combine(dir ?? "", model + ".json");
        try
        {
            if (File.Exists(path))
                table = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, float>>>(File.ReadAllText(path)) ?? table;
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not read {path}, this outfit keeps the original GF2 values: {e.Message}");
        }
        return tables[model] = table;
    }

    /// 包名 → 模型名：去掉最后一个下划线之后那段
    static string ModelOf(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var cut = key.LastIndexOf('_');
        return cut > 0 ? key.Substring(0, cut) : key;
    }
}
