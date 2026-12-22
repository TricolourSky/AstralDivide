using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AstralDivide.Client;

/// 少前 2 的脸：平时循环 face 文件里的待机脸（整备室待机），文件里有开心 / 害羞段的隔 12～25 秒随机来一段（开始 → 持续两遍 → 结束），
/// 眨眼也用少前 2 的（闭眼那两个形变 + 0.4 秒那条曲线），隔 2.5～6 秒随机一次。菜单里整张脸归它；战局 / 藏身处里它是 RaidMix 的「平时那张」。
/// 数据 face\<模型>.json：少前 2 形变 → 我们 PMX 表情名 + 比例（逐顶点比出来的）、每段动画的形变曲线（30 帧 / 秒）、眨眼曲线。
/// ⚠️ 这里只算「每个表情键该是多少」、不碰 Unity（写键在 MmdBlink），可以单独拿出来测。
sealed class GF2FaceFile
{
    public string model { get; set; }
    public Dictionary<string, GF2FaceMap> map { get; set; }
    public Dictionary<string, GF2FaceClip> clips { get; set; }
    public GF2FaceBlink blink { get; set; }

    static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    static readonly Dictionary<string, GF2FaceFile> files = new(StringComparer.OrdinalIgnoreCase);

    /// 读 face 文件夹里每套的表情数据（文件名 = 模型名）；读不了的跳过，记进 unreadable（「文件名 (原因)」，分号隔开；都读得了 = null）
    internal static string Load(string dir, out string unreadable)
    {
        unreadable = null;
        if (!Directory.Exists(dir)) return "no face folder";
        var bad = new List<string>();
        foreach (string file in Directory.GetFiles(dir, "*.json"))
        {
            try { files[Path.GetFileNameWithoutExtension(file)] = Read(file); }
            catch (Exception e) { bad.Add($"{Path.GetFileName(file)} ({e.Message})"); }
        }
        if (bad.Count > 0) unreadable = string.Join("; ", bad);
        return $"{files.Count} loaded ({string.Join(", ", files.Keys)})";
    }

    /// 读一个文件：坏的对照项 / 段挑出去；挑完缺待机脸 / 对照表 / 眨眼曲线的算读不了（坏数据别连累眨眼）
    internal static GF2FaceFile Read(string path)
    {
        var f = JsonSerializer.Deserialize<GF2FaceFile>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("empty");
        var bad = new List<string>();
        foreach (KeyValuePair<string, GF2FaceMap> kv in f.map ?? new())
            if (kv.Value == null || string.IsNullOrEmpty(kv.Value.morph) || !float.IsFinite(kv.Value.k)) bad.Add(kv.Key);
        foreach (string k in bad) f.map.Remove(k);
        bad.Clear();
        foreach (KeyValuePair<string, GF2FaceClip> kv in f.clips ?? new())
            if (kv.Value == null || !float.IsFinite(kv.Value.dur) || !float.IsFinite(kv.Value.fps)) bad.Add(kv.Key);
        foreach (string k in bad) f.clips.Remove(k);
        if (f.map == null || f.map.Count == 0 || f.clips == null || !f.clips.ContainsKey(GF2Face.Idle)
            || f.blink?.curve == null || f.blink.curve.Length == 0 || !(f.blink.fps > 0f))
            throw new InvalidDataException("needs map, clips with " + GF2Face.Idle + " and a blink curve");
        return f;
    }

    /// 这套（模型名）的表情数据；没有 = null
    internal static GF2FaceFile Of(string model) => model != null && files.TryGetValue(model, out GF2FaceFile f) ? f : null;

    const float ClosedEyes = 50f;       // 待机脸里闭眼那几路平均到这么多 = 这个角色平时闭着眼（克莱妲 85）

