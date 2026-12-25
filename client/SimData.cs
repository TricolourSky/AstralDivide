using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AstralDivide.Client;

// 物理的配置 sim\<模型>.json。长度都是 PMX 单位，用的时候乘「米 / 单位」。
// 不碰游戏，可以单独拿出来测。

/// 一套服装的新物理配置
sealed class SimFile
{
    public Dictionary<string, SimPartDef> parts { get; set; }   // 部位（head / upper / …）→ 这个部位的链
    public List<SimColDef> colliders { get; set; }              // 身体碰撞体（整套共用）

    static readonly JsonSerializerOptions Options = new() { IncludeFields = true, PropertyNameCaseInsensitive = true };

    /// 读一个配置文件；读不出来抛异常（调用方报一次）
    internal static SimFile Read(string path)
    {
        var f = JsonSerializer.Deserialize<SimFile>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("empty");
        f.parts ??= new(StringComparer.OrdinalIgnoreCase);
        f.colliders ??= new();
        return f;
    }
}

/// 一个部位：链、拟合用的点、手感、只跟位置的骨
sealed class SimPartDef
{
    public List<SimChainDef> chains { get; set; }
    public SimFitDef fit { get; set; }
    [JsonPropertyName("params")] public SimParams Params { get; set; }
    public List<SimDriveDef> drive { get; set; }    // 按顺序挪（先父后子）；KeepProp 摆完骨后做
    public SimMeshDef mesh { get; set; }            // 衣服互穿：里层把外层顶在外面的网格采样点（只改显示）
}

/// 衣服互穿：链（链根名）、每条链静止框架的参考链 / 末节、缝 / 表格 / 高度范围（米、度）、两层采样点
sealed class SimMeshDef
{
    public string[] chains { get; set; }
    [JsonPropertyName("ref")] public int[] Ref { get; set; }
    public int[] tip { get; set; }
    public float gap { get; set; }
    public float[] cell { get; set; }           // [方位格（度）, 高格（米）]
    public float[] band { get; set; }           // [骨盆上最低, 最高]（米）
    public List<SimMeshLayerDef> layers { get; set; }
    public string[] pivot { get; set; }         // 挂点能整片转开的链（链根名，要在 chains 里、顶层链；没写 = 不转）
    public float pivotMax { get; set; }         // 最多转几度
    public float? center { get; set; }          // 从竖轴上这个高度（骨盆上，米）那一点往四面推（cell / band 的「高」改成仰角，度）；没写 = 从竖轴水平往外推
    public float[] gate { get; set; }           // 大腿抬到几度开始做这一遍、几度全做；没写 = 一直做
    public int reps { get; set; }               // 这一遍「量 → 让」最多来回几次（0 / 1 = 一次）
    public bool shareInner { get; set; }        // 第一遍的里层这一遍也当里层，直接用算好的（cell / band 要和第一遍一样）
    public int? bendBy { get; set; }            // 从胸口中心量里外：chains 里第几条链的挂点（胸口）往上 bendUp 米；它以下按竖轴水平量、以上往四面量（弯腰时上半身不在胯的竖轴上），band 的高从它算；没写 = 胯上一根直的轴
    public float bendUp { get; set; }
    public bool bendHip { get; set; }           // 胸口以下按身体中线量（胸口 → 胯，胯以下竖直）；没写 = 从胸口竖直往下
    public int[] cols { get; set; }             // 几根胶囊（上臂）也当里层：碰撞体的下标；colR = 每个外层点要离胶囊的轴多远（米；= 胶囊粗细 + 缝，静止时本来就比这近的按静止时那么近）
    public float[] colR { get; set; }
    public float[][] colEnds { get; set; }      // 每根胶囊两头静止时在哪：[家链, 框架里的 x, y, z]（写法同采样点），两条一根
    public int[][] free { get; set; }           // 只有一节骨的链里能整片挪开的（chains 的下标，一组 = 一块）：被胶囊顶着时整块抬起来 + 转，不只绕链根转；没写 = 没有
    public float[][] follow { get; set; }       // 链根跟着某一块一起挪的链：[chains 的下标, 第几块, 跟几成]（短披肩接在肩头那块上，那块抬起来它也得抬，不然底下那层从它中间冒出来）
    public float rootSoft { get; set; }         // 外层的链离链根这么多米以内少让（从 0 渐变到全让）：长发贴着头的那一截别被顶出一个包；没写 = 都全让
    public int[] near { get; set; }             // 里层这几个点（下标）贴着外层的根（兜帽 × 长发）：不按 rootSoft 打折，可是允许陷进去 nearSlack 米再让（头发有厚度，陷进去一截外面看不见）；没写 = 没有
    public float nearSlack { get; set; }
    public float[] nearBy { get; set; }         // 每条链（chains 的顺序）让 near 几成；没写 = 都全让
    public bool layUp { get; set; }             // 外层是趴下时铺在背上的长发（SimParams.lay）：铺着的时候改成往上量、往上让
    public float easeIn { get; set; }           // 让出去 / 收回来的平滑时间（秒）；easeOut 没写 = 立刻让、0.03 秒收
    public float easeOut { get; set; }
    public float maxGain { get; set; }          // 一个点要让的量分给节点时最多放大几倍（没写 = 4）
    public int[] tie { get; set; }              // [甲, 乙]：这两条链（chains 下标）画出来时同一节不许比站好时离得更远（大衣背后的开衩：两片各自被顶开就露出一条缝）
    public bool restBody { get; set; }          // 静止形状按衣服自己的静止骨架摆（进图那一刻人已经弯着腰端枪，照那一刻摆会把「本来就露着的」算多）；没写 = 照换装那一刻
    public SimMeshDef next { get; set; }        // 接着做的下一遍（W：裙子顶衬衫 → 还露着的往上翻 → 裙子 + 让过的衬衫顶外套）；没写 = 只有这一遍
}

