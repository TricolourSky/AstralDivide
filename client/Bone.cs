using System;
using Il2CppInterop.Runtime;
using UnityEngine;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;

namespace AstralDivide.Client;

/// 一根骨的直通手柄：读写位置 / 朝向 / 缩放直接进引擎，不经接口层。每帧跑的代码用它 + Calc + System.Numerics。
/// ⚠️ 接口层里 UnityEngine.Vector3 / Quaternion 的加减乘除、新建，Transform 的每次读取，都要绕进游戏跑一趟，读和算还在游戏的内存堆里留一个 32 字节的垃圾
/// （立交桥量过：摆骨 6 件衣服每帧 160 KB，占整个游戏分配量的四成，游戏每 8 秒停 45 毫秒清一次）→ 每帧的代码别碰它们的运算符和构造函数。
readonly unsafe struct Bone
{
    /// 对应的 Unity 对象（留着引用，免得接口层把它收走；建骨架、查父子关系时用）
    public readonly Transform T;
    readonly IntPtr obj;

    static readonly int cached;         // 游戏对象里「引擎那头的指针」（m_CachedPtr）的偏移
    static readonly bool direct;        // 引擎入口都找到了；没找全就照旧走接口层（慢，结果一样）
    static readonly delegate* unmanaged<IntPtr, NVector3*, void> getPos, setPos, getScale, setScale, getLocal, setLocal;
    static readonly delegate* unmanaged<IntPtr, NQuaternion*, void> getRot, setRot, setLocalRot;
    static readonly delegate* unmanaged<IntPtr, NVector3*, NVector3*, void> point;

    static Bone()
    {
        IntPtr Entry(string name) => IL2CPP.il2cpp_resolve_icall("UnityEngine.Transform::" + name + "_Injected");
        try
        {
            cached = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(Il2CppClassPointerStore<UnityEngine.Object>.NativeClassPtr, "m_CachedPtr"));
            getPos = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("get_position");
            setPos = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("set_position");
            getRot = (delegate* unmanaged<IntPtr, NQuaternion*, void>)Entry("get_rotation");
            setRot = (delegate* unmanaged<IntPtr, NQuaternion*, void>)Entry("set_rotation");
            getScale = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("get_localScale");
            setScale = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("set_localScale");
            getLocal = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("get_localPosition");
            setLocal = (delegate* unmanaged<IntPtr, NVector3*, void>)Entry("set_localPosition");
            setLocalRot = (delegate* unmanaged<IntPtr, NQuaternion*, void>)Entry("set_localRotation");
            point = (delegate* unmanaged<IntPtr, NVector3*, NVector3*, void>)Entry("TransformPoint");
            direct = cached > 0 && getPos != null && setPos != null && getRot != null && setRot != null && getScale != null && setScale != null
                && getLocal != null && setLocal != null && setLocalRot != null && point != null && Check();
        }
        catch (Exception e) { Plugin.L.LogWarning("AstralDivide: direct bone access is not available, outfits follow the body the slow way: " + e.GetBaseException().Message); }
        if (!direct) Plugin.L.LogWarning("AstralDivide: the direct way to the bones is missing or gives other numbers than the usual one, outfits follow the body the slow way.");
    }

    /// 用之前先拿一个临时物体试：直通写进去、普通读法读出来，再反过来，全对得上才走直通（引擎以后改了规矩也不会把人摆飞）
    static bool Check()
    {
        var go = new GameObject("AstralDivide bone check");
        try
        {
            var t = go.transform;
            var self = *(IntPtr*)(t.Pointer + cached);
            if (self == IntPtr.Zero) return false;
            NVector3 p = new(1.25f, -2.5f, 3.75f), s = new(1.5f, 2f, 0.5f), one = new(1f, 2f, 3f), a, b, c, d;
            NQuaternion q = new(0.5f, -0.5f, 0.5f, 0.5f), r;
            setLocal(self, &one);
            setLocalRot(self, &q);
            if (Calc.N(t.localPosition) != one || Calc.N(t.localRotation) != q) return false;
            setPos(self, &p);
            setRot(self, &q);
            setScale(self, &s);
            if (Calc.N(t.position) != p || Calc.N(t.rotation) != q || Calc.N(t.localScale) != s) return false;
            getPos(self, &a);
            getRot(self, &r);
            getScale(self, &b);
            getLocal(self, &c);
            point(self, &one, &d);
            return a == p && r == q && b == s && c == p && d == Calc.N(t.TransformPoint(Calc.U(one)));
        }
        finally { UnityEngine.Object.Destroy(go); }
    }

    public Bone(Transform t)
    {
        T = t;
        obj = t is null ? IntPtr.Zero : t.Pointer;
    }

    /// 走的是不是直通（调试看）
    internal static bool Direct => direct;

    IntPtr Engine => obj == IntPtr.Zero ? IntPtr.Zero : *(IntPtr*)(obj + cached);

    /// 别的 Unity 对象「引擎那头的指针」（没了 = 0）；只有 Direct 时能用
    internal static IntPtr EngineOf(IntPtr obj) => *(IntPtr*)(obj + cached);

    /// 骨还在：换装 / 角色销毁以后引擎那头的指针变 0（和 Unity 的「== null」同一个判断）
    public bool Alive => direct ? Engine != IntPtr.Zero : T != null;

    /// 引擎那头的指针；骨没了就抛普通异常（⚠️ 拿 0 进引擎会直接闪退）
    IntPtr Self
    {
        get
        {
            var p = Engine;
            return p != IntPtr.Zero ? p : throw new NullReferenceException("the bone is gone");
        }
    }

    /// 世界位置
    public NVector3 Pos
    {
        get { if (!direct) return Calc.N(T.position); NVector3 v; getPos(Self, &v); return v; }
    }

    public void SetPos(NVector3 v) { if (direct) setPos(Self, &v); else T.position = Calc.U(v); }

    /// 世界朝向
    public NQuaternion Rot
    {
        get { if (!direct) return Calc.N(T.rotation); NQuaternion q; getRot(Self, &q); return q; }
    }

    public void SetRot(NQuaternion q) { if (direct) setRot(Self, &q); else T.rotation = Calc.U(q); }

    /// 局部缩放
    public NVector3 Scale
    {
        get { if (!direct) return Calc.N(T.localScale); NVector3 v; getScale(Self, &v); return v; }
    }

    public void SetScale(NVector3 v) { if (direct) setScale(Self, &v); else T.localScale = Calc.U(v); }

    /// 局部位置
    public NVector3 Local
    {
        get { if (!direct) return Calc.N(T.localPosition); NVector3 v; getLocal(Self, &v); return v; }
    }

    public void SetLocal(NVector3 v) { if (direct) setLocal(Self, &v); else T.localPosition = Calc.U(v); }

    public void SetLocalRot(NQuaternion q) { if (direct) setLocalRot(Self, &q); else T.localRotation = Calc.U(q); }

    /// 局部坐标的一点在世界哪里
    public NVector3 Point(NVector3 local)
    {
        if (!direct) return Calc.N(T.TransformPoint(Calc.U(local)));
        NVector3 v;
        point(Self, &local, &v);
        return v;
    }
}