    /// 平时闭着眼的角色：待机脸里眼睛那几路（Eyes_*）的平均值换成我们的表情键和值；平时睁着眼返回 false
    internal bool RestEyes(out string[] keys, out float[] values)
    {
        keys = null;
        values = null;
        if (clips == null || map == null || !clips.TryGetValue(GF2Face.Idle, out GF2FaceClip idle) || idle?.curves == null) return false;
        var sum = new Dictionary<string, float>();
        float closed = 0f;
        foreach (KeyValuePair<string, float[]> kv in idle.curves)
        {
            if (kv.Value == null || kv.Value.Length == 0 || !kv.Key.StartsWith("Eyes_", StringComparison.Ordinal)) continue;
            float avg = 0f;
            foreach (float x in kv.Value) avg += x / kv.Value.Length;
            if (!float.IsFinite(avg)) continue;
            if (kv.Key.StartsWith("Eyes_Close_", StringComparison.Ordinal)) closed = MathF.Max(closed, avg);
            if (!map.TryGetValue(kv.Key, out GF2FaceMap m)) continue;
            sum[m.morph] = (sum.TryGetValue(m.morph, out float had) ? had : 0f) + avg * m.k;
        }
        if (closed < ClosedEyes || sum.Count == 0) return false;
        keys = new string[sum.Count];
        values = new float[sum.Count];
        int i = 0;
        foreach (KeyValuePair<string, float> kv in sum)
        {
            keys[i] = kv.Key;
            values[i++] = Math.Clamp(kv.Value, 0f, 100f);
        }
        return true;
    }
}

sealed class GF2FaceMap
{
    public string morph { get; set; }
    public float k { get; set; }
}

sealed class GF2FaceClip
{
    public float dur { get; set; }
    public float fps { get; set; }
    public Dictionary<string, float[]> curves { get; set; }
}

sealed class GF2FaceBlink
{
    public float fps { get; set; }
    public float[] curve { get; set; }
}

/// 一张脸的少前 2 表情：每帧算出每个 MMD 表情键该是多少（Weights，0～100）
sealed class GF2Face
{
    internal const string Idle = "Idle_0_Loop";
    static readonly string[] Moods = { "Happy", "Shy" };                     // 平时待机，隔一会儿来一段开心 / 害羞
    static readonly string[] BlinkShapes = { "Eyes_Close_Down_Right", "Eyes_Close_Down_Left" };
    static readonly string[] SmileShapes = { "Eyes_Close_Up_Right", "Eyes_Close_Up_Left" };   // 笑眯眼：眯到一大半时不插随机眨眼（MMD 两种闭眼叠满眼皮会穿插）
    const float MoodGapMin = 12f, MoodGapMax = 25f, Fade = 0.25f, BlinkGapMin = 2.5f, BlinkGapMax = 6f, BusyLid = 30f, BusySmile = 60f;

    public readonly string[] Morphs;            // 要写的 MMD 表情键（去重）
    public readonly float[] Weights;            // 这一帧每个键的值
    internal bool AllowBlink = true;            // 准不准开始一次随机眨眼（战局里受伤时 RaidMix 关掉、让给伤情那套；正在眨的那下照样眨完）
    readonly int[] morphOf;                     // 少前 2 形变（通道）→ 第几个键
    readonly float[] kOf;                       // 通道 → 比例
    readonly int[] blinkCh, smileCh;            // 眨眼 / 笑眯眼那两个通道（没对照上的 = -1）
    readonly Dictionary<string, (float dur, float fps, float[][] ch)> clips = new();
    readonly float[] blink, value, from;
    readonly float blinkFps;
    readonly Queue<string> queue = new();
    readonly Random rng;
    string clip = Idle;
    float clock, t, fade = 1f, nextMood, nextBlink, blinkT = -1f;

    internal GF2Face(GF2FaceFile file, int seed)
    {
        var channels = new List<string>(file.map.Keys);
        var morphs = new List<string>();
        morphOf = new int[channels.Count];
        kOf = new float[channels.Count];
        for (int c = 0; c < channels.Count; c++)
        {
            GF2FaceMap m = file.map[channels[c]];
            int at = morphs.IndexOf(m.morph);
            if (at < 0) { at = morphs.Count; morphs.Add(m.morph); }
            morphOf[c] = at;
            kOf[c] = m.k;
        }
        Morphs = morphs.ToArray();
        Weights = new float[Morphs.Length];
        value = new float[channels.Count];
        from = new float[channels.Count];
        blinkCh = Array.ConvertAll(BlinkShapes, s => channels.IndexOf(s));
        smileCh = Array.ConvertAll(SmileShapes, s => channels.IndexOf(s));
        foreach (KeyValuePair<string, GF2FaceClip> kv in file.clips) clips[kv.Key] = Bake(kv.Value, channels);
        blink = file.blink.curve;
        blinkFps = file.blink.fps;
        rng = new Random(seed);
        nextMood = Between(MoodGapMin, MoodGapMax);
        nextBlink = Between(BlinkGapMin, BlinkGapMax);
    }