/// 一层采样点：level 0 = 里层、1 = 外层；每点 [家链, 框架里 x, y, z, (链, 节（-1 = 挂点）, 权重) × 最多 4]
sealed class SimMeshLayerDef
{
    public int level { get; set; }
    public float[][] pts { get; set; }
}

/// 一条链：骨（链根在前）、挂点、分叉时的父骨、每节碰哪些碰撞体 [下标, 这一节自己留多粗（PMX 单位）(, PMX 站姿时离四肢碰撞体骨线多远)]、这条链和部位那组不一样的手感、
/// 末端的虚拟点（PMX 坐标；只有一节骨的部位用它凑出一段，比如胸）、原形跟着哪几根身体骨转一部分（裙子跟大腿）
sealed class SimChainDef
{
    public string[] bones { get; set; }
    public string attach { get; set; }
    public string parent { get; set; }
    public float[][][] hits { get; set; }
    [JsonPropertyName("params")] public Dictionary<string, float> Own { get; set; }
    public float[] tip { get; set; }
    public List<SimFollowDef> follow { get; set; }
    public string[] links { get; set; }         // 横着连：网格上挨着的链（链根骨名），相邻同一节不许比站好时多拉开 linkSlack 成
    public List<SimLayerDef> layer { get; set; }    // 里层顶外层：这几节要待在哪两条里层链外面
    public float[][] plate { get; set; }        // 32 克莱妲披风：和横着连的邻居之间那片布也碰这些碰撞体 [下标, 采样点多粗（PMX 单位）]
    public float[] plateEdge { get; set; }      // 每节的布越过中线往「离邻居那边」伸多宽（PMX 单位；第 0 个不用），外沿也取点碰 plate 里的碰撞体

    internal const string TipName = "(tip)";
    internal bool HasTip => tip != null && tip.Length >= 3;
    /// 算物理用的节名：骨 + 末端虚拟点（有的话）
    internal string[] Nodes
    {
        get
        {
            if (!HasTip || bones == null) return bones;
            var a = new string[bones.Length + 1];
            Array.Copy(bones, a, bones.Length);
            a[bones.Length] = TipName;
            return a;
        }
    }
}

