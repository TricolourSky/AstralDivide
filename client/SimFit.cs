using System;
using System.Collections.Generic;
using System.Numerics;

namespace AstralDivide.Client;

/// 新物理用的「PMX 坐标 → 衣服模型静止骨架的世界坐标」刚体拟合（Horn 1987 四元数法 + Umeyama 尺度）：
/// 拿头发骨（PMX 里的位置 ↔ 衣服模型里同名骨的位置，原样搬过去的、是同一块刚体）求一个旋转 + 平移 + 缩放，
/// 躯干上的碰撞体就能精确落位，「1 PMX 单位 = 多少米」也顺带量出来。只给真旋转，不给镜像解。
sealed class SimFit
{
    internal Quaternion Rot = Quaternion.Identity;
    internal Vector3 Move;
    internal float Scale = 1f;
    internal int Count;
    internal float Rms;             // 拟合残差（米）：越小越说明「整块刚性搬运」成立

    internal Vector3 Apply(Vector3 pmx) => Vector3.Transform(pmx, Rot) * Scale + Move;

    internal bool Usable => Count >= 3 && Scale > 1e-4f;

    /// src = PMX 坐标，dst = 衣服模型里的世界坐标，一一对应
    internal static SimFit Solve(List<Vector3> src, List<Vector3> dst)
    {
        var f = new SimFit { Count = Math.Min(src.Count, dst.Count) };
        if (f.Count < 3) return f;
        Vector3 cs = Vector3.Zero, cd = Vector3.Zero;
        for (int i = 0; i < f.Count; i++) { cs += src[i]; cd += dst[i]; }
        cs /= f.Count;
        cd /= f.Count;
        f.Rot = LargestEigenQuat(Correlation(src, dst, cs, cd, f.Count, out float varSrc));
        if (varSrc < 1e-12f) { f.Count = 0; return f; }
        float num = 0f;
        for (int i = 0; i < f.Count; i++) num += Vector3.Dot(dst[i] - cd, Vector3.Transform(src[i] - cs, f.Rot));
        f.Scale = num / varSrc;
        f.Move = cd - Vector3.Transform(cs, f.Rot) * f.Scale;
        double sq = 0.0;
        for (int i = 0; i < f.Count; i++) sq += (f.Apply(src[i]) - dst[i]).LengthSquared();
        f.Rms = MathF.Sqrt((float)(sq / f.Count));
        return f;
    }

    /// 3×3 相关矩阵 S[a][b] = Σ src_a × dst_b；varSrc = 源点云的散度
    static float[,] Correlation(List<Vector3> src, List<Vector3> dst, Vector3 cs, Vector3 cd, int count, out float varSrc)
    {
        var s = new float[3, 3];
        varSrc = 0f;
        for (int i = 0; i < count; i++)
        {
            Vector3 a = src[i] - cs, b = dst[i] - cd;
            varSrc += a.LengthSquared();
            s[0, 0] += a.X * b.X; s[0, 1] += a.X * b.Y; s[0, 2] += a.X * b.Z;
            s[1, 0] += a.Y * b.X; s[1, 1] += a.Y * b.Y; s[1, 2] += a.Y * b.Z;
            s[2, 0] += a.Z * b.X; s[2, 1] += a.Z * b.Y; s[2, 2] += a.Z * b.Z;
        }
        return s;
    }

    /// Horn 的 4×4 对称矩阵最大特征值对应的特征向量 = 所求旋转（Jacobi 求，确定性、不怕退化）
    static Quaternion LargestEigenQuat(float[,] s)
    {
        double[,] n = HornMatrix(s);
        var v = new double[4, 4];
        for (int i = 0; i < 4; i++) v[i, i] = 1.0;
        for (int sweep = 0; sweep < 64 && !(OffDiagonal(n) < 1e-24); sweep++)
            for (int p = 0; p < 4; p++)
                for (int q = p + 1; q < 4; q++)
                    if (!(Math.Abs(n[p, q]) < 1e-30)) Rotate(n, v, p, q);
        int best = 0;
        for (int i = 1; i < 4; i++)
            if (n[i, i] > n[best, best]) best = i;
        var quat = new Quaternion((float)v[1, best], (float)v[2, best], (float)v[3, best], (float)v[0, best]);
        float len = quat.Length();
        return len < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(quat);
    }

    static double[,] HornMatrix(float[,] s)
    {
        var n = new double[4, 4];
        n[0, 0] = s[0, 0] + s[1, 1] + s[2, 2];
        n[1, 1] = s[0, 0] - s[1, 1] - s[2, 2];
        n[2, 2] = -s[0, 0] + s[1, 1] - s[2, 2];
        n[3, 3] = -s[0, 0] - s[1, 1] + s[2, 2];
        n[0, 1] = n[1, 0] = s[1, 2] - s[2, 1];
        n[0, 2] = n[2, 0] = s[2, 0] - s[0, 2];
        n[0, 3] = n[3, 0] = s[0, 1] - s[1, 0];
        n[1, 2] = n[2, 1] = s[0, 1] + s[1, 0];
        n[1, 3] = n[3, 1] = s[2, 0] + s[0, 2];
        n[2, 3] = n[3, 2] = s[1, 2] + s[2, 1];
        return n;
    }

    static double OffDiagonal(double[,] n)
    {
        double off = 0.0;
        for (int p = 0; p < 4; p++)
            for (int q = p + 1; q < 4; q++)
                off += n[p, q] * n[p, q];
        return off;
    }

    /// Jacobi 的一次旋转：把 n[p,q] 消成 0，同时转特征向量 v
    static void Rotate(double[,] n, double[,] v, int p, int q)
    {
        double theta = (n[q, q] - n[p, p]) / (2.0 * n[p, q]);
        double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1.0));
        if (theta == 0.0) t = 1.0;
        double c = 1.0 / Math.Sqrt(t * t + 1.0), sn = t * c;
        for (int k = 0; k < 4; k++)
        {
            double nkp = n[k, p], nkq = n[k, q];
            n[k, p] = c * nkp - sn * nkq;
            n[k, q] = sn * nkp + c * nkq;
        }
        for (int k = 0; k < 4; k++)
        {
            double npk = n[p, k], nqk = n[q, k];
            n[p, k] = c * npk - sn * nqk;
            n[q, k] = sn * npk + c * nqk;
            double vkp = v[k, p], vkq = v[k, q];
            v[k, p] = c * vkp - sn * vkq;
            v[k, q] = sn * vkp + c * vkq;
        }
    }
}