    /// 一段动画的曲线按通道排好（没有的通道 = null = 一直 0）
    static (float, float, float[][]) Bake(GF2FaceClip c, List<string> channels)
    {
        var ch = new float[channels.Count][];
        for (int i = 0; i < channels.Count; i++)
            if (c.curves != null && c.curves.TryGetValue(channels[i], out float[] v) && v != null && v.Length > 0) ch[i] = v;
        return (MathF.Max(c.dur, 0.05f), c.fps > 0f ? c.fps : 30f, ch);
    }

    /// a～b 之间随机取一个数
    float Between(float a, float b) => a + (b - a) * (float)rng.NextDouble();

    /// 往前走 dt 秒，算好 Weights
    internal void Tick(float dt)
    {
        dt = Math.Clamp(dt, 0f, 0.25f);
        clock += dt;
        t += dt;
        PlanMood();
        if (t >= clips[clip].dur) Next();
        fade = MathF.Min(1f, fade + dt / Fade);
        float s = fade * fade * (3f - 2f * fade);
        var (_, fps, ch) = clips[clip];
        for (int c = 0; c < value.Length; c++) value[c] = from[c] + (Sample(ch[c], fps, t) - from[c]) * s;
        Blink(dt);
        Array.Clear(Weights);
        for (int c = 0; c < value.Length; c++) Weights[morphOf[c]] += value[c] * kOf[c];
        for (int i = 0; i < Weights.Length; i++) Weights[i] = Math.Clamp(Weights[i], 0f, 100f);
    }

    /// 到点了、正在待机、还没排：排一段开心 / 害羞（开始 → 持续两遍 → 结束；缺哪段跳过）
    void PlanMood()
    {
        if (clock < nextMood || clip != Idle || queue.Count > 0) return;
        nextMood = clock + Between(MoodGapMin, MoodGapMax);
        string mood = Moods[rng.Next(Moods.Length)];
        foreach (string part in new[] { "_0_Start", "_0_Loop", "_0_Loop", "_0_End" })
            if (clips.ContainsKey(mood + part)) queue.Enqueue(mood + part);
    }

    /// 这段放完：接排好的下一段（没有就回待机），从现在的样子 0.25 秒淡过去
    void Next()
    {
        t -= clips[clip].dur;
        clip = queue.Count > 0 ? queue.Dequeue() : Idle;
        if (t >= clips[clip].dur) t = 0f;                // 新的这段比剩下的时间还短：从头放，别被下一帧直接跳过
        Array.Copy(value, from, value.Length);
        fade = 0f;
    }

    /// 一条曲线在 t 秒的值（线性插值；超出两端取端点）
    static float Sample(float[] v, float fps, float t)
    {
        if (v == null) return 0f;
        float f = MathF.Max(0f, t * fps);
        int i = (int)f;
        if (i >= v.Length - 1) return v[^1];
        return v[i] + (v[i + 1] - v[i]) * (f - i);
    }

    /// 少前 2 的眨眼：到点了、准眨、动画里这会儿没在闭眼也没笑眯眼就眨一下（闭眼那两个通道取大的），否则往后推半秒
    void Blink(float dt)
    {
        if (blinkT < 0f && clock >= nextBlink)
        {
            if (AllowBlink && Max(blinkCh) < BusyLid && Max(smileCh) < BusySmile) blinkT = 0f;
            else nextBlink = clock + 0.5f;
        }
        if (blinkT < 0f) return;
        float b = Sample(blink, blinkFps, blinkT);
        foreach (int c in blinkCh)
            if (c >= 0) value[c] = MathF.Max(value[c], b);
        blinkT += dt;
        if (blinkT * blinkFps < blink.Length) return;
        blinkT = -1f;
        nextBlink = clock + Between(BlinkGapMin, BlinkGapMax);
    }

    /// 这几个通道现在最大是多少
    float Max(int[] ch)
    {
        float m = 0f;
        foreach (int c in ch)
            if (c >= 0) m = MathF.Max(m, value[c]);
        return m;
    }

    /// 现在在放哪段、过了几秒（调试看）
    internal string State => $"{clip} {t:0.00}s, queue {queue.Count}, blink {(blinkT >= 0f ? blinkT.ToString("0.00") : "-")}";
}