/// 里层顶外层：外层链第 node 节夹在里层链 a / b（链根骨名，挂胯）之间（a 占 w），PMX 站姿时离它们 ga / gb（PMX 单位，沿各自往外的水平方向）
sealed class SimLayerDef
{
    public int node { get; set; }
    public string a { get; set; }
    public string b { get; set; }
    public float w { get; set; }
    public float ga { get; set; }
    public float gb { get; set; }
    public int radial { get; set; }     // 1 = 按方位比半径（ga = gb = PMX 站姿时外层这一节比里层在它方位上的半径多多少）
}

/// 裙子跟大腿：这条链的原形跟着 bone（塔科夫身体骨）「相对挂点比静止时多转的」转 w 那么多（0～1）
sealed class SimFollowDef
{
    public string bone { get; set; }
    public float w { get; set; }
}

/// 骨只跟位置：bone 每帧从原处往「钉在 to 上时的位置」挪 w 成（0～1），朝向不动
sealed class SimDriveDef
{
    public string bone { get; set; }
    public string to { get; set; }
    public float w { get; set; }
}

/// 一个碰撞体：胶囊有 pmxA / pmxB / radius（PMX 坐标）；四肢胶囊另有 from / to / t0 / t1（放在那一段的比例上）；
/// 盒子（shape = box，衣服自带的部件）有 pmxC / pmxHalf / pmxQ（PMX 里的中心、半边长、朝向）。都挂在 bone 那根身体骨上
sealed class SimColDef
{
    public string name { get; set; }
    public string bone { get; set; }
    public string shape { get; set; }
    public int group { get; set; }
    public int mask { get; set; }
    public float radius { get; set; }
    public float[] pmxA { get; set; }
    public float[] pmxB { get; set; }
    public float[] pmxC { get; set; }
    public float[] pmxHalf { get; set; }
    public float[] pmxQ { get; set; }
    public string from { get; set; }
    public string to { get; set; }
    public float t0 { get; set; }
    public float t1 { get; set; }
    public bool soft { get; set; }      // 软的：只给裙子模式的链定原形（搭在它外面），不推物理的点（硬推的话人快速转身时像桨板一样把长发扇起来）

    internal bool Limb => !string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to);
    internal bool Box => string.Equals(shape, "box", StringComparison.OrdinalIgnoreCase) && pmxC != null && pmxHalf != null;
}

/// 拟合用的点：头发骨在 PMX 里的位置
sealed class SimFitDef
{
    public string[] bones { get; set; }
    public float[][] pmx { get; set; }
}

/// 配置 → 计算核心的对象（骨和碰撞体的位置由调用的那边去配）
static class SimBuild
{
    /// 建这个部位的链（父链排在分叉前面）：碰撞表（每节粗细 × scale 换成米）、手感。名单里找不到父骨的分叉当顶层链
    internal static List<(SimChainDef Def, SimChain Chain)> Chains(SimPartDef part, float scale, SimParams p)
    {
        var made = new List<(SimChainDef, SimChain)>();
        var todo = new List<SimChainDef>(part.chains ?? new());
        todo.RemoveAll(d => d?.bones == null || d.Nodes.Length < 2);
        for (int round = 0; round < 8 && todo.Count > 0; round++)
            for (int k = 0; k < todo.Count; k++)
            {
                SimChainDef d = todo[k];
                SimChain parent = null;
                int at = -1;
                if (!string.IsNullOrEmpty(d.parent) && !Find(made, d.parent, out parent, out at) && round < 7) continue;
                SimChain c = Make(d, scale, p);
                if (parent != null) { c.Parent = parent; c.ParentAt = at; parent.HasKids = true; }
                made.Add((d, c));
                todo.RemoveAt(k--);
            }
        Link(made);
        return made;
    }

