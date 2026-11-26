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
        0xA000, // 10_0：Win7 上只有 FL10.0 显卡的机器也能拿到 D3D11 设备（D2D 也支持 FL10.0）
    };

    /// <summary>
    /// 不含 FL11_1 的降级数组。没有 D3D11.1 runtime 的机器（未装 Platform Update 的 Win7/2008R2）
    /// 上，<c>pFeatureLevels</c> 里只要出现 11_1，<c>D3D11CreateDevice</c> 就<b>整体</b>返回
    /// E_INVALIDARG，而不是跳过这一项继续降级 —— 所以必须去掉它再试一次。
    /// </summary>
    public static readonly int[] FeatureLevelsNo11_1 =
    {
        0xB000, // 11_0
        0xA100, // 10_1
        0xA000, // 10_0
    };

    /// <summary>E_INVALIDARG：给 <c>D3D11CreateDevice</c> 传了当前 runtime 不认识的特性级别。</summary>
    public const int E_INVALIDARG = unchecked((int)0x80070057);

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

    // ================= D3D11 纹理（无 DComp 的 ULW GPU 路径用） =================

    public const int D3D11_USAGE_DEFAULT = 0;
    public const int D3D11_USAGE_STAGING = 3;
    public const int D3D11_BIND_RENDER_TARGET = 0x20;
    public const int D3D11_CPU_ACCESS_READ = 0x20000;
    public const int D3D11_MAP_READ = 1;

    /// <summary>D3D11_TEXTURE2D_DESC（d3d11.h 原样，全部 4 字节字段）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public int Width, Height;
        public int MipLevels, ArraySize;
        public int Format;
        public int SampleCount, SampleQuality;
        public int Usage;
        public int BindFlags, CPUAccessFlags, MiscFlags;
    }

    /// <summary>D3D11_BOX：CopySubresourceRegion 的源区域。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BOX
    {
        public int Left, Top, Front, Right, Bottom, Back;
    }

    /// <summary>D3D11_MAPPED_SUBRESOURCE：Map 返回的行间距与首地址。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr Data;
        public int RowPitch;
        public int DepthPitch;
    }

    /// <summary>
    /// D2D1_RENDER_TARGET_PROPERTIES（d2d1.h 原样）。像素格式拆成 Format + AlphaMode 两个字段，
    /// 和 C 里的嵌套结构布局一致，免得再定义一个 D2D1_PIXEL_FORMAT。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RENDER_TARGET_PROPERTIES
    {
        public int Type;        // 0 = DEFAULT
        public int Format;      // DXGI_FORMAT
        public int AlphaMode;   // 1 = PREMULTIPLIED
        public float DpiX, DpiY;
        public int Usage;       // 0 = NONE
        public int MinLevel;    // 0 = DEFAULT
    }

    public static readonly Guid IID_IDXGISurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");

    // ================= 纯 D3D11 绘制流水线（实验渲染） =================

    public const int D3D11_USAGE_DYNAMIC = 2;
    public const int D3D11_BIND_VERTEX_BUFFER = 0x8;
    public const int D3D11_CPU_ACCESS_WRITE = 0x10000;
    public const int D3D11_MAP_WRITE_DISCARD = 4;
    public const int D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;
    public const int D3D11_BLEND_ONE = 2;
    public const int D3D11_BLEND_INV_SRC_ALPHA = 6;
    public const int D3D11_BLEND_OP_ADD = 1;
    public const int D3D11_FILL_SOLID = 3;
    public const int D3D11_CULL_NONE = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BUFFER_DESC
    {
        public int ByteWidth;
        public int Usage;
        public int BindFlags;
        public int CPUAccessFlags;
        public int MiscFlags;
        public int StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_INPUT_ELEMENT_DESC
    {
        public IntPtr SemanticName;
        public int SemanticIndex;
        public int Format;
        public int InputSlot;
        public int AlignedByteOffset;
        public int InputSlotClass;      // 0 = PER_VERTEX_DATA
        public int InstanceDataStepRate;
    }

    /// <summary>D3D11_RENDER_TARGET_BLEND_DESC（C 里是 28 字节 + 1 字节掩码，按 4 字节对齐）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RENDER_TARGET_BLEND_DESC
    {
        public int BlendEnable;
        public int SrcBlend;
        public int DestBlend;
        public int BlendOp;
        public int SrcBlendAlpha;
        public int DestBlendAlpha;
        public int BlendOpAlpha;
        public byte RenderTargetWriteMask;
    }

    /// <summary>D3D11_BLEND_DESC：8 个渲染目标槽位，这里只用第 0 个。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BLEND_DESC
    {
        public int AlphaToCoverageEnable;
        public int IndependentBlendEnable;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt0;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt1;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt2;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt3;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt4;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt5;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt6;
        public D3D11_RENDER_TARGET_BLEND_DESC Rt7;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RASTERIZER_DESC
    {
        public int FillMode;
        public int CullMode;
        public int FrontCounterClockwise;
        public int DepthBias;
        public float DepthBiasClamp;
        public float SlopeScaledDepthBias;
        public int DepthClipEnable;
        public int ScissorEnable;
        public int MultisampleEnable;
        public int AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIEWPORT
    {
        public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
    }

    /// <summary>DXGI_FORMAT：R32G32_FLOAT=16、R32G32B32A32_FLOAT=2（取自 dxgiformat.h）。</summary>
    public const int DXGI_FORMAT_R32G32_FLOAT = 16;
    public const int DXGI_FORMAT_R32G32B32A32_FLOAT = 2;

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
        public const int CreatePathGeometry = 10;   // 实测确认（见 PathGeometry 注释）
        public const int CreateDevice = 17;
    }

    /// <summary>
    /// ID2D1PathGeometry / ID2D1GeometrySink 的槽位，全部在本机用独立探针实测过
    /// （CreateDC 目标 + 像素读回验证：inside=121、outside=0）：
    /// Factory.CreatePathGeometry=10；ID2D1PathGeometry.Open=17（它是
    /// ID2D1Geometry(3..16) 之后的第一个方法）；sink 的 SetFillMode=3、
    /// BeginFigure=5、AddLines=6、EndFigure=8、Close=9。
    /// </summary>
    public static class Path
    {
        public const int Open = 17;
    }

    public static class Sink
    {
        public const int SetFillMode = 3;
        public const int BeginFigure = 5;
        public const int AddLines = 6;
        public const int EndFigure = 8;
        public const int Close = 9;
    }

    /// <summary>D2D1_FIGURE_BEGIN：FILLED=0、HOLLOW=1。</summary>
    public const int D2D1_FIGURE_BEGIN_FILLED = 0;
    /// <summary>D2D1_FIGURE_END：OPEN=0、CLOSED=1。</summary>
    public const int D2D1_FIGURE_END_CLOSED = 1;
    /// <summary>D2D1_FILL_MODE：ALTERNATE=0、WINDING=1。</summary>
    public const int D2D1_FILL_MODE_WINDING = 1;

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

        /// <summary>
        /// 等到本设备此前所有 <see cref="Commit"/> 都被 DWM 合成完（槽位 4）。
        /// <para>这是 DComp 版的"交换链深度 1"：不等它，渲染线程会比合成器跑得远，
        /// 下一次 <c>IDCompositionSurface::BeginDraw</c> 就会阻塞在"等上一帧合成释放 surface"上。
        /// 注意它没有超时参数，合成器完全不跑（例如窗口被隐藏）时会一直阻塞。</para>
        /// </summary>
        public int WaitForCommitCompletion() => Vtbl.Slot<Vtbl.D0>(Ptr, 4)(Ptr);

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
    //     SetContent=15, AddVisual=16, RemoveVisual=17 …
    //   IDCompositionSurface（5 个方法，无重载）→ BeginDraw=3, EndDraw=4
    public const int SlotTargetSetRoot = 3;
    public const int SlotVisualSetContent = 15;
    public const int SlotVisualAddVisual = 16;
    public const int SlotVisualRemoveVisual = 17;
    public const int SlotSurfaceBeginDraw = 3;
    public const int SlotSurfaceEndDraw = 4;

    // ================= D3D11 / D2D 槽位（均已用真实设备实测过） =================

    /// <summary>ID3D11Device::CreateTexture2D。设备接口的 vtable 前三个是 IUnknown，CreateBuffer=3、CreateTexture1D=4、CreateTexture2D=5。</summary>
    public const int SlotDeviceCreateTexture2D = 5;

    /// <summary>ID3D11DeviceContext::CopySubresourceRegion（返回 void）。Map=14、Unmap=15。</summary>
    public const int SlotContextCopySubresourceRegion = 46;
    public const int SlotContextMap = 14;
    public const int SlotContextUnmap = 15;

    /// <summary>ID2D1Factory::CreateDxgiSurfaceRenderTarget（CreateStrokeStyle=11 之后的第五个）。</summary>
    public const int SlotFactoryCreateDxgiSurfaceRenderTarget = 15;

    // ---- 纯 D3D11 绘制（设备/上下文槽位，同样实测核对过）----

    /// <summary>设备：CreateBuffer=3，之后按声明顺序；CreateRenderTargetView=9、CreateInputLayout=11、CreateVertexShader=12、CreatePixelShader=15、CreateBlendState=20、CreateRasterizerState=22。</summary>
    public const int SlotDeviceCreateBuffer = 3;
    public const int SlotDeviceCreateRenderTargetView = 9;
    public const int SlotDeviceCreateInputLayout = 11;
    public const int SlotDeviceCreateVertexShader = 12;
    public const int SlotDeviceCreatePixelShader = 15;
    public const int SlotDeviceCreateBlendState = 20;
    public const int SlotDeviceCreateRasterizerState = 22;

    /// <summary>上下文：Draw=13、PSSetShader=9、VSSetShader=11、IASetInputLayout=17、IASetVertexBuffers=18、IASetPrimitiveTopology=24、OMSetRenderTargets=33、OMSetBlendState=35、RSSetState=43、RSSetViewports=44、ClearRenderTargetView=50。</summary>
    public const int SlotContextDraw = 13;
    public const int SlotContextPSSetShader = 9;
    public const int SlotContextVSSetShader = 11;
    public const int SlotContextIASetInputLayout = 17;
    public const int SlotContextIASetVertexBuffers = 18;
    public const int SlotContextIASetPrimitiveTopology = 24;
    public const int SlotContextOMSetRenderTargets = 33;
    public const int SlotContextOMSetBlendState = 35;
    public const int SlotContextRSSetState = 43;
    public const int SlotContextRSSetViewports = 44;
    public const int SlotContextClearRenderTargetView = 50;
}
