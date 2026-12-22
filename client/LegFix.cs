using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UnityEngine;

namespace AstralDivide.Client;

/// 少前 2 的膝盖 / 大腿辅助骨（Leg_*_Fix、Knee_*_Fix、Knee_*_Shrink、HipPart1_*_Fix、LegFront_*、Hip_*_Fix）照膝弯摆：
/// 少前 2 原版靠动画按膝弯带动它们（蹲下时把膝盖顶出形状、把膝窝的肉推开），MMD 转换时被并掉了，新路线的包补回来后由这里每帧带动。
/// 表 = plugins\AstralDivide\legfix\<包名>.json：膝弯 0～150° 每档一行辅助骨的本地 位置 / 旋转 / 缩放。
/// 换装时读表、量静止膝弯；KeepProp 每帧摆完腿后按膝弯插值写进去。没有表的包 = 什么都不做。
static class LegFix
{
    internal sealed class TableDef
    {
        public float[] knots { get; set; }
        public Dictionary<string, LegDef> legs { get; set; }
    }

    internal sealed class LegDef
    {
        public string hip { get; set; }
        public string knee { get; set; }
        public string foot { get; set; }
        public List<HelperDef> helpers { get; set; }
    }

    internal sealed class HelperDef
    {
        public string bone { get; set; }
        public float[][] pos { get; set; }
        public float[][] rot { get; set; }
        public float[][] scale { get; set; }
    }

    /// 一个角色身上的一条腿：量膝弯的三根骨、静止时的膝弯、每根辅助骨和它那一列表
    internal sealed class Leg
    {
        public Transform Hip, Knee, Foot;
        public float Rest;
        public float[] Knots;
        public (Transform Bone, HelperDef Def)[] Helpers;
    }

    static readonly JsonSerializerOptions Options = new() { IncludeFields = true, PropertyNameCaseInsensitive = true };
    static readonly Dictionary<string, TableDef> tables = new(StringComparer.OrdinalIgnoreCase);
    static string dir;

    public static void Init(string folder) => dir = folder;

    /// 换上一件新路线的衣服（骨架还是静止姿势）：有表就找辅助骨、量静止膝弯；没表 / 骨不全 = null
    internal static Leg[] Build(string key, Dictionary<string, Transform> own)
    {
        var table = Table(key);
        if (table?.legs == null || table.knots == null || table.knots.Length < 2) return null;
        var legs = new List<Leg>();
        int bones = 0;
        foreach (var def in table.legs.Values)
        {
            var leg = MakeLeg(def, table.knots, own);
            if (leg == null) continue;
            legs.Add(leg);
            bones += leg.Helpers.Length;
        }
        if (legs.Count == 0) return null;
        Once.Info($"AstralDivide: {key}: knee helper bones driven by knee bend ({legs.Count} legs, {bones} bones).", "legfix " + key);
        return legs.ToArray();
    }

    static Leg MakeLeg(LegDef def, float[] knots, Dictionary<string, Transform> own)
    {
        if (def?.helpers == null || !Get(own, def.hip, out var hip) || !Get(own, def.knee, out var knee) || !Get(own, def.foot, out var foot)) return null;
        var hs = new List<(Transform, HelperDef)>();
        foreach (var h in def.helpers)
            if (h != null && Get(own, h.bone, out var t) && Rows(h, knots.Length)) hs.Add((t, h));
        if (hs.Count == 0) return null;
        return new Leg { Hip = hip, Knee = knee, Foot = foot, Rest = Bend(hip, knee, foot), Knots = knots, Helpers = hs.ToArray() };
    }

    /// 每帧（腿 IK 摆完之后）：这条腿的膝弯（减静止时的）夹在表的范围里，插值写辅助骨的本地 TRS
    internal static void Apply(Leg[] legs)
    {
        if (legs == null) return;
        foreach (var leg in legs)
        {
            if (leg.Hip == null || leg.Knee == null || leg.Foot == null) continue;
            var k = leg.Knots;
            float th = Math.Clamp(Bend(leg.Hip, leg.Knee, leg.Foot) - leg.Rest, k[0], k[k.Length - 1]);
            int i = 0;
            while (i < k.Length - 2 && th > k[i + 1]) i++;
            float t = (th - k[i]) / (k[i + 1] - k[i]);
            foreach (var (bone, def) in leg.Helpers)
            {
                if (bone == null) continue;
                bone.localPosition = Lerp(def.pos[i], def.pos[i + 1], t);
                bone.localRotation = Nlerp(def.rot[i], def.rot[i + 1], t);
                bone.localScale = Lerp(def.scale[i], def.scale[i + 1], t);
            }
        }
    }

    /// 膝弯（度）= 大腿根→膝 和 膝→脚 的夹角（只用骨的位置，纯 C# 算）
    static float Bend(Transform hip, Transform knee, Transform foot)
    {
        Vector3 u = knee.position - hip.position, v = foot.position - knee.position;
        float c = (u.x * v.x + u.y * v.y + u.z * v.z) / Math.Max(u.magnitude * v.magnitude, 1e-6f);
        return MathF.Acos(Math.Clamp(c, -1f, 1f)) * (180f / MathF.PI);
    }

    static Vector3 Lerp(float[] a, float[] b, float t) => new(a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t);

    /// 两档之间的旋转：同半球线性插值再归一（档距 5°，和球面插值差不出来）
    static Quaternion Nlerp(float[] a, float[] b, float t)
    {
        float s = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3] < 0f ? -1f : 1f;
        float x = a[0] + (s * b[0] - a[0]) * t, y = a[1] + (s * b[1] - a[1]) * t, z = a[2] + (s * b[2] - a[2]) * t, w = a[3] + (s * b[3] - a[3]) * t;
        float n = MathF.Sqrt(x * x + y * y + z * z + w * w);
        return n > 1e-6f ? new Quaternion(x / n, y / n, z / n, w / n) : new Quaternion(a[0], a[1], a[2], a[3]);
    }

    /// 这个包的表（第一次用时读；没有文件 = null）
    static TableDef Table(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (tables.TryGetValue(key, out var table)) return table;
        var path = Path.Combine(dir ?? "", key + ".json");
        try
        {
            if (File.Exists(path)) table = JsonSerializer.Deserialize<TableDef>(File.ReadAllText(path), Options);
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: could not read {path}, knee helper bones of this outfit stay still: {e.Message}");
        }
        return tables[key] = table;
    }

    static bool Rows(HelperDef h, int n) => h.pos?.Length == n && h.rot?.Length == n && h.scale?.Length == n
                                            && Array.TrueForAll(h.pos, r => r?.Length == 3) && Array.TrueForAll(h.rot, r => r?.Length == 4)
                                            && Array.TrueForAll(h.scale, r => r?.Length == 3);

    static bool Get(Dictionary<string, Transform> map, string name, out Transform t)
    {
        t = null;
        return name != null && map.TryGetValue(name, out t) && t != null;
    }
}