    /// 横着连：links 里的链根名 → 同一部位的链（找不到的留 null = 不连）
    static void Link(List<(SimChainDef Def, SimChain Chain)> made)
    {
        var byRoot = new Dictionary<string, SimChain>();
        foreach ((SimChainDef d, SimChain c) in made) byRoot.TryAdd(d.bones[0], c);
        foreach ((SimChainDef d, SimChain c) in made)
        {
            if (d.links == null || d.links.Length == 0) continue;
            c.Links = new SimChain[d.links.Length];
            for (int k = 0; k < d.links.Length; k++)
                c.Links[k] = d.links[k] != null && byRoot.TryGetValue(d.links[k], out SimChain o) && o != c ? o : null;
        }
    }

    /// 横着连：所有链都按这一刻的姿势量完形状（Init）以后，量相邻两条同一节的距离当「站好时的间距」；没量成的邻居（没建起来）去掉
    internal static void MeasureLinks(IEnumerable<SimChain> chains)
    {
        foreach (SimChain c in chains)
        {
            if (c.Links == null) continue;
            c.LinkL0 = new float[c.Links.Length][];
            for (int k = 0; k < c.Links.Length; k++)
            {
                SimChain o = c.Links[k];
                if (o == null || !o.Ready || !c.Ready) { c.Links[k] = null; continue; }
                int n = Math.Min(c.N, o.N);
                c.LinkL0[k] = new float[n];
                for (int i = 0; i < n; i++) c.LinkL0[k][i] = (c.X[i] - o.X[i]).Length();
            }
        }
    }

    /// 衣服互穿：配置里的 mesh → SimMesh（链按链根名在 chains 里找；下标 / 节号越界、层不全 = null，不做）
    internal static SimMesh Mesh(SimMeshDef d, IList<SimChain> chains)
    {
        if (d?.chains == null || d.Ref == null || d.tip == null || d.layers == null || d.cell == null || d.cell.Length < 2 || d.band == null || d.band.Length < 2) return null;
        int n = d.chains.Length;
        if (d.Ref.Length != n || d.tip.Length != n) return null;
        var m = new SimMesh { Chains = new SimChain[n], Ref = d.Ref, Tip = d.tip, Gap = MathF.Max(0f, d.gap), CellAz = d.cell[0], CellH = d.cell[1], BandLo = d.band[0], BandHi = d.band[1] };
        for (int k = 0; k < n; k++)
        {
            foreach (SimChain c in chains) if (c.Names[0] == d.chains[k]) { m.Chains[k] = c; break; }
            if (m.Chains[k] == null || d.Ref[k] < 0 || d.Ref[k] >= n || d.tip[k] <= 0 || d.tip[k] >= m.Chains[k].N) return null;
        }
        foreach (SimMeshLayerDef l in d.layers)
        {
            SimMesh.Layer L = MeshLayer(l, m.Chains);
            if (L == null) return null;
            if (l.level == 0) m.Inner = L; else m.Outer = L;
        }
        if (d.pivot != null && d.pivotMax > 0f)      // 能转的链（名字对不上 / 是分叉的就不转）
        {
            var piv = new List<int>();
            foreach (string name in d.pivot)
            {
                int k = Array.IndexOf(d.chains, name);
                if (k >= 0 && m.Chains[k].Parent == null && !piv.Contains(k)) piv.Add(k);
            }
            if (piv.Count > 0) { m.Pivot = piv.ToArray(); m.PivotMax = Math.Min(d.pivotMax, 80f); }
        }
        if (d.center is float ct) { m.Sphere = true; m.Center = ct; }
        if (d.gate is { Length: 2 } gt) { m.GateLo = gt[0]; m.GateHi = gt[1]; }
        m.Reps = Math.Clamp(d.reps, 1, 4);
        m.ShareInner = d.shareInner; m.BendBy = d.bendBy is int bb && bb >= 0 && bb < n ? bb : -1; m.BendUp = d.bendUp; if (d.tie is { Length: 2 } ti && ti[0] >= 0 && ti[1] >= 0 && ti[0] < n && ti[1] < n && m.Chains[ti[0]].N == m.Chains[ti[1]].N) m.Tie = ti; m.RestBody = d.restBody; if (d.maxGain > 0f) m.Gain = d.maxGain; m.BendHip = d.bendHip; m.LayUp = d.layUp; m.RootSoft = MathF.Max(0f, d.rootSoft); m.Near = d.near; m.NearSlack = d.nearSlack; m.NearBy = d.nearBy; m.ColIdx = d.cols; m.ColR = d.colR; m.ColEnds = d.colEnds; m.Free = d.free; m.Follow = d.follow; m.EaseIn = MathF.Max(0f, d.easeIn); m.EaseOut = MathF.Max(0f, d.easeOut);
        if (m.Inner == null || m.Outer == null) return null;
        m.Next = Mesh(d.next, chains);          // 三层：下一遍（配置不对 = null，只做这一遍）
        if (m.Next != null) m.Next.Prev = m;
        return m;
    }