/// 照抄 Unity 6000.5 的向量 / 四元数公式（连加的先后、判零的门槛都一样，摆出来的骨逐位相同），用 System.Numerics 的数，不进游戏。
/// 两个引擎里用 C++ 写的（两个方向之间的转角、绕轴转）仍然进引擎算，走直通入口。
static unsafe class Calc
{
    const float Deg = 57.29578f;
    static readonly delegate* unmanaged<NVector3*, NVector3*, NQuaternion*, void> fromTo = (delegate* unmanaged<NVector3*, NVector3*, NQuaternion*, void>)Entry("Internal_FromToRotation");
    static readonly delegate* unmanaged<float, NVector3*, NQuaternion*, void> axisAngle = (delegate* unmanaged<float, NVector3*, NQuaternion*, void>)Entry("Internal_AngleAxis");

    static IntPtr Entry(string name)
    {
        try { return IL2CPP.il2cpp_resolve_icall("UnityEngine.Quaternion::" + name + "_Injected"); }
        catch { return IntPtr.Zero; }
    }

    public static NVector3 N(Vector3 v) => new(v.x, v.y, v.z);
    public static NQuaternion N(Quaternion q) => new(q.x, q.y, q.z, q.w);
    public static Vector3 U(NVector3 v) => *(Vector3*)&v;
    public static Quaternion U(NQuaternion q) => *(Quaternion*)&q;

