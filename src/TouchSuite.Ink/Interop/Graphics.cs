using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// D3D11 + Direct2D + DirectComposition 的最小 interop 集合。
///
/// <para><b>槽位怎么来的</b>：去把官方头文件（winsdk d2d1.h / d2d1_1.h / dcomp.h）取下来逐行数出来的，
/// 不是凭记忆。行业通用的两条规则：① vtable 里基接口的方法一定排在前（COM 不变量）；
/// ② **同名重载各占一个独立槽位**。所以 ID2D1RenderTarget 的方法从槽位 4 开始
/// （0/1/2 = IUnknown，3 = ID2D1Resource::GetFactory）。</para>
///
/// <para>本文件只保留真正调用到的接口。其余接口（IDCompositionVisual / Target / Surface、
/// ID2D1RenderTarget）走裸指针 + vtable 槽位调用，见 <see cref="Vtbl"/> —— 因为它们的 IID
/// 实测拿不到（QI 直接 E_NOINTERFACE），而槽位下标是稳定可核对的。</para>
/// </summary>
internal static class Gfx
{
    // ================= D3D11 =================

    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const int D3D_DRIVER_TYPE_WARP = 5;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_SDK_VERSION = 7;

    public static readonly int[] FeatureLevels =
    {
        0xB100, // 11_1
        0xB000, // 11_0
        0xA100, // 10_1
    };

    [DllImport("d3d11.dll", ExactSpelling = true)]
    public static extern int D3D11CreateDevice(
        IntPtr adapter, int driverType, IntPtr software, uint flags,
        int[]? featureLevels, uint featureLevelCount, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr deviceContext);

    /// <summary>dxgi.h：IID_IDXGIDevice。裸指针 QI 时用。</summary>
    public static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    // ================= DXGI / D3D11 资源 IID（取自 dxgi.h / d3d11.h 原文）=================