    static SimMesh.Layer MeshLayer(SimMeshLayerDef l, SimChain[] chains)
    {
        int n = l?.pts?.Length ?? 0;
        if (n == 0) return null;
        var L = new SimMesh.Layer { N = n, Home = new int[n], Comp = new System.Numerics.Vector3[n], BC = new int[n * 4], BN = new int[n * 4], BW = new float[n * 4] };
        Array.Fill(L.BC, -1);
        for (int s = 0; s < n; s++)
        {
            float[] p = l.pts[s];
            if (p == null || p.Length < 7) return null;
            L.Home[s] = (int)p[0];
            if (L.Home[s] < 0 || L.Home[s] >= chains.Length) return null;
            L.Comp[s] = new System.Numerics.Vector3(p[1], p[2], p[3]);
            for (int e = 0; e < 4 && 4 + e * 3 + 2 < p.Length; e++)
            {
                int k = (int)p[4 + e * 3], node = (int)p[5 + e * 3];
                if (k < 0 || k >= chains.Length || node >= chains[k].N || (node < 0 && chains[k].Parent != null)) return null;
                L.BC[s * 4 + e] = k; L.BN[s * 4 + e] = node; L.BW[s * 4 + e] = p[6 + e * 3];
            }
        }
        return L;
    }

    static bool Find(List<(SimChainDef, SimChain)> made, string bone, out SimChain chain, out int at)
    {
        foreach ((SimChainDef d, SimChain c) in made)
        {
            at = Array.IndexOf(d.bones, bone);
            if (at < 0) continue;
            chain = c;
            return true;
        }
        chain = null;
        at = -1;
        return false;
    }

    /// 部位那组手感盖上这条链自己写的几项（不认识的跳过）
    static SimParams Own(SimParams p, Dictionary<string, float> own)
    {
        SimParams q = p.Copy();
        if (own == null || own.Count == 0) return q;
        foreach (var kv in own)
            if (typeof(SimParams).GetField(kv.Key) is { } f && f.FieldType == typeof(float)) f.SetValue(q, kv.Value);
        q.Clamp();
        return q;
    }

    static SimChain Make(SimChainDef d, float scale, SimParams p)
    {
        var c = new SimChain(d.Nodes) { P = Own(p, d.Own) };
        for (int i = 0; i < c.N; i++)
        {
            float[][] row = d.hits != null && i < d.hits.Length ? d.hits[i] : null;
            if (row == null || i == 0) continue;
            c.Hit[i] = new int[row.Length];
            c.HitR[i] = new float[row.Length];
            c.HitBind[i] = new float[row.Length];
            for (int k = 0; k < row.Length; k++)
            {
                c.Hit[i][k] = row[k] != null && row[k].Length >= 2 ? (int)row[k][0] : -1;
                c.HitR[i][k] = row[k] != null && row[k].Length >= 2 ? row[k][1] * scale : 0f;
                c.HitBind[i][k] = row[k] != null && row[k].Length >= 3 ? row[k][2] * scale : 0f;     // 第三个数：PMX 站姿时离四肢碰撞体骨线多远
            }
        }
        Layer(c, d, scale);
        Plate(c, d, scale);
        return c;
    }