    public static float Dot(NVector3 a, NVector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static float Sq(NVector3 v) => v.X * v.X + v.Y * v.Y + v.Z * v.Z;
    public static float Len(NVector3 v) => (float)Math.Sqrt(Sq(v));
    public static NVector3 Div(NVector3 v, float d) => new(v.X / d, v.Y / d, v.Z / d);
    public static NVector3 Cross(NVector3 a, NVector3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;

    /// 单位化；太短（≤ 1e-5）给 0
    public static NVector3 Norm(NVector3 v)
    {
        float n = Len(v);
        return n > 1E-05f ? Div(v, n) : default;
    }

    /// v 在 along 方向上的那一份
    public static NVector3 Project(NVector3 v, NVector3 along)
    {
        float n = Dot(along, along);
        if (n < float.Epsilon) return default;
        float k = Dot(v, along) / n;
        return new(along.X * k, along.Y * k, along.Z * k);
    }

    /// v 去掉 normal 方向上的那一份
    public static NVector3 OnPlane(NVector3 v, NVector3 normal)
    {
        float n = Dot(normal, normal);
        if (n < float.Epsilon) return v;
        float k = Dot(v, normal) / n;
        return new(v.X - normal.X * k, v.Y - normal.Y * k, v.Z - normal.Z * k);
    }

    /// 两个方向夹几度
    public static float Angle(NVector3 a, NVector3 b)
    {
        float n = (float)Math.Sqrt(Sq(a) * Sq(b));
        return n < 1E-15f ? 0f : (float)Math.Acos(Clamp(Dot(a, b) / n, -1f, 1f)) * Deg;
    }

    public static NQuaternion Inverse(NQuaternion q) => new(-q.X, -q.Y, -q.Z, q.W);

    /// 先转 b 再转 a
    public static NQuaternion Mul(NQuaternion a, NQuaternion b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y + a.Y * b.W + a.Z * b.X - a.X * b.Z,
        a.W * b.Z + a.Z * b.W + a.X * b.Y - a.Y * b.X,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    /// 把 v 按 q 转
    public static NVector3 Turn(NQuaternion q, NVector3 v)
    {
        float x = q.X * 2f, y = q.Y * 2f, z = q.Z * 2f;
        float xx = q.X * x, yy = q.Y * y, zz = q.Z * z, xy = q.X * y, xz = q.X * z, yz = q.Y * z, wx = q.W * x, wy = q.W * y, wz = q.W * z;
        return new((1f - (yy + zz)) * v.X + (xy - wz) * v.Y + (xz + wy) * v.Z,
            (xy + wz) * v.X + (1f - (xx + zz)) * v.Y + (yz - wx) * v.Z,
            (xz - wy) * v.X + (yz + wx) * v.Y + (1f - (xx + yy)) * v.Z);
    }

    /// 从 a 方向转到 b 方向
    public static NQuaternion FromTo(NVector3 a, NVector3 b)
    {
        if (fromTo == null) return N(Quaternion.FromToRotation(U(a), U(b)));
        NQuaternion q;
        fromTo(&a, &b, &q);
        return q;
    }

    /// 绕 axis 转 deg 度
    public static NQuaternion Axis(float deg, NVector3 axis)
    {
        if (axisAngle == null) return N(Quaternion.AngleAxis(deg, U(axis)));
        NQuaternion q;
        axisAngle(deg, &axis, &q);
        return q;
    }
}
