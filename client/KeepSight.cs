using System;
using EFT.CameraControl;
using Il2CppInterop.Runtime;
using UnityEngine;
using NVector3 = System.Numerics.Vector3;

namespace AstralDivide.Client;

/// 转接层管「谁这一帧要算」的那一半：战局里看得见的人每帧都算；看不见的攒够 Slow 秒才算一次，摆骨和物理一起、把攒的时间一次走完。
/// 看得见 = 离镜头不到 Close 米（自己就在镜头上），或者在镜头前面，或者游戏上一帧画过（哪台相机都算：倍镜，落进画面的影子）。菜单、角色页、藏身处不判，照旧每帧算。
/// ⚠️ 别改成「看不见就停」：停了再看过去，头发衣服离该在的地方差 10 厘米到 1 米多，会当面弹一下（拿战局录像比过）；一秒 30 次只差半厘米，骨架还在动，游戏记的「画没画」也一直准。
static partial class KeepProp
{
    const float Slow = 0.03f;       // 看不见的多少秒算一次
    const float Close = 2f;
    const float Front = 0.3f;       // 在镜头朝向两边 72° 以内都算前面（画面最宽的角也就 63°）

    /// 开关（调试时关掉对照：谁都每帧算）
    internal static bool SkipUnseen = true;
    /// 算了几次 / 省了几次（一个人一帧记一次，调试看）
    internal static long Did, Rested;

    static Bone eye;
    static IntPtr eyeOf;

    /// 一个人（一副官方骨架）：身上几件新路线衣服同进同退
    internal sealed class Who
    {
        public bool Seen, Now;      // 看得见 / 这一帧要算
        public float Dt;            // 这一帧要走多少秒
        float owed;                 // 攒了多少秒没算
        bool stepped;

        public void Begin(bool seen) { Seen = seen; stepped = false; }

        /// 一帧一次：看得见的走这一帧的时间，看不见的先攒着
        public void Step(float dt)
        {
            if (stepped) return;
            stepped = true;
            owed += dt;
            Now = Seen || owed >= Slow;
            if (Now) { Dt = owed; owed = 0f; Did++; }
            else Rested++;
        }
    }

    /// 这副骨架上的人（物理那边用同一份）；没有新路线衣服 = null
    internal static Who WhoOf(IntPtr skeleton) => lives.Find(l => l.Skeleton == skeleton)?.Who;

    /// 每帧开头定一次每个人算不算；判不出来（游戏那边报错）就退回谁都每帧算，别连累衣服停在原地
    static void Look(float dt)
    {
        try { Judge(); }
        catch (Exception e)
        {
            SkipUnseen = false;
            Once.Error("AstralDivide: could not tell who is on screen, everyone is updated every frame from now on: " + e, "kp look");
        }
        foreach (var l in lives) l.Who.Step(dt);
    }

    /// 每个人看得见没有
    static void Judge()
    {
        bool raid = Eye(out var at, out var ahead);
        foreach (var l in lives) l.Who.Begin(!raid);
        if (!raid) return;
        foreach (var l in lives)
            if (!l.Who.Seen) l.Who.Seen = InFront(l.OffPelvis.Pos - at, ahead) || Array.Exists(l.Skins, s => s.Last);
    }

    /// 战局主相机在哪、朝哪；不在战局（藏身处、菜单、加载画面）= false
    static bool Eye(out NVector3 at, out NVector3 ahead)
    {
        at = ahead = default;
        if (!SkipUnseen || !GF2Cameras.HasRaid || !CameraManager.Exist) return false;
        var cam = CameraManager.Instance.Camera;
        if (cam == null) return false;
        if (eyeOf != cam.Pointer || !eye.Alive)
        {
            eyeOf = cam.Pointer;
            eye = new Bone(cam.transform);
        }
        at = eye.Pos;
        ahead = Calc.Turn(eye.Rot, NVector3.UnitZ);
        return true;
    }

    static bool InFront(NVector3 to, NVector3 ahead)
    {
        float d = Calc.Len(to);
        return d < Close || Calc.Dot(to, ahead) > d * Front;
    }
}

/// 一张蒙皮网格的直通手柄，只问「游戏上一帧画过它没有」（哪台相机都算，影子也算）；同 Bone，不经接口层、不留垃圾
readonly unsafe struct Drawn
{
    readonly Renderer skin;     // 留着引用，免得接口层把它收走
    readonly IntPtr obj;

    static readonly delegate* unmanaged<IntPtr, byte> visible = (delegate* unmanaged<IntPtr, byte>)Entry();

    static IntPtr Entry()
    {
        try { return IL2CPP.il2cpp_resolve_icall("UnityEngine.Renderer::get_isVisible_Injected"); }
        catch { return IntPtr.Zero; }
    }

    public Drawn(Renderer r)
    {
        skin = r;
        obj = r.Pointer;
    }

    public bool Last
    {
        get
        {
            if (!Bone.Direct || visible == null) return skin != null && skin.isVisible;
            var self = Bone.EngineOf(obj);
            return self != IntPtr.Zero && visible(self) != 0;
        }
    }
}