    /// 32 克莱妲披风：配置里的 plate → 碰撞体下标、采样点粗细（米）；没写 = null（不做）
    static void Plate(SimChain c, SimChainDef d, float scale)
    {
        if (d.plate == null || d.plate.Length == 0) return;
        var cols = new List<int>();
        var rs = new List<float>();
        foreach (float[] e in d.plate)
        {
            if (e == null || e.Length < 2 || e[1] <= 0f) continue;
            cols.Add((int)e[0]);
            rs.Add(e[1] * scale);
        }
        if (cols.Count == 0) return;
        c.PlateCol = cols.ToArray();
        c.PlateR = rs.ToArray();
        if (d.plateEdge == null) return;
        c.PlateEdge = new float[c.N];
        for (int i = 1; i < c.N && i < d.plateEdge.Length; i++) c.PlateEdge[i] = MathF.Max(0f, d.plateEdge[i]) * scale;
    }

    /// 里层顶外层：配置里的 layer → 每节一格（名字先记着，ResolveLayers 再找成链；距离换成米）
    static void Layer(SimChain c, SimChainDef d, float scale)
    {
        if (d.layer == null || d.layer.Count == 0) return;
        c.LayerA = new SimChain[c.N]; c.LayerB = new SimChain[c.N];
        c.LayerAName = new string[c.N]; c.LayerBName = new string[c.N];
        c.LayerW = new float[c.N]; c.LayerGa = new float[c.N]; c.LayerGb = new float[c.N];
        foreach (SimLayerDef e in d.layer)
        {
            if (e == null || e.node < 1 || e.node >= c.N) continue;
            c.LayerAName[e.node] = e.a;
            c.LayerBName[e.node] = e.b;
            c.LayerW[e.node] = Math.Clamp(e.w, 0f, 1f);
            c.LayerGa[e.node] = MathF.Max(0f, e.ga) * scale;
            c.LayerGb[e.node] = MathF.Max(0f, e.gb) * scale;
            if (e.radial != 0) c.LayerRadial = true;
        }
    }

    /// 里层顶外层：外层链按名字在 pool（同一副骨架上所有部位的链）里找里层链；找到的里层链开始每小步记胯局部坐标。找不到的那格 = 不管
    internal static void ResolveLayers(IEnumerable<SimChain> outers, IEnumerable<SimChain> pool)
    {
        var byRoot = new Dictionary<string, SimChain>();
        foreach (SimChain s in pool) byRoot.TryAdd(s.Names[0], s);
        foreach (SimChain c in outers)
        {
            if (c.LayerAName == null) continue;
            for (int i = 1; i < c.N; i++)
            {
                c.LayerA[i] = Inner(byRoot, c.LayerAName[i]);
                c.LayerB[i] = Inner(byRoot, c.LayerBName[i]);
            }
        }
    }

    static SimChain Inner(Dictionary<string, SimChain> byRoot, string name)
    {
        if (string.IsNullOrEmpty(name) || !byRoot.TryGetValue(name, out SimChain s)) return null;
        s.PelLocal ??= new System.Numerics.Vector3[s.N];
        return s;
    }

    /// 碰撞表里的下标都要在碰撞体名单里（多出来的当作不碰）
    internal static void CheckHits(SimChain c, int cols)
    {
        for (int i = 1; i < c.N; i++)
            for (int k = 0; k < c.Hit[i].Length; k++)
                if (c.Hit[i][k] < 0 || c.Hit[i][k] >= cols) { c.Hit[i][k] = 0; c.HitR[i][k] = 0f; }
        for (int k = 0; c.PlateCol != null && k < c.PlateCol.Length; k++)
            if (c.PlateCol[k] < 0 || c.PlateCol[k] >= cols) { c.PlateCol[k] = 0; c.PlateR[k] = 0f; }
    }
}