    // ================= D2D1 结构 =================

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_COLOR_F
    {
        public float R, G, B, A;
        public D2D1_COLOR_F(float r, float g, float b, float a) { R = r; G = g; B = b; A = a; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_POINT_2F
    {
        public float X, Y;
        public D2D1_POINT_2F(float x, float y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RECT_F
    {
        public float Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_MATRIX_3X2_F
    {
        public float M11, M12, M21, M22, DX, DY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_ELLIPSE
    {
        public D2D1_POINT_2F Point;
        public float RadiusX, RadiusY;
        public D2D1_ELLIPSE(float cx, float cy, float rx, float ry)
        {
            Point = new D2D1_POINT_2F(cx, cy);
            RadiusX = rx;
            RadiusY = ry;
        }
    }

    /// <summary>
    /// D2D1_LAYER_PARAMETERS（按 d2d1.h 原样）：图层内容范围、可选几何遮罩、遮罩变换、
    /// 整层不透明度、可选不透明度笔刷（按 alpha 通道采样）、图层选项。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_LAYER_PARAMETERS
    {
        public D2D1_RECT_F ContentBounds;
        public IntPtr GeometricMask;
        public int MaskAntialiasMode;      // 0 = PER_PRIMITIVE
        public D2D1_MATRIX_3X2_F MaskTransform;
        public float Opacity;
        public IntPtr OpacityBrush;
        public int LayerOptions;           // 0 = NONE
    }

    /// <summary>整层不透明度图层：内容范围无限、遮罩/笔刷都不要，只靠 opacity 做一次合成。</summary>
    public static D2D1_LAYER_PARAMETERS LayerParams(float opacity) => new()
    {
        ContentBounds = new D2D1_RECT_F
        {
            Left = float.MinValue,
            Top = float.MinValue,
            Right = float.MaxValue,
            Bottom = float.MaxValue,
        },
        MaskAntialiasMode = 0,
        MaskTransform = new D2D1_MATRIX_3X2_F { M11 = 1f, M22 = 1f },
        Opacity = opacity,
        LayerOptions = 0,
    };

    // ================= D2D1 IID（取自 d2d1.h / d2d1_1.h 原文）=================

    // 注意后缀是 001143a055f9，不是 001e4f142187（后者是 DirectWrite 那一族的）。
    public static readonly Guid IID_ID2D1RenderTarget = new("2cd90694-12e2-11dc-9fed-001143a055f9");
    public static readonly Guid IID_ID2D1Resource = new("2cd90691-12e2-11dc-9fed-001143a055f9");
    public static readonly Guid IID_ID2D1SolidColorBrush = new("2cd906a9-12e2-11dc-9fed-001143a055f9");
    public static readonly Guid IID_ID2D1DeviceContext = new("e8f7fe7a-191c-466d-ad95-975678bda998");
    public static readonly Guid IID_ID2D1Device = new("47dd575d-ac05-4cdd-8049-9b02cd16f44c");
    public static readonly Guid IID_ID2D1Factory1 = new("bb12d362-daee-4b9a-aa1d-14ba401cfa1f");

    /// <summary>
    /// ID2D1RenderTarget 的槽位表（按 d2d1.h 逐行数出来；自身方法从 4 开始，基接口 ID2D1Resource 占 3）。
    /// d2d1.h 是「带默认参数的单方法」而不是重载，所以一个方法就是一个槽位，序号一路顺排。
    /// ⚠ 改这个表前先重新数头文件。
    /// </summary>
    public static class Rt
    {
        public const int CreateBitmap = 4;
        public const int CreateBitmapFromWicBitmap = 5;
        public const int CreateSharedBitmap = 6;
        public const int CreateBitmapBrush = 7;
        public const int CreateSolidColorBrush = 8;
        public const int CreateGradientStopCollection = 9;
        public const int CreateLinearGradientBrush = 10;
        public const int CreateRadialGradientBrush = 11;
        public const int CreateCompatibleRenderTarget = 12;
        public const int CreateLayer = 13;
        public const int CreateMesh = 14;
        public const int DrawLine = 15;
        public const int DrawRectangle = 16;
        public const int FillRectangle = 17;
        public const int DrawRoundedRectangle = 18;
        public const int FillRoundedRectangle = 19;
        public const int DrawEllipse = 20;
        public const int FillEllipse = 21;
        public const int DrawGeometry = 22;
        public const int FillGeometry = 23;
        public const int SetTransform = 30;
        public const int PushLayer = 40;
        public const int PopLayer = 41;
        public const int PushAxisAlignedClip = 45;
        public const int PopAxisAlignedClip = 46;
        public const int Clear = 47;
        public const int BeginDraw = 48;
        public const int EndDraw = 49;
        public const int SetDpi = 51;
    }

    /// <summary>
    /// ID2D1Factory 占 3..16（ReloadSystemMetrics…CreateDCRenderTarget），
    /// 派生接口 ID2D1Factory1 的 CreateDevice 紧随其后 = 17。
    /// </summary>
    public static class Factory
    {
        public const int CreateStrokeStyle = 11;
        public const int CreateDevice = 17;
    }

    /// <summary>D2D1_STROKE_STYLE_PROPERTIES：4 个枚举(int) + miterLimit + dashStyle(int) + dashOffset。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_STROKE_STYLE_PROPERTIES
    {
        public int StartCap;      // 0 平头 / 1 方头 / 2 圆头
        public int EndCap;
        public int DashCap;
        public int LineJoin;      // 0 斜接 / 1 斜切 / 2 圆角
        public float MiterLimit;
        public int DashStyle;     // 0 = 实线
        public float DashOffset;
    }

    /// <summary>圆头 + 圆角：一条折线拆成多段 DrawLine 时，端点才不会在拐点处缺口。</summary>
    public static D2D1_STROKE_STYLE_PROPERTIES RoundStrokeStyle => new()
    {
        StartCap = 2,
        EndCap = 2,
        DashCap = 2,
        LineJoin = 2,
        MiterLimit = 10f,
        DashStyle = 0,
        DashOffset = 0f,
    };

    public static readonly int SlotRtCreateSolidColorBrush = Rt.CreateSolidColorBrush;
    public static readonly int SlotRtFillEllipse = Rt.FillEllipse;
    public static readonly int SlotRtDrawLine = Rt.DrawLine;

    /// <summary>
    /// BeginDraw 允许的 IID。要拿到 D2D 绘制目标，DComp 设备必须是用
    /// <c>DCompositionCreateDevice2(ID2D1Device)</c> 创建的（用 IDXGIDevice 的老接口会 E_INVALIDARG）。
    /// 按顺序试，命中即定通路。
    /// </summary>
    public static readonly Guid[] BeginDrawCandidates =
    {
        IID_ID2D1DeviceContext,
        IID_ID2D1RenderTarget,
    };

    public const int D2D1_FACTORY_TYPE_SINGLE_THREADED = 0;

    /// <summary>
    /// HRESULT D2D1CreateFactory(D2D1_FACTORY_TYPE, REFIID, const D2D1_FACTORY_OPTIONS*, void**) —— d2d1.dll 导出。
    /// </summary>
    [DllImport("d2d1.dll", PreserveSig = true)]
    public static extern int D2D1CreateFactory(int factoryType, ref Guid iid, IntPtr options, out IntPtr factory);

    // ================= DirectComposition =================

    public const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const int DXGI_ALPHA_MODE_PREMULTIPLIED = 1;

    public static readonly Guid IID_IDCompositionDevice = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

    /// <summary>
    /// 带 D2D 设备的 DComp 设备（renderingDevice 传 ID2D1Device 裸指针）。
    /// 只有走这个入口，IDCompositionSurface::BeginDraw 才允许要 ID2D1DeviceContext。
    /// </summary>
    [DllImport("dcomp.dll", PreserveSig = true)]
    public static extern int DCompositionCreateDevice2(IntPtr renderingDevice, ref Guid iid,
        out IntPtr device);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    }

    /// <summary>
    /// IDCompositionDevice 的裸指针包装：只声明到 CreateSurface 为止。
    /// 槽位按 SDK 的 dcomp.h 逐行数：
    /// 0/1/2 = IUnknown，3 = Commit，4 = WaitForCommitCompletion，5 = GetFrameStatistics，
    /// 6 = CreateTargetForHwnd，7 = CreateVisual，8 = CreateSurface。
    /// 不用 <c>[ComImport]</c>，因为 NativeAOT 不支持基于 RCW 的 COM 互操作（会抛
    /// "COM Interop requires ComWrapper instance registered for marshalling"）。
    /// </summary>
    public sealed class IDCompositionDevice
    {
        public IntPtr Ptr { get; }

        public IDCompositionDevice(IntPtr ptr) => Ptr = ptr;

        public int Commit() => Vtbl.Slot<Vtbl.D0>(Ptr, 3)(Ptr);

        public int CreateTargetForHwnd(IntPtr hwnd, bool topmost, out IntPtr target)
            => Vtbl.Slot<Vtbl.DTargetForHwnd>(Ptr, 6)(Ptr, hwnd, topmost ? 1 : 0, out target);

        public int CreateVisual(out IntPtr visual)
            => Vtbl.Slot<Vtbl.DOutPtr>(Ptr, 7)(Ptr, out visual);

        public int CreateSurface(uint width, uint height, int pixelFormat, int alphaMode,
            out IntPtr surface)
            => Vtbl.Slot<Vtbl.DCreateSurface>(Ptr, 8)(Ptr, width, height, pixelFormat, alphaMode, out surface);
    }

    // DComp 侧槽位（0/1/2 = IUnknown）：
    //   IDCompositionTarget（只有 SetRoot 一个方法）→ 3
    //   IDCompositionVisual 按重载逐个数：SetOffsetX(anim)=3, SetOffsetX(float)=4, SetOffsetY(anim)=5,
    //     SetOffsetY(float)=6, SetTransform(matrix)=7, SetTransform(transform)=8, SetTransformParent=9,
    //     SetEffect=10, SetBitmapInterpolationMode=11, SetBorderMode=12, SetClip(rect)=13, SetClip(clip)=14,
    //     SetContent=15, AddVisual=16 …
    //   IDCompositionSurface（5 个方法，无重载）→ BeginDraw=3, EndDraw=4
    public const int SlotTargetSetRoot = 3;
    public const int SlotVisualSetContent = 15;
    public const int SlotVisualAddVisual = 16;
    public const int SlotSurfaceBeginDraw = 3;
    public const int SlotSurfaceEndDraw = 4;
}
