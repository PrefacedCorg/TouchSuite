using System.Diagnostics;
using System.Runtime.InteropServices;
using static TouchSuite.Ink.Gfx;

namespace TouchSuite.Ink;

/// <summary>
/// 底层墨迹层：DirectComposition 表面 + Direct2D 绘制，跑在自己的渲染线程上。
///
/// <para>结构：表面是"持久位图"，每帧只把受影响的脏矩形交给 BeginDraw（换出一块临时渲染目标），
/// 清成透明后把与该矩形相交的所有笔画重画一遍 —— 这样新笔迹是增量的，而擦除/撤销这类结构性操作
/// 只需要把受影响区域标脏即可，不用维护增量/全量两套逻辑。</para>
///
/// <para><b>纯 GPU</b>：这里没有任何 CPU 像素循环，也不做 CPU→GPU 上传。笔迹是 D2D 的
/// <c>FillEllipse</c> 原语，光栅化全在 GPU 上，CPU 只负责发命令；合成由 DWM/DComp 完成。
/// 要注意 <c>IDCompositionSurface::BeginDraw</c> 只有对"带 D2D 设备的 DComp 设备"才允许要
/// <c>ID2D1DeviceContext</c>，所以设备必须用 <c>DCompositionCreateDevice2(ID2D1Device)</c> 创建
/// （老的 <c>DCompositionCreateDevice(IDXGIDevice)</c> 会 E_INVALIDARG）。</para>
///
/// <para>线程：UI 线程只往 BlockingCollection 里塞不可变命令；渲染线程独占笔画模型、D2D 资源与表面。
/// 两边没有共享可变状态，也不需要锁。</para>
///
/// <para>IID 策略：IDCompositionDevice 的 IID 已验证可用；IDCompositionVisual/Target/Surface 的 IID
/// 对不上（实测 E_NOINTERFACE），所以这三个以及 D2D 的渲染目标一律用裸指针 + vtable 槽位调用，
/// 见 <see cref="Vtbl"/> 与 <see cref="Gfx"/> 里的 Slot* 常量。</para>
/// </summary>
internal sealed class DCompInkLayer : InkLayerBase
{
    private const uint COINIT_MULTITHREADED = 0;

    /// <summary>更新区最小边长：实测 1×1 这种退化矩形会被 DComp 直接判 E_INVALIDARG，所以先撑大再交上去。</summary>
    private const int MinUpdateSide = 32;

    /// <summary>
    /// 两次呈现的最小间隔，由设置里的「帧率限制」决定（60/90/120/240）。
    /// 每轮循环现取，改设置立即生效；真正的上限还受合成器 vblank 约束。
    /// </summary>
    private static long PresentIntervalTicks
    {
        get
        {
            int fps = InkSettings.MaxFps;
            return fps <= 0 ? 0 : Stopwatch.Frequency / fps;
        }
    }

    /// <summary>
    /// 实时笔锋（照抄 Inkeys 3 的 <c>ApplyLiveTipTaper</c>，Draw3.StrokeGeometry.cpp）。
    /// <para>收锋长度不是固定像素，而是"最后 <see cref="LiveTailSeconds"/> 秒"这段的弧长 ——
    /// 于是长度天然 = 速度 × 时间窗：写得快尾巴长、写得慢尾巴短、停住再抬几乎没有尾巴。
    /// 尖端收窄多少也按这段的长度 / 笔半径决定，短尾巴只轻微收，长尾巴收到
    /// <see cref="TaperTipScaleMax"/>。</para>
    /// </summary>
    private const double LiveTailSeconds = 0.055;   // Inkeys Fps60 profile 的 live_tail_duration_seconds
    private const float TaperTipScaleMax = 0.3f;    // 窗口够长（≥4 倍笔半径）时的尖端比例

    /// <summary>笔尖附近一起重画的采样数：32 点覆盖 55ms 收锋窗口。</summary>
    private const int TipDirtySamples = 32;

    /// <summary>
    /// 预测期内的刷新节拍（≈一帧）。没有新输入时也要按这个节拍醒来重算预测，
    /// 让预测段随"距最后一次输入的时间"逐帧缩回去 —— 详见 <see cref="UpdatePrediction"/>。
    /// </summary>
    private const int PredictTickMs = 8;

    /// <summary>预测段涂成品红（调试用）：启动前设环境变量 TSSUITE_PREDICT_DEBUG=1。</summary>
    private static readonly bool PredictDebug =
        Environment.GetEnvironmentVariable("TSSUITE_PREDICT_DEBUG") == "1";

    private long _lastPresentStamp;

    // ---- 调试浮层用的帧统计（渲染线程写，UI 线程读；x64 上 long 读写本身就是原子的） ----
    private long _busyTicks;      // 累计呈现耗时
    private long _lastCostTicks;  // 最近一帧呈现耗时

    // ---- DWM 合成同步（深度 1）：最近一次 Commit 的时刻与"还有帧在途"标记 ----
    private long _lastCommitStamp;
    private bool _commitPending;
    private int _syncLog;

    private const int D2D1_ANTIALIAS_MODE_ALIASED = 1;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    private readonly IntPtr _hwnd;
    private readonly int _originX, _originY;
    private int _width, _height;

    private readonly ManualResetEventSlim _initDone = new(false);
    private Thread? _thread;
    private volatile bool _ready;
    private volatile string _error = "";
    private bool _shutdown;

    // ---- 以下字段只在渲染线程上访问 ----
    private IntPtr _d3dDevice;      // 只用来给 ID2D1Factory1::CreateDevice 提供 IDXGIDevice
    private IntPtr _d3dContext;     // ULW GPU 路径的读回用（CopySubresourceRegion / Map）
    private IDCompositionDevice? _device;
    private IntPtr _target;
    private IntPtr _visual;
    private IntPtr _surface;

    /// <summary>true = 没有 DComp 时的 GPU 路径：D2D 画到纹理，再按脏区读回并用 ULW 上屏。</summary>
    private readonly bool _ulwMode;

    /// <summary>ULW 模式保留的 D2D 工厂（用来把 3D 纹理包成 D2D 渲染目标）。</summary>
    private IntPtr _d2dFactory;
    private IntPtr _ulwTexture;        // D2D 绘制目标纹理（B8G8R8A8，预乘）
    private IntPtr _ulwRenderTarget;   // 绑定到 _ulwTexture 的 ID2D1RenderTarget
    private IntPtr _ulwStaging;        // CPU 可读的 staging 纹理（只拷脏区）
    private IntPtr _ulwScreenDc, _ulwMemDc, _ulwDib, _ulwOldDib, _ulwBits;
    private int _ulwWidth, _ulwHeight;

    // ---- 纯 D3D11 实验渲染（只用于 ULW 路径）----
    private IntPtr _d3dRtv;           // 绑定 _ulwTexture 的渲染目标视图
    private IntPtr _d3dVtxShader, _d3dPxShader, _d3dInputLayout;
    private IntPtr _d3dBlendState, _d3dRasterState;
    private IntPtr _d3dVtxBuffer;     // 动态顶点缓冲（胶囊 quad）
    private int _d3dVtxCapacity;
    private int _d3dPipelineState;    // 0=未尝试 1=就绪 -1=失败（失败后本会话不再尝试，退回 D2D）

    /// <summary>
    /// 几何预览专用图层：独立的 Visual + Surface，盖在墨迹层上面。
    /// 按需挂载：只有在拖图形时这个 4K 表面才参与 DWM 合成，平时把它从 visual 树上摘掉，
    /// 省掉一整层全屏 alpha 合成的带宽（4K 下每帧约 33MB 的读）。
    /// </summary>
    private IntPtr _previewVisual;
    private IntPtr _previewSurface;
    private bool _previewMounted;
    /// <summary>最后一次预览已经收起，等本帧把表面清空后再摘掉 visual。</summary>
    private bool _previewUnmountPending;
    /// <summary>这块表面还没做过第一次 BeginDraw —— 那一帧必须覆盖整面，之后可以只画脏区。</summary>
    private bool _previewFirstFrame = true;

    private IntPtr _strokeStyle;   // 圆头圆角画笔样式（全局一份，设备无关）

    /// <summary>模型输出缓冲（只有渲染线程用，复用以免每帧分配）。</summary>
    private readonly List<InkSample> _modeled = new();

    /// <summary>探针定下来的绘制目标 IID（ID2D1DeviceContext 优先）。</summary>
    private Guid _beginIid;

    private readonly List<InkStroke> _strokes = new();
    private int _nextSplitId = 1_000_000;
    private readonly Stack<UndoEntry> _undo = new();
    private readonly Stack<UndoEntry> _redo = new();
    private readonly Dictionary<int, InkStroke> _active = new();

    /// <summary>几何拖动预览：按触点分开的临时笔画，不参与撤销，抬手时由宿主替换成正式笔画。</summary>
    private readonly Dictionary<int, InkStroke> _previews = new();
    private RectI _dirty = RectI.Empty;
    private RectI _previewDirty = RectI.Empty;
    private long _frames;
    private bool _loggedFirstFrame;
    private bool _loggedOutline;
    private int _slowPresentLog;
    private int _drawnBase;
    private int _skipLog;
    private string _dirtyWhy = "";

    /// <summary>D3D11 设备是不是硬件（false = WARP 软件光栅）。初始化完成前为 false。</summary>
    private volatile bool _hardwareGpu;

    // ---- 延迟探针：从"采样时刻"到"墨水提交给 DWM" ----
    // 不包含 DWM 合成相位（0~1 帧），所以它是可优化的那部分，做对比基线用。
    private readonly long[] _latency = new long[256];
    private int _latencyCount, _latencyIndex;
    private long _lastSampleTicks;

    // ---- 最近一次 [延迟] 统计的结果，缓存下来给调试浮层读（ticks） ----
    private long _latP50Ticks, _latP95Ticks, _latMaxTicks;

    // ---- "等上一帧被 DWM 合成"的耗时样本与 P50/P95，缓存给调试浮层（ticks） ----
    private readonly long[] _syncWaits = new long[256];
    private readonly long[] _syncScratch = new long[256];
    private int _syncCount, _syncIndex, _syncSinceSort;
    private long _syncP50Ticks, _syncP95Ticks;

    // ---- 呈现分段耗时（只记最近一次 Present，用来定位阻塞在哪个调用） ----
    private long _segBegin, _segDraw, _segEnd, _segCommit;

    /// <summary>每一次 Present 的总耗时（Stopwatch ticks），用于 P50/P95 汇总。</summary>
    private readonly long[] _presentCosts = new long[256];
    private int _presentCount, _presentIndex;

    // ---- 湿墨的预测尾巴（只在渲染线程访问）----
    private bool _predictActive;
    /// <summary>抬手确认窗口内冻结预测尾巴，不让它按 age 缩回。</summary>
    private bool _predictHold;

    /// <summary>当前活动笔画：预测要按它每帧重算（停手后逐帧缩回），所以得留着引用。</summary>
    private InkStroke? _liveStroke;

    /// <summary>预测折线（弧线外推出来的若干点，最后一个点宽度已收到 0.3 倍）。</summary>
    private readonly List<InkSample> _predictPts = new();

    /// <summary>本帧刚算出来的预测（与 _predictPts 比对，内容没变就不重画）。</summary>
    private readonly List<InkSample> _pendingPts = new();
    private RectI _predictBounds = RectI.Empty;

    /// <summary>预测段的实时收锋宽度（与 <see cref="_predictPts"/> 对齐；null = 用预测点自带的宽度）。</summary>
    private float[]? _predictWidths;

    public DCompInkLayer(IntPtr hwnd, int originX, int originY, int width, int height, bool ulwMode = false)
    {
        _hwnd = hwnd;
        _originX = originX;
        _originY = originY;
        _width = width;
        _height = height;
        _ulwMode = ulwMode;
    }

    public override string BackendName => _ulwMode
        ? "D2D 渲染 + UpdateLayeredWindow（无 DComp 的 GPU 路径）"
        : "DirectComposition 表面 + D2D（GPU 光栅化，DWM 合成）";

    /// <summary>是不是"无 DComp 的 GPU 路径"（D2D + ULW）。</summary>
    public bool IsUlwGpu => _ulwMode;
    public override string LastError => _error;
    public bool IsReady => _ready;

    /// <summary>是否拿到了硬件 D3D11 设备（false 表示退到了 WARP 软件光栅）。</summary>
    public bool IsHardwareGpu => _hardwareGpu;

    public override bool Initialize()
    {
        Log.Write($"DCompInkLayer: hwnd=0x{_hwnd.ToInt64():X} 原点=({_originX},{_originY}) 尺寸={_width}x{_height}");
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "Ink-Render" };
        _thread.Start();

        if (!_initDone.Wait(TimeSpan.FromSeconds(8)))
        {
            _error = "渲染线程初始化超时（8 秒）";
            Log.Write("DCompInkLayer: " + _error);
            return false;
        }
        return _ready;
    }

    // ================= 渲染线程 =================

    private void RenderLoop()
    {
        try
        {
            Log.Hr("CoInitializeEx(MTA)", CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED));

            if (CreateResources())
                _ready = true;
            _initDone.Set();
            if (!_ready)
                return;

            while (true)
            {
                // 有预测尾巴时不能无限期等：到点就按"距最后输入的时间"把预测缩回去并重画一帧
                if (_predictActive)
                {
                    if (Queue.TryTake(out InkCommand? pended, PredictTickMs))
                        Process(pended!);
                    // 没等到命令也继续往下走：Present 里会按"距最后输入的时间"把预测尾巴缩回去
                }
                else
                {
                    Process(Queue.Take());
                }

                while (Queue.TryTake(out InkCommand? more))
                    Process(more!);
                if (_shutdown)
                    break;

                // DWM 合成同步（深度 1 背压）：先等上一帧真正被合成完，再画下一帧。
                // 等待期间新输入都堆在队列里，醒来后下面这次 drain 会把它们合并成最新的一帧，
                // 所以不会比"卡在 BeginDraw 里等 surface 释放"更延迟。
                if (InkSettings.DwmSync && !_ulwMode)
                {
                    WaitLastCommitComposed();
                    while (Queue.TryTake(out InkCommand? fresh))
                        Process(fresh);
                    if (_shutdown)
                        break;
                }

                // 呈现节流：显示刷新只有 60~144Hz，同一帧里多提交几次不会更早被看到，
                // 只会让渲染线程被"每个输入样本一次 BeginDraw/EndDraw/Commit"拖满，
                // 反过来把墨迹越拖越靠后。等够一帧的同时把新到的样本一并吃掉，再只呈现最新状态。
                long due = _lastPresentStamp + PresentIntervalTicks;
                while (true)
                {
                    long remain = due - Stopwatch.GetTimestamp();
                    if (remain <= 0)
                        break;
                    int ms = (int)Math.Ceiling(remain * 1000.0 / Stopwatch.Frequency);
                    if (!Queue.TryTake(out InkCommand? newer, ms))
                        break;
                    Process(newer!);
                }
                if (_shutdown)
                    break;

                _lastPresentStamp = Stopwatch.GetTimestamp();   // 从呈现开始算间隔，别把呈现本身的耗时也算进去
                Present();
                NotePresentLatency();
            }
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding 之后 Take 会抛，属正常退出路径
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Write($"DCompInkLayer 渲染线程异常：{ex}");
            _initDone.Set();
        }
        finally
        {
            ReleaseAll();
            Log.Write($"DCompInkLayer: 渲染线程退出，共呈现 {_frames} 帧");
        }
    }

    /// <summary>
    /// 等上一帧 Commit 真正被 DWM 合成完（<c>IDCompositionDevice::WaitForCommitCompletion</c>）。
    /// <para>这是 DComp 版的"交换链深度 1"，参考 Inkeys 的思路：它的 240 帧只是 QPC 预算，
    /// 真正的垂直同步来自"Present 等上一帧被合成器取走"，而不是 <c>SyncInterval=1</c>。
    /// DComp 没有交换链，等 Commit 完成就是等价的背压：最多一帧在途，
    /// 下一次 BeginDraw 不会撞上 DWM 正在读 surface 而阻塞几十毫秒。</para>
    /// <para>只在"刚提交过、还在连续出帧"时等；停笔超过 ~30ms 就不等，
    /// 免得落笔第一帧被多拖一个合成周期，也避免窗口不合成时把渲染线程挂住。</para>
    /// </summary>
    private void WaitLastCommitComposed()
    {
        if (!_commitPending || _device is null)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_lastCommitStamp == 0 || now - _lastCommitStamp > Stopwatch.Frequency * 30 / 1000)
        {
            _commitPending = false;
            return;
        }

        _commitPending = false;
        long start = Stopwatch.GetTimestamp();
        int hr = _device.WaitForCommitCompletion();
        long cost = Stopwatch.GetTimestamp() - start;
        if (cost > 0)
            NoteSyncWait(cost);
        if (hr < 0 && _syncLog < 20)
        {
            _syncLog++;
            Log.Hr("IDCompositionDevice::WaitForCommitCompletion", hr);
        }
        else if (cost > Stopwatch.Frequency / 50 && _syncLog < 20)
        {
            _syncLog++;
            Log.Write($"[同步] 等上一帧合成 {Ms(cost):0.0}ms");
        }
    }

    /// <summary>
    /// 建 D3D11 设备。特性级别数组里带 FL11_1 时，<b>没有 D3D11.1 runtime</b> 的机器（Win7/2008R2
    /// 未装 Platform Update）会让整个调用返回 E_INVALIDARG —— 不是跳过这一项继续降级。
    /// 命中这个错误就去掉 11_1 再试一次，避免被误判成"显卡不支持"而直接放弃 D3D 路径。
    /// </summary>
    private static int CreateD3DDevice(int driverType, out IntPtr device, out int level, out IntPtr context)
    {
        int hr = D3D11CreateDevice(IntPtr.Zero, driverType, IntPtr.Zero,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, FeatureLevels, (uint)FeatureLevels.Length,
            D3D11_SDK_VERSION, out device, out level, out context);
        if (hr == Gfx.E_INVALIDARG)
        {
            Log.Write("FL11_1 被拒（本机无 D3D11.1 runtime）→ 去掉 11_1 重试");
            hr = D3D11CreateDevice(IntPtr.Zero, driverType, IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, FeatureLevelsNo11_1,
                (uint)FeatureLevelsNo11_1.Length, D3D11_SDK_VERSION,
                out device, out level, out context);
        }
        return hr;
    }

    private bool CreateResources()
    {        int hr = CreateD3DDevice(D3D_DRIVER_TYPE_HARDWARE, out IntPtr d3d, out int level, out IntPtr context);
        Log.Hr($"D3D11CreateDevice(硬件, FL=0x{level:X})", hr);
        _hardwareGpu = hr >= 0;

        // 硬件设备失败（老显卡/驱动/远程桌面）时退到 WARP（软件光栅化），呈现路径不变。
        if (hr < 0)
        {
            Log.Write("硬件 D3D11 设备失败 → 改试 WARP");
            hr = CreateD3DDevice(D3D_DRIVER_TYPE_WARP, out d3d, out level, out context);
            Log.Hr($"D3D11CreateDevice(WARP, FL=0x{level:X})", hr);
        }
        if (hr < 0)
        {
            _error = $"D3D11CreateDevice 失败 (0x{hr:X8})";
            return false;
        }
        _d3dDevice = d3d;
        _d3dContext = context;
        Log.Write("适配器=" + DescribeAdapter(d3d));

        if (_ulwMode)
        {
            // 无 DComp 的 GPU 路径（Win7 等）：和 DComp 后端共用同一套 D2D 绘制代码，
            // 区别只在"画去哪、怎么上屏" —— 画到离屏纹理，只把脏区读回 CPU，再 UpdateLayeredWindow。
            if (!CreateD2DDevice(d3d, out IntPtr ulwD2DDevice, keepFactory: true))
                return false;
            Vtbl.Release(ulwD2DDevice);          // ULW 只用工厂把纹理包成渲染目标，不需要 ID2D1Device
            if (!CreateUlwResources())
                return false;
            _dirty = new RectI(0, 0, _width, _height);
            Log.Write("ULW GPU 路径就绪（D2D 纹理渲染 → 脏区读回 → UpdateLayeredWindow）");
            return true;
        }

        Vtbl.Release(context);                // DComp 路径不需要立即上下文
        _d3dContext = IntPtr.Zero;
        if (!CreateD2DDevice(d3d, out IntPtr d2dDevice))
            return false;

        Guid iidDevice = IID_IDCompositionDevice;
        hr = DCompositionCreateDevice2(d2dDevice, ref iidDevice, out IntPtr devicePtr);
        Log.Hr("DCompositionCreateDevice2(ID2D1Device)", hr);
        Vtbl.Release(d2dDevice);          // DComp 设备自己会持有渲染设备，这里放掉我们这份引用
        if (hr < 0)
        {
            _error = $"DCompositionCreateDevice2 失败 (0x{hr:X8})";
            return false;
        }
        _device = new IDCompositionDevice(devicePtr);

        hr = _device.CreateTargetForHwnd(_hwnd, true, out _target);
        Log.Hr($"CreateTargetForHwnd(topmost=true) ptr=0x{_target.ToInt64():X}", hr);
        if (hr < 0 || _target == IntPtr.Zero)
        {
            _error = $"CreateTargetForHwnd 失败 (0x{hr:X8})";
            return false;
        }

        hr = _device.CreateVisual(out _visual);
        Log.Hr($"CreateVisual ptr=0x{_visual.ToInt64():X}", hr);
        if (hr < 0 || _visual == IntPtr.Zero)
        {
            _error = $"CreateVisual 失败 (0x{hr:X8})";
            return false;
        }

        if (!CreateSurface())
            return false;

        // IDCompositionTarget::SetRoot（槽位 3）
        var setRoot = Vtbl.Slot<Vtbl.D1>(_target, Gfx.SlotTargetSetRoot);
        hr = setRoot(_target, _visual);
        Log.Hr("Target::SetRoot(visual)", hr);

        // IDCompositionVisual::SetContent（槽位 15）
        var setContent = Vtbl.Slot<Vtbl.D1>(_visual, Gfx.SlotVisualSetContent);
        hr = setContent(_visual, _surface);
        Log.Hr("Visual::SetContent(surface)", hr);
        if (hr < 0)
        {
            _error = $"Visual::SetContent 失败 (0x{hr:X8})";
            return false;
        }

        // 预览层不在这里建：4K 表面一直挂在 visual 树上会让 DWM 每帧多合成一层全屏 alpha。
        // 等真正出现几何预览时再按需挂载（见 EnsurePreviewLayer）。

        hr = _device.Commit();
        Log.Hr("IDCompositionDevice::Commit", hr);
        if (hr < 0)
        {
            _error = $"Commit 失败 (0x{hr:X8})";
            return false;
        }

        // 探针：真正试一次 BeginDraw。只有它能成功才算这条后端可用 ——
        // 否则 Initialize 直接失败让上层回退到 WPF 层，避免出现"初始化成功但一帧都画不出来"的黑洞。
        if (!ProbeBeginDraw())
            return false;

        _dirtyWhy = "首帧";
        _dirty = new RectI(0, 0, _width, _height);   // 首帧把整面清干净
        return true;
    }

    /// <summary>
    /// D3D11 设备 → IDXGIDevice → ID2D1Factory1::CreateDevice → ID2D1Device。
    /// DComp 设备必须由这个 ID2D1Device 创建，BeginDraw 才愿意给 ID2D1DeviceContext。
    /// </summary>
    private bool CreateD2DDevice(IntPtr d3d, out IntPtr d2dDevice, bool keepFactory = false)
    {
        d2dDevice = IntPtr.Zero;

        Guid iidFactory = IID_ID2D1Factory1;
        int hr = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, ref iidFactory, IntPtr.Zero, out IntPtr factory);
        Log.Hr($"D2D1CreateFactory(ID2D1Factory1) ptr=0x{factory.ToInt64():X}", hr);
        if (hr < 0 || factory == IntPtr.Zero)
        {
            _error = $"D2D1CreateFactory 失败 (0x{hr:X8})";
            return false;
        }

        bool factoryMoved = false;
        IntPtr dxgiDevice = IntPtr.Zero;
        try
        {
            dxgiDevice = QueryDxgiDevice(d3d);
            if (dxgiDevice == IntPtr.Zero)
            {
                _error = "ID3D11Device 拿不到 IDXGIDevice";
                return false;
            }

            var createDevice = Vtbl.Slot<Vtbl.FactoryCreateDevice>(factory, Gfx.Factory.CreateDevice);
            hr = createDevice(factory, dxgiDevice, out IntPtr created);
            Log.Hr($"ID2D1Factory1::CreateDevice ptr=0x{created.ToInt64():X}", hr);
            if (hr < 0 || created == IntPtr.Zero)
            {
                _error = $"ID2D1Factory1::CreateDevice 失败 (0x{hr:X8})";
                return false;
            }
            d2dDevice = created;
            _strokeStyle = CreateRoundStrokeStyle(factory);
            // 工厂一律留着：ULW 路径要用它建 DXGI 表面渲染目标；
            // 轮廓填充（FillGeometry）也要用它 CreatePathGeometry，两条路径都需要。
            _d2dFactory = factory;
            factoryMoved = true;
            _ = keepFactory;
            return true;
        }
        finally
        {
            Vtbl.Release(dxgiDevice);
            if (!factoryMoved)
                Vtbl.Release(factory);
        }
    }

    /// <summary>圆头 + 圆角的画笔样式。笔迹被拆成很多段 DrawLine，平头端点会在拐点处露缺口（看起来"断开"）。</summary>
    private static IntPtr CreateRoundStrokeStyle(IntPtr factory)
    {
        var props = Gfx.RoundStrokeStyle;
        var create = Vtbl.Slot<Vtbl.FactoryCreateStrokeStyle>(factory, Gfx.Factory.CreateStrokeStyle);
        int hr = create(factory, ref props, IntPtr.Zero, 0, out IntPtr style);
        Log.Hr($"ID2D1Factory::CreateStrokeStyle(圆头圆角) ptr=0x{style.ToInt64():X}", hr);
        return hr < 0 ? IntPtr.Zero : style;
    }

    /// <summary>ID3D11Device 裸指针 QI 出 IDXGIDevice（调用方负责 Release）。</summary>
    private static IntPtr QueryDxgiDevice(IntPtr d3d)
    {
        Guid iid = IID_IDXGIDevice;
        var queryInterface = Vtbl.Slot<Vtbl.QueryInterface>(d3d, 0);
        int hr = queryInterface(d3d, ref iid, out IntPtr dxgiDevice);
        Log.Hr("ID3D11Device → IDXGIDevice", hr);
        return hr < 0 ? IntPtr.Zero : dxgiDevice;
    }

    /// <summary>
    /// 记一行适配器信息。4K 全屏 DComp 表面每帧要过 DWM 合成，如果这里是软件/虚拟适配器
    /// （Basic Render Driver / 虚拟机 SVGA / DisplayLink），呈现耗时就会被合成拖到几十毫秒，
    /// 这时"每帧耗时高"不是绘制代码的问题。只打一次，方便对日志。
    /// </summary>
    private static string DescribeAdapter(IntPtr d3d)
    {
        Guid iid = IID_IDXGIDevice;
        var queryInterface = Vtbl.Slot<Vtbl.QueryInterface>(d3d, 0);
        if (queryInterface(d3d, ref iid, out IntPtr dxgi) < 0 || dxgi == IntPtr.Zero)
            return "未知（拿不到 IDXGIDevice）";

        IntPtr adapter = IntPtr.Zero;
        IntPtr desc = Marshal.AllocHGlobal(304);      // DXGI_ADAPTER_DESC 在 x64 下 304 字节
        try
        {
            if (Vtbl.Slot<Vtbl.DOutPtr>(dxgi, 7)(dxgi, out adapter) < 0 || adapter == IntPtr.Zero)
                return "未知（拿不到 IDXGIAdapter）";
            if (Vtbl.Slot<Vtbl.AdapterGetDesc>(adapter, 8)(adapter, desc) < 0)
                return "未知（GetDesc 失败）";

            string name = (Marshal.PtrToStringUni(desc, 128) ?? "").TrimEnd('\0');
            uint vendor = (uint)Marshal.ReadInt32(desc, 256);
            uint deviceId = (uint)Marshal.ReadInt32(desc, 260);
            long vram = Marshal.ReadInt64(desc, 272);
            return $"{name} vendor=0x{vendor:X4} device=0x{deviceId:X4} 专用显存={vram / (1024 * 1024)}MB";
        }
        finally
        {
            Marshal.FreeHGlobal(desc);
            Vtbl.Release(adapter);
            Vtbl.Release(dxgi);
        }
    }

    /// <summary>
    /// 依次用候选 IID 试一次 BeginDraw，命中即定下绘制目标类型。
    /// 两条都失败就返回 false，让上层回退 WPF 层（说明这台机器拿不到 GPU 绘制上下文）。
    /// </summary>
    private bool ProbeBeginDraw()
    {
        IntPtr rectMem = Marshal.AllocHGlobal(Marshal.SizeOf<RECT>());
        try
        {
            Marshal.StructureToPtr(new RECT(0, 0, _width, _height), rectMem, false);
            var beginDraw = Vtbl.Slot<Vtbl.DWithGuidRef>(_surface, Gfx.SlotSurfaceBeginDraw);

            foreach (Guid candidate in Gfx.BeginDrawCandidates)
            {
                Guid iid = candidate;
                int hr = beginDraw(_surface, rectMem, ref iid, out IntPtr obj, out _);
                Log.Write($"探针 BeginDraw(整面, IID={candidate}) hr=0x{hr:X8}");
                if (hr < 0 || obj == IntPtr.Zero)
                    continue;

                Marshal.Release(obj);
                _beginIid = candidate;
                var endDraw = Vtbl.Slot<Vtbl.D0>(_surface, Gfx.SlotSurfaceEndDraw);
                Log.Hr("探针 EndDraw", endDraw(_surface));
                _device!.Commit();
                Log.Write("BeginDraw 通路 = D2D（GPU 光栅化）");
                return true;
            }

            _error = "IDCompositionSurface::BeginDraw 拿不到 D2D 绘制目标";
            Log.Write("探针失败：" + _error);
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(rectMem);
        }
    }

    private bool CreateSurface()
    {
        int hr = _device!.CreateSurface((uint)_width, (uint)_height,
            DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED, out IntPtr surface);
        Log.Hr($"CreateSurface({_width}x{_height}, B8G8R8A8 预乘) ptr=0x{surface.ToInt64():X}", hr);
        if (hr < 0 || surface == IntPtr.Zero)
        {
            _error = $"CreateSurface 失败 (0x{hr:X8})";
            return false;
        }
        Vtbl.Release(_surface);
        _surface = surface;
        return true;
    }

    /// <summary>
    /// 几何预览专用图层：自己的 Visual + Surface，作为墨迹 visual 的子节点盖在上面。
    /// 拖动图形时只重画这一层，底下的墨迹表面保持不动。
    ///
    /// <para><b>按需挂载</b>：4K 表面即使全透明，只要挂在 visual 树上，DWM 每帧都要把它采样一遍，
    /// 白白吃掉一条全屏 alpha 合成的带宽。所以没有几何预览时用 <see cref="UnmountPreviewLayer"/>
    /// 把它摘掉，真正拖图形时再挂回来；表面本身保留复用，不重建。</para>
    /// </summary>
    private bool EnsurePreviewLayer()
    {
        if (_ulwMode)
            return true;            // ULW 路径把预览画在同一张纹理里，没有独立图层
        if (_previewMounted)
            return true;

        if (_previewVisual == IntPtr.Zero)
        {
            int hr = _device!.CreateVisual(out _previewVisual);
            Log.Hr($"CreatePreviewVisual ptr=0x{_previewVisual.ToInt64():X}", hr);
            if (hr < 0 || _previewVisual == IntPtr.Zero)
            {
                _error = $"预览 CreateVisual 失败 (0x{hr:X8})";
                return false;
            }
        }

        if (_previewSurface == IntPtr.Zero && !CreatePreviewSurface())
            return false;

        var setContent = Vtbl.Slot<Vtbl.D1>(_previewVisual, Gfx.SlotVisualSetContent);
        int hr2 = setContent(_previewVisual, _previewSurface);
        if (hr2 < 0)
        {
            _error = $"预览 SetContent 失败 (0x{hr2:X8})";
            return false;
        }

        var addVisual = Vtbl.Slot<Vtbl.VisualAddVisual>(_visual, Gfx.SlotVisualAddVisual);
        hr2 = addVisual(_visual, _previewVisual, 1, IntPtr.Zero);   // insertAbove=TRUE
        Log.Hr("Visual::AddVisual(preview)", hr2);
        if (hr2 < 0)
        {
            _error = $"AddVisual(预览) 失败 (0x{hr2:X8})";
            return false;
        }

        _previewMounted = true;
        _previewUnmountPending = false;
        // 非虚拟表面的**第一次** BeginDraw 必须覆盖整个表面，否则 E_INVALIDARG。
        if (_previewFirstFrame)
            _previewDirty = new RectI(0, 0, _width, _height);
        return true;
    }

    /// <summary>把预览 visual 从树上摘掉（表面内容先由 Present 清空，避免下次挂载残留旧图形）。</summary>
    private void UnmountPreviewLayer()
    {
        _previewUnmountPending = false;
        if (!_previewMounted || _previewVisual == IntPtr.Zero)
            return;

        var removeVisual = Vtbl.Slot<Vtbl.D1>(_visual, Gfx.SlotVisualRemoveVisual);
        int hr = removeVisual(_visual, _previewVisual);
        if (hr < 0)
        {
            Log.Hr("Visual::RemoveVisual(preview)", hr);
            return;
        }
        _previewMounted = false;
        Log.Write("预览层已摘除（不再参与合成）");
    }

    private bool CreatePreviewSurface()
    {
        int hr = _device!.CreateSurface((uint)_width, (uint)_height,
            DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED, out IntPtr surface);
        Log.Hr($"预览 CreateSurface({_width}x{_height}) ptr=0x{surface.ToInt64():X}", hr);
        if (hr < 0 || surface == IntPtr.Zero)
        {
            _error = $"预览 CreateSurface 失败 (0x{hr:X8})";
            return false;
        }
        Vtbl.Release(_previewSurface);
        _previewSurface = surface;
        _previewFirstFrame = true;
        return true;
    }

    // ================= ULW GPU 路径（无 DComp 时的呈现） =================

    /// <summary>
    /// 建 ULW 路径离屏纹理、D2D 渲染目标、只看脏区的 staging 纹理和 DIB。
    /// 绘制仍在 GPU 上（和 DComp 同一套 Draw），只有提交时把脏区读回 CPU。
    /// </summary>
    private bool CreateUlwResources()
    {
        ReleaseUlwResources();

        if (!CreateUlwTexture(_width, _height, Gfx.D3D11_USAGE_DEFAULT, Gfx.D3D11_BIND_RENDER_TARGET, 0,
                out _ulwTexture))
            return false;
        if (!CreateUlwTexture(_width, _height, Gfx.D3D11_USAGE_STAGING, 0, Gfx.D3D11_CPU_ACCESS_READ,
                out _ulwStaging))
            return false;

        // D3D 纹理 → IDXGISurface → D2D 渲染目标（B8G8R8A8 预乘，和 DComp 的表面格式一致）。
        Guid iid = Gfx.IID_IDXGISurface;
        var query = Vtbl.Slot<Vtbl.QueryInterface>(_ulwTexture, 0);
        int hr = query(_ulwTexture, ref iid, out IntPtr surface);
        if (hr < 0 || surface == IntPtr.Zero)
        {
            _error = $"纹理拿不到 IDXGISurface (0x{hr:X8})";
            Log.Write(_error);
            return false;
        }
        try
        {
            var props = new Gfx.D2D1_RENDER_TARGET_PROPERTIES
            {
                Type = 0,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
                DpiX = 96f,
                DpiY = 96f,
                Usage = 0,
                MinLevel = 0,
            };
            var create = Vtbl.Slot<Vtbl.FactoryCreateDxgiSurfaceRenderTarget>(_d2dFactory,
                Gfx.SlotFactoryCreateDxgiSurfaceRenderTarget);
            hr = create(_d2dFactory, surface, ref props, out _ulwRenderTarget);
            Log.Hr($"CreateDxgiSurfaceRenderTarget({_width}x{_height})", hr);
            if (hr < 0 || _ulwRenderTarget == IntPtr.Zero)
            {
                _error = $"CreateDxgiSurfaceRenderTarget 失败 (0x{hr:X8})";
                return false;
            }
        }
        finally
        {
            Vtbl.Release(surface);
        }

        // DIB + memory DC 就是分层窗口的持久画布：ULW 只更新脏区，其余像素沿用上一帧。
        _ulwScreenDc = Gdi.GetDC(IntPtr.Zero);
        if (_ulwScreenDc == IntPtr.Zero)
        {
            _error = "ULW GetDC 失败";
            return false;
        }
        _ulwMemDc = Gdi.CreateCompatibleDC(_ulwScreenDc);
        if (_ulwMemDc == IntPtr.Zero)
        {
            _error = "ULW CreateCompatibleDC 失败";
            return false;
        }

        var bmi = new Gdi.BITMAPINFO
        {
            bmiHeader = new Gdi.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Gdi.BITMAPINFOHEADER>(),
                biWidth = _width,
                biHeight = -_height,      // 负高度 = top-down，和 D3D 行方向一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };
        _ulwDib = Gdi.CreateDIBSection(_ulwScreenDc, ref bmi, 0, out _ulwBits, IntPtr.Zero, 0);
        if (_ulwDib == IntPtr.Zero || _ulwBits == IntPtr.Zero)
        {
            _error = "ULW CreateDIBSection 失败";
            return false;
        }
        _ulwOldDib = Gdi.SelectObject(_ulwMemDc, _ulwDib);

        _ulwWidth = _width;
        _ulwHeight = _height;
        Log.Write($"ULW 呈现资源就绪：{_ulwWidth}x{_ulwHeight}（纹理 + staging + DIB）");
        return true;
    }

    private bool CreateUlwTexture(int width, int height, int usage, int bindFlags, int cpuAccess, out IntPtr texture)
    {
        texture = IntPtr.Zero;
        var desc = new Gfx.D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleCount = 1,
            SampleQuality = 0,
            Usage = usage,
            BindFlags = bindFlags,
            CPUAccessFlags = cpuAccess,
            MiscFlags = 0,
        };
        var create = Vtbl.Slot<Vtbl.DeviceCreateTexture2D>(_d3dDevice, Gfx.SlotDeviceCreateTexture2D);
        int hr = create(_d3dDevice, ref desc, IntPtr.Zero, out IntPtr created);
        Log.Hr($"CreateTexture2D({width}x{height} usage={usage}) ptr=0x{created.ToInt64():X}", hr);
        if (hr < 0 || created == IntPtr.Zero)
        {
            _error = $"CreateTexture2D 失败 (0x{hr:X8})";
            return false;
        }
        texture = created;
        return true;
    }

    private void ReleaseUlwResources()
    {
        ReleaseD3DPipeline();
        Vtbl.Release(_ulwRenderTarget);
        Vtbl.Release(_ulwTexture);
        Vtbl.Release(_ulwStaging);
        _ulwRenderTarget = IntPtr.Zero;
        _ulwTexture = IntPtr.Zero;
        _ulwStaging = IntPtr.Zero;

        if (_ulwMemDc != IntPtr.Zero && _ulwOldDib != IntPtr.Zero)
            Gdi.SelectObject(_ulwMemDc, _ulwOldDib);
        _ulwOldDib = IntPtr.Zero;
        if (_ulwDib != IntPtr.Zero)
        {
            Gdi.DeleteObject(_ulwDib);
            _ulwDib = IntPtr.Zero;
        }
        if (_ulwMemDc != IntPtr.Zero)
        {
            Gdi.DeleteDC(_ulwMemDc);
            _ulwMemDc = IntPtr.Zero;
        }
        if (_ulwScreenDc != IntPtr.Zero)
        {
            Gdi.ReleaseDC(IntPtr.Zero, _ulwScreenDc);
            _ulwScreenDc = IntPtr.Zero;
        }
        _ulwBits = IntPtr.Zero;
        _ulwWidth = 0;
        _ulwHeight = 0;
    }

    /// <summary>
    /// ULW 呈现：整张纹理先清空，只重画脏区里的内容（正式笔画 + 预测 + 几何预览），
    /// 然后把这块脏区从 GPU 拷到 staging、贴进 DIB，最后 UpdateLayeredWindowIndirect 只提交这一块。
    /// 只有"脏区读回"过 CPU，绘制/合成全在 D2D 上，和 DComp 后端的视觉效果一致。
    /// </summary>
    private unsafe void PresentUlw()
    {
        if (_ulwRenderTarget == IntPtr.Zero || _ulwTexture == IntPtr.Zero || _ulwStaging == IntPtr.Zero
            || _ulwMemDc == IntPtr.Zero || _ulwBits == IntPtr.Zero)
            return;

        bool baseDirty = !_dirty.IsEmpty;
        bool previewDirty = !_previewDirty.IsEmpty;
        if (!baseDirty && !previewDirty)
            return;

        RectI dirty = baseDirty && previewDirty
            ? RectI.Union(_dirty, _previewDirty)
            : baseDirty ? _dirty : _previewDirty;
        dirty = dirty.Clamp(_width, _height);
        _dirty = RectI.Empty;
        _previewDirty = RectI.Empty;

        // 尺寸变了但资源没跟上（正常会走 CmdResize）：这里重建一次兜底。
        if (_ulwWidth != _width || _ulwHeight != _height)
        {
            if (!CreateUlwResources())
                return;
            dirty = new RectI(0, 0, _width, _height);
        }

        long presentStart = Stopwatch.GetTimestamp();
        int hr = 0;

        // 实验开关：纯 D3D11 三角形渲染（失败自动退回下面的 D2D 路径）。
        bool d3dDrawn = false;
        if (InkSettings.D3DRender)
            d3dDrawn = DrawD3D(dirty);

        if (!d3dDrawn)
        {
            var beginDraw = Vtbl.Slot<Vtbl.V0>(_ulwRenderTarget, Gfx.Rt.BeginDraw);
            beginDraw(_ulwRenderTarget);
            try
            {
                // offset = 脏区左上角：和 DComp 的语义一致，世界坐标 1:1 落在纹理里的屏幕位置，
                // 后面读回时就能按同一块矩形从纹理里拷贝（如果传 0,0 内容会被平移到纹理原点，拷出来是空的）。
                Draw(_ulwRenderTarget, dirty, new POINT { X = dirty.L, Y = dirty.T }, drawBase: true, drawPreviews: true);
            }
            catch (Exception ex)
            {
                Log.Write($"ULW 绘制异常：{ex}");
            }
            var endDraw = Vtbl.Slot<Vtbl.RtEndDraw>(_ulwRenderTarget, Gfx.Rt.EndDraw);
            hr = endDraw(_ulwRenderTarget, IntPtr.Zero, IntPtr.Zero);
            if (hr < 0)
            {
                Log.Hr("ULW ID2D1RenderTarget::EndDraw", hr);
                _dirty = RectI.Union(_dirty, dirty);
                return;
            }
        }

        // 只把这个脏区从 GPU 纹理拷到 staging。
        var box = new Gfx.D3D11_BOX
        {
            Left = dirty.L,
            Top = dirty.T,
            Front = 0,
            Right = dirty.R,
            Bottom = dirty.B,
            Back = 1,
        };
        var copy = Vtbl.Slot<Vtbl.ContextCopySubresourceRegion>(_d3dContext, Gfx.SlotContextCopySubresourceRegion);
        copy(_d3dContext, _ulwStaging, 0, dirty.L, dirty.T, 0, _ulwTexture, 0, ref box);

        var mapped = default(Gfx.D3D11_MAPPED_SUBRESOURCE);
        var map = Vtbl.Slot<Vtbl.ContextMap>(_d3dContext, Gfx.SlotContextMap);
        hr = map(_d3dContext, _ulwStaging, 0, Gfx.D3D11_MAP_READ, 0, ref mapped);
        if (hr < 0 || mapped.Data == IntPtr.Zero)
        {
            Log.Hr("ULW Map(staging)", hr);
            _dirty = RectI.Union(_dirty, dirty);
            return;
        }

        // 逐行贴进 DIB（纹理行距和 DIB 行距都不等于脏区宽度）。
        int rowBytes = (dirty.R - dirty.L) * 4;
        int dibStride = _ulwWidth * 4;
        for (int y = dirty.T; y < dirty.B; y++)
        {
            IntPtr srcRow = IntPtr.Add(mapped.Data, y * mapped.RowPitch + dirty.L * 4);
            IntPtr dstRow = IntPtr.Add(_ulwBits, y * dibStride + dirty.L * 4);
            Buffer.MemoryCopy((void*)srcRow, (void*)dstRow, rowBytes, rowBytes);
        }

        var unmap = Vtbl.Slot<Vtbl.ContextUnmap>(_d3dContext, Gfx.SlotContextUnmap);
        unmap(_d3dContext, _ulwStaging, 0);

        // ULW 只提交脏区：分层窗口里其余像素保持上一帧，不需要整屏上传。
        var dstPoint = new Gdi.POINT(_originX, _originY);
        var srcPoint = new Gdi.POINT(0, 0);
        var size = new Gdi.SIZE(_ulwWidth, _ulwHeight);
        var rect = new Gfx.RECT(dirty.L, dirty.T, dirty.R, dirty.B);
        var blend = new Gdi.BLENDFUNCTION
        {
            BlendOp = Gdi.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = Gdi.AC_SRC_ALPHA,
        };
        var info = new Gdi.UPDATELAYEREDWINDOWINFO
        {
            cbSize = sizeof(Gdi.UPDATELAYEREDWINDOWINFO),
            hdcDst = IntPtr.Zero,
            pptDst = (IntPtr)(&dstPoint),
            psize = (IntPtr)(&size),
            hdcSrc = _ulwMemDc,
            pptSrc = (IntPtr)(&srcPoint),
            crKey = 0,
            pblend = (IntPtr)(&blend),
            dwFlags = Gdi.ULW_ALPHA,
            prcDirty = (IntPtr)(&rect),
        };
        if (!Gdi.UpdateLayeredWindowIndirect(_hwnd, ref info))
        {
            int err = Marshal.GetLastWin32Error();
            Log.Write($"UpdateLayeredWindowIndirect 失败，Win32 错误 {err}");
            _dirty = RectI.Union(_dirty, dirty);
        }

        if (!_loggedFirstFrame)
        {
            _loggedFirstFrame = true;
            Log.Write($"[首帧] ULW 脏区=({dirty.L},{dirty.T},{dirty.R},{dirty.B}) "
                    + $"笔画={_strokes.Count} 通路={(d3dDrawn ? "D3D11+ULW" : "D2D+ULW")}");
        }

        long cost = Stopwatch.GetTimestamp() - presentStart;
        _lastCostTicks = cost;
        _busyTicks += cost;
        if (cost > Stopwatch.Frequency / 100 && _slowPresentLog < 20)
        {
            _slowPresentLog++;
            Log.Write($"[呈现] {cost * 1000.0 / Stopwatch.Frequency:0.0}ms "
                    + $"ULW区={dirty.R - dirty.L}x{dirty.B - dirty.T} 笔画={_strokes.Count}");
        }

        _frames++;
        if (_frames % 600 == 0)
            ReportLatency();
    }

    // ================= 纯 D3D11 实验渲染 =================

    /// <summary>
    /// 建 D3D11 绘制流水线（RTV、两个着色器、输入布局、混合/光栅状态）。
    /// 一次失败就记 -1，本会话都退回 D2D，不会每帧重试。
    /// </summary>
    private unsafe bool EnsureD3DPipeline()
    {
        if (_d3dPipelineState == 1)
            return true;
        if (_d3dPipelineState == -1)
            return false;
        if (_d3dDevice == IntPtr.Zero || _ulwTexture == IntPtr.Zero)
            return false;

        int hr = Vtbl.Slot<Vtbl.DeviceCreateRenderTargetView>(_d3dDevice, Gfx.SlotDeviceCreateRenderTargetView)(
            _d3dDevice, _ulwTexture, IntPtr.Zero, out _d3dRtv);
        Log.Hr("D3D11 CreateRenderTargetView", hr);
        if (hr < 0 || _d3dRtv == IntPtr.Zero)
            return FailD3DPipeline();

        byte[] vs = D3D11StrokeShaders.VertexBytes;
        byte[] ps = D3D11StrokeShaders.PixelBytes;
        fixed (byte* pvs = vs, pps = ps)
        {
            var createVs = Vtbl.Slot<Vtbl.DeviceCreateShader>(_d3dDevice, Gfx.SlotDeviceCreateVertexShader);
            hr = createVs(_d3dDevice, (IntPtr)pvs, (IntPtr)vs.Length, IntPtr.Zero, out _d3dVtxShader);
            Log.Hr("D3D11 CreateVertexShader", hr);
            if (hr < 0 || _d3dVtxShader == IntPtr.Zero)
                return FailD3DPipeline();

            var createPs = Vtbl.Slot<Vtbl.DeviceCreateShader>(_d3dDevice, Gfx.SlotDeviceCreatePixelShader);
            hr = createPs(_d3dDevice, (IntPtr)pps, (IntPtr)ps.Length, IntPtr.Zero, out _d3dPxShader);
            Log.Hr("D3D11 CreatePixelShader", hr);
            if (hr < 0 || _d3dPxShader == IntPtr.Zero)
                return FailD3DPipeline();

            // 顶点布局：pos(裁剪空间 xy) + a + b + w0/w1 + 预乘 rgba
            string[] names = { "POSITION", "TEXCOORD", "TEXCOORD", "TEXCOORD", "COLOR" };
            int[] semIndex = { 0, 0, 1, 2, 0 };
            int[] formats =
            {
                Gfx.DXGI_FORMAT_R32G32_FLOAT, Gfx.DXGI_FORMAT_R32G32_FLOAT,
                Gfx.DXGI_FORMAT_R32G32_FLOAT, Gfx.DXGI_FORMAT_R32G32_FLOAT,
                Gfx.DXGI_FORMAT_R32G32B32A32_FLOAT,
            };
            int[] offsets = { 0, 8, 16, 24, 32 };
            var elements = new Gfx.D3D11_INPUT_ELEMENT_DESC[names.Length];
            var namePtrs = new IntPtr[names.Length];
            IntPtr elementsMem = IntPtr.Zero;
            try
            {
                int stride = Marshal.SizeOf<Gfx.D3D11_INPUT_ELEMENT_DESC>();
                elementsMem = Marshal.AllocHGlobal(stride * names.Length);
                for (int i = 0; i < names.Length; i++)
                {
                    namePtrs[i] = Marshal.StringToHGlobalAnsi(names[i]);
                    elements[i] = new Gfx.D3D11_INPUT_ELEMENT_DESC
                    {
                        SemanticName = namePtrs[i],
                        SemanticIndex = semIndex[i],
                        Format = formats[i],
                        InputSlot = 0,
                        AlignedByteOffset = offsets[i],
                        InputSlotClass = 0,
                        InstanceDataStepRate = 0,
                    };
                    Marshal.StructureToPtr(elements[i], IntPtr.Add(elementsMem, i * stride), false);
                }
                var createLayout = Vtbl.Slot<Vtbl.DeviceCreateInputLayout>(_d3dDevice, Gfx.SlotDeviceCreateInputLayout);
                hr = createLayout(_d3dDevice, elementsMem, elements.Length, (IntPtr)pvs, (IntPtr)vs.Length, out _d3dInputLayout);
                Log.Hr("D3D11 CreateInputLayout", hr);
                if (hr < 0 || _d3dInputLayout == IntPtr.Zero)
                    return FailD3DPipeline();
            }
            finally
            {
                foreach (IntPtr p in namePtrs)
                    if (p != IntPtr.Zero)
                        Marshal.FreeHGlobal(p);
                if (elementsMem != IntPtr.Zero)
                    Marshal.FreeHGlobal(elementsMem);
            }
        }

        // 预乘 alpha：src=ONE, dst=1-src.a，颜色在 CPU 端已经预乘。
        var rtBlend = new Gfx.D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = 1,
            SrcBlend = Gfx.D3D11_BLEND_ONE,
            DestBlend = Gfx.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = Gfx.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = Gfx.D3D11_BLEND_ONE,
            DestBlendAlpha = Gfx.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOpAlpha = Gfx.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = 0x0F,
        };
        var blend = new Gfx.D3D11_BLEND_DESC
        {
            AlphaToCoverageEnable = 0,
            IndependentBlendEnable = 0,
            Rt0 = rtBlend, Rt1 = rtBlend, Rt2 = rtBlend, Rt3 = rtBlend,
            Rt4 = rtBlend, Rt5 = rtBlend, Rt6 = rtBlend, Rt7 = rtBlend,
        };
        var createBlend = Vtbl.Slot<Vtbl.DeviceCreateBlendState>(_d3dDevice, Gfx.SlotDeviceCreateBlendState);
        hr = createBlend(_d3dDevice, ref blend, out _d3dBlendState);
        Log.Hr("D3D11 CreateBlendState", hr);
        if (hr < 0 || _d3dBlendState == IntPtr.Zero)
            return FailD3DPipeline();

        var raster = new Gfx.D3D11_RASTERIZER_DESC
        {
            FillMode = Gfx.D3D11_FILL_SOLID,
            CullMode = Gfx.D3D11_CULL_NONE,
            FrontCounterClockwise = 0,
            DepthBias = 0,
            DepthBiasClamp = 0f,
            SlopeScaledDepthBias = 0f,
            DepthClipEnable = 1,
            ScissorEnable = 0,
            MultisampleEnable = 0,
            AntialiasedLineEnable = 0,
        };
        var createRaster = Vtbl.Slot<Vtbl.DeviceCreateRasterizerState>(_d3dDevice, Gfx.SlotDeviceCreateRasterizerState);
        hr = createRaster(_d3dDevice, ref raster, out _d3dRasterState);
        Log.Hr("D3D11 CreateRasterizerState", hr);
        if (hr < 0 || _d3dRasterState == IntPtr.Zero)
            return FailD3DPipeline();

        _d3dPipelineState = 1;
        Log.Write("纯 D3D11 渲染流水线就绪（胶囊 quad + 1px SDF 反锯齿）");
        return true;
    }

    private bool FailD3DPipeline()
    {
        Log.Write("纯 D3D11 流水线创建失败 → 本次运行退回 D2D 渲染");
        ReleaseD3DPipeline();
        _d3dPipelineState = -1;      // 释放会把状态清 0，这里再钉成"失败"，避免每帧重试
        return false;
    }

    private void ReleaseD3DPipeline()
    {
        Vtbl.Release(_d3dRtv);
        Vtbl.Release(_d3dVtxShader);
        Vtbl.Release(_d3dPxShader);
        Vtbl.Release(_d3dInputLayout);
        Vtbl.Release(_d3dBlendState);
        Vtbl.Release(_d3dRasterState);
        Vtbl.Release(_d3dVtxBuffer);
        _d3dRtv = _d3dVtxShader = _d3dPxShader = _d3dInputLayout = IntPtr.Zero;
        _d3dBlendState = _d3dRasterState = _d3dVtxBuffer = IntPtr.Zero;
        _d3dVtxCapacity = 0;
        _d3dPipelineState = 0;
    }

    private bool EnsureD3DVertexBuffer(int neededVertices)
    {
        if (_d3dVtxBuffer != IntPtr.Zero && _d3dVtxCapacity >= neededVertices)
            return true;

        Vtbl.Release(_d3dVtxBuffer);
        _d3dVtxBuffer = IntPtr.Zero;
        int capacity = Math.Max(Math.Max(neededVertices, _d3dVtxCapacity * 2), 4096);
        var desc = new Gfx.D3D11_BUFFER_DESC
        {
            ByteWidth = capacity * D3D11StrokeShaders.VertexStride,
            Usage = Gfx.D3D11_USAGE_DYNAMIC,
            BindFlags = Gfx.D3D11_BIND_VERTEX_BUFFER,
            CPUAccessFlags = Gfx.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = 0,
            StructureByteStride = 0,
        };
        var create = Vtbl.Slot<Vtbl.DeviceCreateBuffer>(_d3dDevice, Gfx.SlotDeviceCreateBuffer);
        int hr = create(_d3dDevice, ref desc, IntPtr.Zero, out _d3dVtxBuffer);
        Log.Hr($"D3D11 CreateBuffer(顶点 {capacity})", hr);
        if (hr < 0 || _d3dVtxBuffer == IntPtr.Zero)
        {
            _d3dVtxBuffer = IntPtr.Zero;
            return false;
        }
        _d3dVtxCapacity = capacity;
        return true;
    }

    /// <summary>用纯 D3D11 重画脏区；返回 false 表示流水线不可用，调用方退回 D2D。</summary>
    private unsafe bool DrawD3D(RectI dirty)
    {
        if (!EnsureD3DPipeline())
            return false;

        var ctx = _d3dContext;
        var clear = Vtbl.Slot<Vtbl.ContextClearRenderTargetView>(ctx, Gfx.SlotContextClearRenderTargetView);
        var transparent = new D2D1_COLOR_F(0f, 0f, 0f, 0f);
        clear(ctx, _d3dRtv, ref transparent);

        int segments = CountD3DSegments(dirty);
        if (segments == 0)
            return true;
        int needed = segments * 6;
        if (!EnsureD3DVertexBuffer(needed))
            return false;

        var mapped = default(Gfx.D3D11_MAPPED_SUBRESOURCE);
        var map = Vtbl.Slot<Vtbl.ContextMap>(ctx, Gfx.SlotContextMap);
        int hr = map(ctx, _d3dVtxBuffer, 0, Gfx.D3D11_MAP_WRITE_DISCARD, 0, ref mapped);
        if (hr < 0 || mapped.Data == IntPtr.Zero)
        {
            Log.Hr("D3D11 Map(顶点缓冲)", hr);
            return false;
        }

        int written = 0;
        float* dst = (float*)mapped.Data;
        float canvasW = _width, canvasH = _height;

        foreach (InkStroke st in _strokes)
        {
            if (st.Bounds.Intersects(dirty))
                AppendD3DStroke(dst, ref written, needed, st.Points, st.LiveWidths, st.LiveFrom, dirty, canvasW, canvasH,
                    st.PendingErase ? PendingEraseOpacity : 1f);
        }
        if (_predictActive && _predictPts.Count >= 2)
            AppendD3DStroke(dst, ref written, needed, _predictPts, _predictWidths, 0, dirty, canvasW, canvasH, 1f);
        foreach (InkStroke st in _previews.Values)
        {
            if (st.Bounds.Intersects(dirty))
                AppendD3DStroke(dst, ref written, needed, st.Points, null, -1, dirty, canvasW, canvasH, 1f);
        }

        var unmap = Vtbl.Slot<Vtbl.ContextUnmap>(ctx, Gfx.SlotContextUnmap);
        unmap(ctx, _d3dVtxBuffer, 0);

        var viewport = new Gfx.D3D11_VIEWPORT
        {
            TopLeftX = 0f, TopLeftY = 0f, Width = canvasW, Height = canvasH, MinDepth = 0f, MaxDepth = 1f,
        };
        Vtbl.Slot<Vtbl.ContextRSSetViewports>(ctx, Gfx.SlotContextRSSetViewports)(ctx, 1, ref viewport);

        IntPtr rtv = _d3dRtv;
        Vtbl.Slot<Vtbl.ContextOMSetRenderTargets>(ctx, Gfx.SlotContextOMSetRenderTargets)(ctx, 1, ref rtv, IntPtr.Zero);
        Vtbl.Slot<Vtbl.ContextOMSetBlendState>(ctx, Gfx.SlotContextOMSetBlendState)(ctx, _d3dBlendState, IntPtr.Zero, -1);
        Vtbl.Slot<Vtbl.ContextRSSetState>(ctx, Gfx.SlotContextRSSetState)(ctx, _d3dRasterState);
        Vtbl.Slot<Vtbl.ContextIAInputLayout>(ctx, Gfx.SlotContextIASetInputLayout)(ctx, _d3dInputLayout);
        Vtbl.Slot<Vtbl.ContextIAPrimitiveTopology>(ctx, Gfx.SlotContextIASetPrimitiveTopology)(
            ctx, Gfx.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        Vtbl.Slot<Vtbl.ContextShader>(ctx, Gfx.SlotContextVSSetShader)(ctx, _d3dVtxShader, IntPtr.Zero, 0);
        Vtbl.Slot<Vtbl.ContextShader>(ctx, Gfx.SlotContextPSSetShader)(ctx, _d3dPxShader, IntPtr.Zero, 0);

        IntPtr* buffers = stackalloc IntPtr[1];
        buffers[0] = _d3dVtxBuffer;
        int* strides = stackalloc int[1];
        strides[0] = D3D11StrokeShaders.VertexStride;
        int* offsets = stackalloc int[1];
        offsets[0] = 0;
        Vtbl.Slot<Vtbl.ContextIAVertexBuffers>(ctx, Gfx.SlotContextIASetVertexBuffers)(
            ctx, 0, 1, (IntPtr)buffers, (IntPtr)strides, (IntPtr)offsets);

        Vtbl.Slot<Vtbl.ContextDraw>(ctx, Gfx.SlotContextDraw)(ctx, written, 0);
        return true;
    }

    private int CountD3DSegments(RectI region)
    {
        int count = 0;
        foreach (InkStroke st in _strokes)
        {
            if (st.Bounds.Intersects(region))
                count += CountD3DStroke(st.Points, st.LiveWidths, st.LiveFrom, region);
        }
        if (_predictActive && _predictPts.Count >= 2)
            count += CountD3DStroke(_predictPts, _predictWidths, 0, region);
        foreach (InkStroke st in _previews.Values)
        {
            if (st.Bounds.Intersects(region))
                count += CountD3DStroke(st.Points, null, -1, region);
        }
        return count;
    }

    private static int CountD3DStroke(List<InkSample> pts, float[]? live, int liveFrom, RectI region)
    {
        int count = 0;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            float wa = WidthAt(pts, live, liveFrom, i);
            float wb = WidthAt(pts, live, liveFrom, i + 1);
            if (wa <= 0.01f || wb <= 0.01f)
                continue;
            if (!D3DSegmentTouches(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y, MathF.Max(wa, wb), region))
                continue;
            count++;
        }
        return count;
    }

    private static unsafe void AppendD3DStroke(float* dst, ref int vertexCount, int maxVertices,
        List<InkSample> pts, float[]? live, int liveFrom, RectI region, float canvasW, float canvasH,
        float opacity)
    {
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            InkSample a = pts[i], b = pts[i + 1];
            float wa = WidthAt(pts, live, liveFrom, i);
            float wb = WidthAt(pts, live, liveFrom, i + 1);
            if (wa <= 0.01f || wb <= 0.01f)
                continue;
            if (!D3DSegmentTouches(a.X, a.Y, b.X, b.Y, MathF.Max(wa, wb), region))
                continue;
            if (vertexCount + 6 > maxVertices)
                return;

            // 胶囊包围盒（两端各留 1px 给反锯齿）
            float pad = MathF.Max(wa, wb) * 0.5f + 1f;
            float l = MathF.Min(a.X, b.X) - pad, r = MathF.Max(a.X, b.X) + pad;
            float t = MathF.Min(a.Y, b.Y) - pad, bo = MathF.Max(a.Y, b.Y) + pad;
            float x0 = l * 2f / canvasW - 1f, x1 = r * 2f / canvasW - 1f;
            float y0 = 1f - t * 2f / canvasH, y1 = 1f - bo * 2f / canvasH;

            float alpha = a.A / 255f * opacity;
            float cr = a.R / 255f * alpha, cg = a.G / 255f * alpha, cb = a.B / 255f * alpha;

            float* v = dst + vertexCount * 12;
            Emit(x0, y0); Emit(x1, y0); Emit(x1, y1);
            Emit(x0, y0); Emit(x1, y1); Emit(x0, y1);
            vertexCount += 6;

            unsafe void Emit(float px, float py)
            {
                v[0] = px; v[1] = py;
                v[2] = a.X; v[3] = a.Y;
                v[4] = b.X; v[5] = b.Y;
                v[6] = wa; v[7] = wb;
                v[8] = cr; v[9] = cg; v[10] = cb; v[11] = alpha;
                v += 12;
            }
        }
    }

    /// <summary>线段（含两端圆头）的包围盒是否与更新区相交。</summary>
    private static bool D3DSegmentTouches(float ax, float ay, float bx, float by, float width, RectI region)
    {
        float pad = width * 0.5f + 1f;
        float l = MathF.Min(ax, bx) - pad, r = MathF.Max(ax, bx) + pad;
        float t = MathF.Min(ay, by) - pad, bo = MathF.Max(ay, by) + pad;
        return l < region.R && region.L < r && t < region.B && region.T < bo;
    }

    // ================= 命令处理 =================

    private static readonly bool TraceEnabled =
        Environment.GetEnvironmentVariable("TSINK_INPUT_TRACE") == "1";

    private void Process(InkCommand cmd)
    {
        switch (cmd)
        {
            case CmdBegin b:
                {
                    ClearPrediction();
                    // 有平滑开关 + 有时间戳才建模；否则（自检/合成样本）直接用原始点
                    StrokeModeler? modeler = null;
                    if (InkSettings.Smoothing && b.S.Ticks != 0)
                    {
                        modeler = new StrokeModeler();
                        modeler.Reset(b.S);
                    }
                    var stroke = new InkStroke
                    {
                        Id = b.Id,
                        Points = new List<InkSample> { b.S },
                        Modeler = modeler,
                        Predict = b.Predict,
                    };
                    stroke.Bounds = b.S.BoundsAt();
                    _strokes.Add(stroke);
                    _active[b.Id] = stroke;
                    _liveStroke = stroke;
                    if (TraceEnabled)
                        Log.Write($"[起笔] 笔画={b.Id} 首点=({b.S.X:0.#},{b.S.Y:0.#}) 宽={b.S.Width:0.#} 预测={b.Predict}");
                    PushUndo(new UndoEntry(new[] { stroke }, Array.Empty<InkStroke>()));
                    MarkDirty(stroke.Bounds);
                    break;
                }
            case CmdExtend e:
                {
                    NoteSample(e.S.Ticks);
                    if (!_active.TryGetValue(e.Id, out InkStroke? stroke))
                        break;

                    RectI appended = RectI.Empty;
                    if (stroke.Modeler is { } modeler)
                    {
                        _modeled.Clear();
                        if (modeler.Update(e.S, _modeled) == 0)
                        {
                            // 时间戳异常等：退回原始点，保证笔画不断
                            stroke.Points.Add(e.S);
                            appended = e.S.BoundsAt();
                            stroke.Bounds = RectI.Union(stroke.Bounds, appended);
                        }
                        else
                        {
                            foreach (InkSample p in _modeled)
                            {
                                stroke.Points.Add(p);
                                RectI b = p.BoundsAt();
                                appended = RectI.Union(appended, b);
                            }
                            stroke.Bounds = RectI.Union(stroke.Bounds, appended);
                        }
                    }
                    else
                    {
                        stroke.Points.Add(e.S);
                        appended = e.S.BoundsAt();
                        stroke.Bounds = RectI.Union(stroke.Bounds, appended);
                    }

                // 收锋会改动"笔尖附近"那几段，尾部若干采样一起标脏，否则旧笔尖会留成一条细线
                MarkDirty(RectI.Union(TailBounds(stroke), appended));
                // 诊断：同一条笔画里出现长跨度线段 = 中间丢了采样（画面上就是一条直线）。
                // 正常自由书写即使快划也不会一帧跳几百 px，出现即说明有位置来源错乱。
                if (TraceEnabled && stroke.Points.Count >= 2)
                {
                    InkSample p0 = stroke.Points[^2], p1 = stroke.Points[^1];
                    float sx = p1.X - p0.X, sy = p1.Y - p0.Y;
                    float seg = MathF.Sqrt(sx * sx + sy * sy);
                    if (seg > 250f)
                        Log.Write($"[长段] 笔画={stroke.Id} 点数={stroke.Points.Count} 段长={seg:0}px "
                                + $"从=({p0.X:0.#},{p0.Y:0.#}) 到=({p1.X:0.#},{p1.Y:0.#})");
                }
                break;
                }
            case CmdEnd end:
                {
                    ClearPrediction();
                    _liveStroke = null;
                    if (!_active.Remove(end.Id, out InkStroke? done))
                        break;

                    RectI endChanged = RectI.Empty;

                    // 抬笔先把"最后一帧屏幕上的收锋宽度"固化进点数据（形状零跳变）；
                    // 没有缓存（刚按下就抬起/合成样本）时才退回按时长重算。
                    bool solidified = SolidifyLiveTaper(done);

                    // 末段：继续积分弹簧往最后一次输入的方向收敛，只接受"离终点越来越近"的点。
                    // 目的是把弹簧的滞后补掉、让末段切线延续；但**不补到真实抬手坐标**
                    // （见 StrokeModeler.Finish），否则平滑末点到抬手位置之间会多出一条短线。
                    if (done.Modeler is { } modeler)
                    {
                        InkSample tail = done.Points[^1];
                        _modeled.Clear();
                        if (modeler.Finish(tail, _modeled) > 0)
                        {
                            // 追平段沿用笔尖宽度，保持最后一帧的锥形尖端。
                            float tipW = done.Points[^1].Width;
                            foreach (InkSample p in _modeled)
                            {
                                InkSample q = p with { Width = tipW };
                                done.Points.Add(q);
                                endChanged = RectI.Union(endChanged, q.BoundsAt());
                            }
                            done.Bounds = RectI.Union(done.Bounds, endChanged);
                        }
                        // 诊断：追平距离越大，视觉上"末尾跳一下/折一下"越明显。
                        if (Environment.GetEnvironmentVariable("TSINK_INPUT_TRACE") == "1")
                        {
                            float gx = modeler.X - tail.X, gy = modeler.Y - tail.Y;
                            Log.Write($"[收尾] 笔画={end.Id} 点数={done.Points.Count} 补点={_modeled.Count} "
                                    + $"追平={MathF.Sqrt(gx * gx + gy * gy):0.0}px "
                                    + $"平滑末点=({tail.X:0.#},{tail.Y:0.#}) 收笔点=({modeler.X:0.#},{modeler.Y:0.#})");
                        }
                    }

                    if (!solidified)
                        ApplyTaper(done, SecondsSince(done.Last.Ticks));

                    MarkDirty(RectI.Union(TailBounds(done), endChanged));
                    break;
                }
            case CmdCancel cn:
                {
                    ClearPrediction();
                    _liveStroke = null;
                    if (_active.Remove(cn.Id, out InkStroke? cancelled))
                    {
                        _strokes.Remove(cancelled);
                        DropUndoForStroke(cancelled);
                        // 只重画被取消那一笔的包围盒就够了：区内其它笔画会按新的笔画表重绘，
                        // 被取消的这一笔不再参与，所以不会留残影。整面重画会让"点按取消"
                        // 变成一次全屏重绘（几百笔时要 10ms+），画得越慢取消得越频繁。
                        MarkDirty(cancelled.Bounds);
                    }
                    break;
                }
            case CmdCancelAllActive:
                {
                    ClearPrediction();
                    _liveStroke = null;
                    if (_active.Count > 0)
                    {
                        RectI gone = RectI.Empty;
                        foreach (InkStroke st in _active.Values)
                        {
                            _strokes.Remove(st);
                            DropUndoForStroke(st);
                            gone = RectI.Union(gone, st.Bounds);
                        }
                        _active.Clear();
                        MarkDirty(gone);
                    }
                    break;
                }
            case CmdRemoveStroke rs:
                {
                    for (int i = _strokes.Count - 1; i >= 0; i--)
                    {
                        if (_strokes[i].Id != rs.Id)
                            continue;
                        _active.Remove(rs.Id);
                        RectI goneBounds = _strokes[i].Bounds;
                        _strokes.RemoveAt(i);
                        MarkDirty(goneBounds);
                        break;
                    }
                    break;
                }
            case CmdErase er:
                {
                    ClearPrediction();
                    var removed = new List<InkStroke>();
                    var added = new List<InkStroke>();
                    for (int i = _strokes.Count - 1; i >= 0; i--)
                    {
                        InkStroke st = _strokes[i];
                        if (!st.Bounds.Intersects(RectI.Around(er.X, er.Y, er.Radius)))
                            continue;
                        float cut = er.Radius + st.Last.Width / 2f;
                        if (DistanceToPolyline(st, er.X, er.Y) > cut)
                            continue;

                        removed.Add(st);
                        _strokes.RemoveAt(i);
                        _active.Remove(st.Id);
                        MarkDirty(st.Bounds);

                        // 圆形擦：只切掉圆内的那一段，圆外的部分按连续段保留成新笔画。
                        foreach (InkStroke part in SplitOutside(st, er.X, er.Y, cut))
                        {
                            var splitPart = new InkStroke
                            {
                                Id = _nextSplitId++,
                                Points = part.Points,
                                Bounds = part.Bounds,
                                Modeler = null,
                            };
                            _strokes.Add(splitPart);
                            added.Add(splitPart);
                            MarkDirty(splitPart.Bounds);
                        }
                    }
                    if (removed.Count > 0 || added.Count > 0)
                        PushUndo(new UndoEntry(added, removed));
                    break;
                }
            case CmdEraseRect er:
                {
                    ClearPrediction();
                    var removed = new List<InkStroke>();
                    var added = new List<InkStroke>();
                    RectI box = RectAround(er.X, er.Y, er.HalfW, er.HalfH);
                    for (int i = _strokes.Count - 1; i >= 0; i--)
                    {
                        InkStroke st = _strokes[i];
                        if (!st.Bounds.Intersects(box))
                            continue;
                        if (!TouchesRect(st, er.X, er.Y, er.HalfW, er.HalfH))
                            continue;

                        removed.Add(st);
                        _strokes.RemoveAt(i);
                        _active.Remove(st.Id);
                        MarkDirty(st.Bounds);

                        // 矩形擦：只切掉框内的那一段，框外的部分按连续段保留成新笔画。
                        foreach (InkStroke part in SplitOutsideRect(st, er.X, er.Y, er.HalfW, er.HalfH))
                        {
                            var splitPart = new InkStroke
                            {
                                Id = _nextSplitId++,
                                Points = part.Points,
                                Bounds = part.Bounds,
                                Modeler = null,
                            };
                            _strokes.Add(splitPart);
                            added.Add(splitPart);
                            MarkDirty(splitPart.Bounds);
                        }
                    }
                    if (removed.Count > 0 || added.Count > 0)
                        PushUndo(new UndoEntry(added, removed));
                    break;
                }
            case CmdErasePreview ep:
                {
                    // 线擦：只是标成"待删除"（渲染时半透明），不切段、不进撤销栈。
                    RectI box = RectI.Around(ep.X, ep.Y, ep.Radius);
                    for (int i = _strokes.Count - 1; i >= 0; i--)
                    {
                        InkStroke st = _strokes[i];
                        if (st.PendingErase || !st.Bounds.Intersects(box))
                            continue;
                        float cut = ep.Radius + st.Last.Width / 2f;
                        if (DistanceToPolyline(st, ep.X, ep.Y) > cut)
                            continue;
                        st.PendingErase = true;
                        MarkDirty(st.Bounds);
                    }
                    break;
                }
            case CmdEraseCommit:
                {
                    // 抬手提交：把所有待删除笔画真正拿掉，并压一条撤销记录。
                    var removed = new List<InkStroke>();
                    for (int i = _strokes.Count - 1; i >= 0; i--)
                    {
                        InkStroke st = _strokes[i];
                        if (!st.PendingErase)
                            continue;
                        st.PendingErase = false;
                        removed.Add(st);
                        _strokes.RemoveAt(i);
                        _active.Remove(st.Id);
                        MarkDirty(st.Bounds);
                    }
                    if (removed.Count > 0)
                        PushUndo(new UndoEntry(Array.Empty<InkStroke>(), removed));
                    break;
                }
            case CmdShapePreview sp:
                {
                    // 整体替换：先把上一次的包围盒标脏，否则旧形状会留在持久表面上。
                    RemovePreview(sp.PointerId);
                    if (sp.Points.Length < 2)
                        break;
                    if (!EnsurePreviewLayer())
                        break;
                    var preview = new InkStroke
                    {
                        Id = sp.PointerId,
                        Points = new List<InkSample>(sp.Points),
                        Modeler = null,
                    };
                    preview.Bounds = BoundsOf(preview.Points);
                    _previews[sp.PointerId] = preview;
                    MarkPreviewDirty(preview.Bounds);
                    break;
                }
            case CmdShapePreviewCancel cp:
                RemovePreview(cp.PointerId);
                break;
            case CmdShapePreviewClear:
                {
                    foreach (InkStroke st in _previews.Values)
                        MarkPreviewDirty(st.Bounds);
                    _previews.Clear();
                    SchedulePreviewUnmount();
                    break;
                }
            case CmdTransform tr:
                {
                    ClearPrediction();
                    var m = tr.Matrix;
                    float scale = (float)Math.Sqrt(Math.Abs(m.M11 * m.M22 - m.M12 * m.M21));
                    scale = Math.Clamp(scale, 0.05f, 20f);
                    foreach (InkStroke st in _strokes)
                    {
                        RectI old = st.Bounds;
                        for (int i = 0; i < st.Points.Count; i++)
                        {
                            InkSample p = st.Points[i];
                            st.Points[i] = new InkSample(
                                (float)(p.X * m.M11 + p.Y * m.M21 + m.OffsetX),
                                (float)(p.X * m.M12 + p.Y * m.M22 + m.OffsetY),
                                p.Width * scale, p.R, p.G, p.B, p.A, p.Ticks);
                        }
                        st.Bounds = BoundsOf(st.Points);
                    }
                    // 双指手势每帧都会变换全部笔画；旧/新包围盒并集容易留下细边残影，直接整面重画。
                    _dirtyWhy = "手势变换";
                    _dirty = new RectI(0, 0, _width, _height);
                    break;
                }
            case CmdHoldPrediction hold:
                if (_liveStroke?.Id == hold.Id)
                    _predictHold = true;
                break;
            case CmdReleasePrediction release:
                if (_liveStroke?.Id == release.Id)
                    _predictHold = false;
                break;
            case CmdUndo:
                {
                    ClearPrediction();
                    if (_undo.Count == 0)
                        break;
                    UndoEntry entry = _undo.Pop();
                    foreach (InkStroke st in entry.Removed)     // 撤销"擦除" → 放回去
                    {
                        _strokes.Add(st);
                        MarkDirty(st.Bounds);
                    }
                    foreach (InkStroke st in entry.Added)       // 撤销"新增" → 拿掉
                    {
                        _strokes.Remove(st);
                        MarkDirty(st.Bounds);
                    }
                    _redo.Push(entry);                          // 可重做
                    break;
                }
            case CmdRedo:
                {
                    ClearPrediction();
                    if (_redo.Count == 0)
                        break;
                    UndoEntry entry = _redo.Pop();
                    foreach (InkStroke st in entry.Added)       // 重做"新增" → 放回来
                    {
                        _strokes.Add(st);
                        MarkDirty(st.Bounds);
                    }
                    foreach (InkStroke st in entry.Removed)     // 重做"擦除" → 再拿掉
                    {
                        _strokes.Remove(st);
                        MarkDirty(st.Bounds);
                    }
                    _undo.Push(entry);
                    break;
                }
            case CmdClear:
                {
                    ClearPrediction();
                    if (_strokes.Count == 0)
                        break;
                    var all = new List<InkStroke>(_strokes);
                    foreach (InkStroke st in _strokes)
                        MarkDirty(st.Bounds);
                    _strokes.Clear();
                    _active.Clear();
                    PushUndo(new UndoEntry(Array.Empty<InkStroke>(), all));
                    break;
                }
            case CmdResize rs:
                {
                    _width = Math.Max(1, rs.Width);
                    _height = Math.Max(1, rs.Height);
                    if (_ulwMode)
                    {
                        // ULW 路径重建纹理/DIB；分层窗口本身保持不动。
                        if (CreateUlwResources())
                        {
                            _dirtyWhy = "尺寸变化";
                            _dirty = new RectI(0, 0, _width, _height);
                            _previewDirty = new RectI(0, 0, _width, _height);
                        }
                        break;
                    }
                    if (CreateSurface())
                    {
                        var setContent = Vtbl.Slot<Vtbl.D1>(_visual, Gfx.SlotVisualSetContent);
                        setContent(_visual, _surface);
                        // 预览层是按需建的：没用过就还是空指针，别去碰它。
                        if (_previewVisual != IntPtr.Zero && CreatePreviewSurface())
                        {
                            var setPreviewContent = Vtbl.Slot<Vtbl.D1>(_previewVisual, Gfx.SlotVisualSetContent);
                            setPreviewContent(_previewVisual, _previewSurface);
                        }
                        _device?.Commit();
                        _dirtyWhy = "尺寸变化";
                        _dirty = new RectI(0, 0, _width, _height);
                        _previewDirty = new RectI(0, 0, _width, _height);
                    }
                    break;
                }
            case CmdExportSvg ex:
                {
                    // 渲染线程独占笔画列表，导出必须排进这条命令流里做。
                    try
                    {
                        var points = new List<List<InkSample>>(_strokes.Count);
                        foreach (InkStroke st in _strokes)
                        {
                            if (!st.PendingErase)
                                points.Add(st.Points);
                        }
                        int segments = SvgExporter.WriteFile(ex.Path, _width, _height, points);
                        Log.Write($"[导出] SVG {ex.Path} 笔画={points.Count} 线段={segments}");
                    }
                    catch (Exception err)
                    {
                        Log.Write($"[导出] SVG 失败：{err}");
                    }
                    break;
                }
            case CmdShutdown:
                _shutdown = true;
                break;
        }
    }

    private void MarkDirty(RectI r)
    {
        if (!r.IsEmpty)
            _dirty = RectI.Union(_dirty, r);
    }

    /// <summary>几何预览画在独立图层上：标脏预览层，不动底下的墨迹层。</summary>
    private void MarkPreviewDirty(RectI r)
    {
        if (!r.IsEmpty)
            _previewDirty = RectI.Union(_previewDirty, r);
    }

    /// <summary>收起某触点的几何预览，并把它的旧包围盒标脏。</summary>
    private void RemovePreview(int pointerId)
    {
        if (_previews.Remove(pointerId, out InkStroke? old))
            MarkPreviewDirty(old.Bounds);
        SchedulePreviewUnmount();
    }

    /// <summary>
    /// 预览都收起了就把 visual 摘掉；真正摘除推迟到 Present 里 —— 本帧还得先把表面上的
    /// 旧图形清成透明，否则下次挂载时旧形状会闪一下。
    /// </summary>
    private void SchedulePreviewUnmount()
    {
        if (_previews.Count == 0 && _previewMounted)
            _previewUnmountPending = true;
    }

    /// <summary>新的编辑操作会清空重做栈（标准 undo/redo 语义）。</summary>
    private void PushUndo(UndoEntry entry)
    {
        _redo.Clear();
        _undo.Push(entry);
    }

    /// <summary>被取消的笔画不应留在撤销栈里（否则撤销会变成空操作）。</summary>
    private void DropUndoForStroke(InkStroke st)
    {
        if (_undo.Count == 0)
            return;
        UndoEntry top = _undo.Peek();
        if (top.Removed.Count == 0 && top.Added.Count == 1 && ReferenceEquals(top.Added[0], st))
            _undo.Pop();
    }

    /// <summary>笔尖附近若干采样的包围盒（平滑 + 收锋会重画这一段）。</summary>
    private static RectI TailBounds(InkStroke st)
    {
        List<InkSample> pts = st.Points;
        int from = Math.Max(0, pts.Count - TipDirtySamples);
        RectI r = RectI.Empty;
        for (int i = from; i < pts.Count; i++)
            r = RectI.Union(r, pts[i].BoundsAt());
        return r;
    }

    /// <summary>整支笔画的包围盒（双指手势整体变换后重算）。</summary>
    private static RectI BoundsOf(List<InkSample> pts)
    {
        RectI r = RectI.Empty;
        for (int i = 0; i < pts.Count; i++)
            r = RectI.Union(r, pts[i].BoundsAt());
        return r;
    }

    // ================= 墨迹预测（湿墨尾巴） =================

    /// <summary>
    /// 重算预测段。位置/方向/曲率全部来自 <see cref="StrokeModeler"/> 的<b>原始输入运动学窗口</b>：
    /// 沿圆弧外推，而不是拿弹簧速度沿切线直推 —— 后者在转圈时必然甩到圆外。
    ///
    /// <para><b>为什么要带 age</b>：预测提前量会被"距最后一次输入的时间"吃掉。手指停住后，
    /// 每帧重算得到的预测段越来越短，最后自然缩成 0；而不是像以前那样挂满 70ms 再突然消失
    /// （那 70ms 里手指已经转向/停住，尾巴就"甩"出去了）。</para>
    /// </summary>
    private void UpdatePrediction(InkStroke st)
    {
        if (!st.Predict || st.Modeler is not { } modeler)
        {
            ClearPrediction();
            return;
        }
        if (_predictHold)
            return;   // 抬手确认期间冻结，等 CmdEnd 直接固化这一帧

        double age = st.Last.Ticks <= 0 ? 0 : SecondsSince(st.Last.Ticks);
        int n = modeler.BuildPrediction(st.Last, age, _pendingPts);

        // 这一帧没有新样本、预测也没缩短到需要重画的程度 → 什么都不做。
        // 否则渲染线程每 8ms 都会提交一帧内容完全相同的画面，白烧 GPU。
        if (n >= 2 && _predictActive && n == _predictPts.Count)
        {
            InkSample a = _pendingPts[n - 1], b = _predictPts[n - 1];
            if (Math.Abs(a.X - b.X) < 0.4 && Math.Abs(a.Y - b.Y) < 0.4)
                return;
        }

        ApplyPrediction(n >= 2 ? _pendingPts : null);
    }

    /// <summary>把一份新的预测折线换上去，并只脏化"旧段 ∪ 新段"。</summary>
    private void ApplyPrediction(List<InkSample>? pts)
    {
        MarkDirty(_predictBounds);              // 旧段可能比新段长，不擦会留残影
        _predictBounds = RectI.Empty;
        _predictActive = false;

        if (pts is null || pts.Count < 2)
        {
            _predictPts.Clear();
            return;
        }

        _predictPts.Clear();
        _predictPts.AddRange(pts);

        // 调试：把预测段画成品红，一眼看出它到底往哪偏、有没有在跳。
        // 启动前设 TSSUITE_PREDICT_DEBUG=1 即可。
        if (PredictDebug)
        {
            for (int i = 0; i < _predictPts.Count; i++)
                _predictPts[i] = _predictPts[i] with { R = 255, G = 0, B = 255, A = 255 };
        }

        RectI bounds = RectI.Empty;
        foreach (InkSample p in _predictPts)
            bounds = RectI.Union(bounds, p.BoundsAt());

        _predictBounds = bounds;
        _predictActive = true;
        MarkDirty(bounds);

        // 诊断：预测段跨度过大 = 从别的位置画过来的一条线（正常预测只有几十 px）。
        if (TraceEnabled && _liveStroke is { } live)
        {
            float dx = _predictPts[^1].X - _predictPts[0].X;
            float dy = _predictPts[^1].Y - _predictPts[0].Y;
            float span = MathF.Sqrt(dx * dx + dy * dy);
            if (span > 250f)
                Log.Write($"[长预测] 笔画={live.Id} 点数={_predictPts.Count} 跨度={span:0}px "
                        + $"从=({_predictPts[0].X:0.#},{_predictPts[0].Y:0.#}) "
                        + $"到=({_predictPts[^1].X:0.#},{_predictPts[^1].Y:0.#})");
        }
    }

    /// <summary>没有新输入、但预测还挂着：按当前时间重算一次（结果是变短，直到消失）。</summary>
    private void RefreshPrediction()
    {
        if (_liveStroke is null)
        {
            ClearPrediction();
            return;
        }
        UpdatePrediction(_liveStroke);
    }

    private void ClearPrediction()
    {
        _predictHold = false;
        _liveStroke = null;
        if (!_predictActive && _predictBounds.IsEmpty)
            return;
        MarkDirty(_predictBounds);
        _predictActive = false;
        _predictBounds = RectI.Empty;
        _predictPts.Clear();
        _predictWidths = null;
    }

    private static float DistanceToPolyline(InkStroke st, float x, float y)
    {
        float best = float.MaxValue;
        List<InkSample> pts = st.Points;
        if (pts.Count == 1)
            return MathF.Sqrt((pts[0].X - x) * (pts[0].X - x) + (pts[0].Y - y) * (pts[0].Y - y));
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            float d = DistanceToSegment(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y, x, y);
            if (d < best)
                best = d;
        }
        return best;
    }

    private static float DistanceToSegment(float x1, float y1, float x2, float y2, float px, float py)
    {
        float vx = x2 - x1, vy = y2 - y1;
        float len2 = vx * vx + vy * vy;
        if (len2 <= 0.0001f)
            return MathF.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));
        float t = Math.Clamp(((px - x1) * vx + (py - y1) * vy) / len2, 0f, 1f);
        float cx = x1 + vx * t, cy = y1 + vy * t;
        return MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
    }

    // ================= 呈现 =================

    private void Present()
    {
        // 预测尾巴按当前时刻现算：还没抬手就保持/收缩，抬手后 _liveStroke 已清空，自然不画。
        RefreshPrediction();

        // 湿墨每帧都要重算笔尖：收锋会随新输入前移、随停手收缩，不重算的话
        // 屏幕上看到的是"写时满宽、抬手才收细"，形状对不上。
        UpdateLiveTaper();

        if (_ulwMode)
        {
            PresentUlw();
            return;
        }

        if ((_dirty.IsEmpty && _previewDirty.IsEmpty) || _surface == IntPtr.Zero || _device is null)
            return;

        long presentStart = Stopwatch.GetTimestamp();
        _segBegin = _segDraw = _segEnd = _segCommit = 0;

        // 先判断有没有脏，再 Clamp —— RectI.Empty 被 Clamp 会变成右下角 1×1，
        // 那样会被当成"有脏区"，BeginDraw 拿到一个贴着边界的假矩形直接 E_INVALIDARG。
        bool baseDirty = !_dirty.IsEmpty;
        bool previewDirtyExists = !_previewDirty.IsEmpty && _previewSurface != IntPtr.Zero;
        RectI dirty = baseDirty ? _dirty.Clamp(_width, _height) : default;
        RectI previewDirty = previewDirtyExists ? _previewDirty.Clamp(_width, _height) : default;
        _dirty = RectI.Empty;
        _previewDirty = RectI.Empty;

        // 分两层呈现：墨迹层只画笔迹/预测，预览层只画几何预览。
        // 拖图形只重画预览层，底下的墨迹一个像素都不动 —— 大图形覆盖整屏时也不会卡。
        if (baseDirty && !PresentSurface(_surface, dirty, previewsOnTop: false))
            _dirty = RectI.Union(_dirty, dirty);
        if (previewDirtyExists)
        {
            if (PresentSurface(_previewSurface, previewDirty, previewsOnTop: true))
            {
                _previewFirstFrame = false;
                // 表面已清干净 → 可以把预览 visual 摘掉（和下面这次 Commit 一起生效，不多提交一次）。
                if (_previewUnmountPending && _previews.Count == 0)
                    UnmountPreviewLayer();
            }
            else
            {
                _previewDirty = RectI.Union(_previewDirty, previewDirty);
            }
        }

        long commitStart = Stopwatch.GetTimestamp();
        int hr = _device.Commit();
        _segCommit = Stopwatch.GetTimestamp() - commitStart;
        if (hr < 0)
        {
            Log.Hr("Commit", hr);
        }
        else
        {
            _commitPending = true;
            _lastCommitStamp = Stopwatch.GetTimestamp();
        }

        long cost = Stopwatch.GetTimestamp() - presentStart;
        _lastCostTicks = cost;
        _busyTicks += cost;
        _presentCosts[_presentIndex] = cost;
        _presentIndex = (_presentIndex + 1) % _presentCosts.Length;
        if (_presentCount < _presentCosts.Length)
            _presentCount++;

        if (cost > Stopwatch.Frequency / 100 && _slowPresentLog < 60)
        {
            _slowPresentLog++;
            Log.Write($"[呈现] {cost * 1000.0 / Stopwatch.Frequency:0.0}ms "
                    + $"分段=Begin {Ms(_segBegin):0.0}/Draw {Ms(_segDraw):0.0}/End {Ms(_segEnd):0.0}/Commit {Ms(_segCommit):0.0} "
                    + $"墨迹区={(baseDirty ? dirty.R - dirty.L : 0)}x{(baseDirty ? dirty.B - dirty.T : 0)} "
                    + $"预览区={previewDirty.R - previewDirty.L}x{previewDirty.B - previewDirty.T} "
                    + $"笔画={_strokes.Count} 已绘={_drawnBase} 预览={_previews.Count} 原因={_dirtyWhy}");
        }

        _frames++;
        if (_frames % 120 == 0)
            ReportLatency();
    }

    /// <summary>Stopwatch ticks → 毫秒。</summary>
    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>累计上屏帧数、累计呈现耗时与最近一帧耗时（Stopwatch ticks），供调试浮层算 FPS/帧时间。</summary>
    public override void GetFrameStats(out long frames, out long busyTicks, out long lastTicks)
    {
        frames = _frames;
        busyTicks = _busyTicks;
        lastTicks = _lastCostTicks;
    }

    /// <summary>最近一次统计窗口内"采样 → 墨水提交"的 P50/P95/最大值（Stopwatch ticks）。</summary>
    public override void GetLatencyStats(out long p50Ticks, out long p95Ticks, out long maxTicks)
    {
        p50Ticks = _latP50Ticks;
        p95Ticks = _latP95Ticks;
        maxTicks = _latMaxTicks;
    }

    /// <summary>最近一段"等上一帧被 DWM 合成"的 P50/P95（Stopwatch ticks）。</summary>
    public override void GetSyncStats(out long p50Ticks, out long p95Ticks)
    {
        p50Ticks = _syncP50Ticks;
        p95Ticks = _syncP95Ticks;
    }

    /// <summary>记录一次合成等待耗时；每 16 个样本重算一次 P50/P95（排序在复用的缓冲上做，不分配）。</summary>
    private void NoteSyncWait(long cost)
    {
        _syncWaits[_syncIndex] = cost;
        _syncIndex = (_syncIndex + 1) % _syncWaits.Length;
        if (_syncCount < _syncWaits.Length)
            _syncCount++;
        if (++_syncSinceSort < 16 || _syncCount == 0)
            return;

        _syncSinceSort = 0;
        int n = _syncCount;
        Array.Copy(_syncWaits, _syncScratch, n);
        Array.Sort(_syncScratch, 0, n);
        _syncP50Ticks = _syncScratch[n / 2];
        _syncP95Ticks = _syncScratch[Math.Min(n - 1, (int)(n * 0.95))];
    }

    /// <summary>在指定表面上重画一个更新区；失败返回 false，由调用方把区域重新标脏。</summary>
    private bool PresentSurface(IntPtr surface, RectI dirty, bool previewsOnTop)
    {
        // 更新区不能太小：实测 1×1 这种退化矩形会被 DComp 直接判 E_INVALIDARG，撑到 MinUpdateSide 以上。
        RectI update = Grow(dirty, MinUpdateSide);
        IntPtr rectMem = Marshal.AllocHGlobal(Marshal.SizeOf<RECT>());
        try
        {
            Marshal.StructureToPtr(new RECT(update.L, update.T, update.R, update.B), rectMem, false);

            var beginDraw = Vtbl.Slot<Vtbl.DWithGuidRef>(surface, Gfx.SlotSurfaceBeginDraw);
            Guid iid = _beginIid;
            long t0 = Stopwatch.GetTimestamp();
            int hr = beginDraw(surface, rectMem, ref iid, out IntPtr renderTarget, out POINT offset);
            long t1 = Stopwatch.GetTimestamp();
            _segBegin += t1 - t0;
            if (hr < 0 || renderTarget == IntPtr.Zero)
            {
                Log.Write($"BeginDraw({(previewsOnTop ? "预览" : "墨迹")} 更新区 {update.L},{update.T},{update.R},{update.B}) "
                        + $"失败 hr=0x{hr:X8}，已重新标脏");
                return false;
            }

            if (!previewsOnTop && !_loggedFirstFrame)
            {
                _loggedFirstFrame = true;
                Log.Write($"[首帧] 脏区=({dirty.L},{dirty.T},{dirty.R},{dirty.B}) 更新区=({update.L},{update.T},{update.R},{update.B}) "
                        + $"updateOffset=({offset.X},{offset.Y}) 笔画={_strokes.Count} 通路=D2D");
            }

            try
            {
                Draw(renderTarget, update, offset, drawBase: !previewsOnTop, drawPreviews: previewsOnTop);
            }
            catch (Exception ex)
            {
                Log.Write($"绘制异常：{ex}");
            }
            finally
            {
                Marshal.Release(renderTarget);   // 更新对象必须在 EndDraw 之前释放
            }
            long t2 = Stopwatch.GetTimestamp();
            _segDraw += t2 - t1;

            var endDraw = Vtbl.Slot<Vtbl.D0>(surface, Gfx.SlotSurfaceEndDraw);
            hr = endDraw(surface);
            _segEnd += Stopwatch.GetTimestamp() - t2;
            if (hr < 0)
                Log.Hr("Surface::EndDraw", hr);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(rectMem);
        }
    }

    /// <summary>记下最新一个样本的真实采样时刻（预测/延迟统计都用它）。</summary>
    private void NoteSample(long ticks)
    {
        if (ticks > 0)
            _lastSampleTicks = ticks;
    }

    /// <summary>一次 Present 完成 = 墨水已经交给 DWM，剩下的只是合成相位。</summary>
    private void NotePresentLatency()
    {
        if (_lastSampleTicks <= 0)
            return;
        long now = Stopwatch.GetTimestamp();
        long d = now - _lastSampleTicks;
        if (d <= 0 || d > Stopwatch.Frequency)      // 异常值（时钟回退/停顿）直接丢
            return;
        _latency[_latencyIndex] = d;
        _latencyIndex = (_latencyIndex + 1) % _latency.Length;
        if (_latencyCount < _latency.Length)
            _latencyCount++;
    }

    /// <summary>
    /// 每 120 帧报一次"采样 → 墨水提交"与"单次 Present 总耗时"的分布。前者是<b>能优化的那一段</b>：
    /// 后面还有 DWM 合成相位（平均约半帧），那部分要靠交换链/合成器时钟对齐去压。
    /// </summary>
    private void ReportLatency()
    {
        if (_latencyCount >= 64)
        {
            long[] a = new long[_latencyCount];
            Array.Copy(_latency, a, _latencyCount);
            Array.Sort(a);
            long p50 = a[a.Length / 2];
            long p95 = a[Math.Min(a.Length - 1, (int)(a.Length * 0.95))];
            Log.Write($"[延迟] 采样→墨水提交 样本={a.Length} P50={Ms(p50):0.0}ms "
                    + $"P95={Ms(p95):0.0}ms 最大={Ms(a[^1]):0.0}ms");
            _latP50Ticks = p50;
            _latP95Ticks = p95;
            _latMaxTicks = a[^1];
            _latencyCount = 0;
            _latencyIndex = 0;
        }

        if (_presentCount >= 64)
        {
            long[] a = new long[_presentCount];
            Array.Copy(_presentCosts, a, _presentCount);
            Array.Sort(a);
            Log.Write($"[呈现汇总] 样本={a.Length} P50={Ms(a[a.Length / 2]):0.0}ms "
                    + $"P95={Ms(a[Math.Min(a.Length - 1, (int)(a.Length * 0.95))]):0.0}ms 最大={Ms(a[^1]):0.0}ms");
            _presentCount = 0;
            _presentIndex = 0;
        }
    }

    /// <summary>把矩形撑到至少 minSide×minSide，优先往有空间的一侧扩，扩到边界就不越过。</summary>
    private RectI Grow(RectI r, int minSide)
    {
        int l = r.L, t = r.T, right = r.R, b = r.B;
        while (right - l < minSide && (right < _width || l > 0))
        {
            if (right < _width)
                right++;
            else
                l--;
        }
        while (b - t < minSide && (b < _height || t > 0))
        {
            if (b < _height)
                b++;
            else
                t--;
        }
        return new RectI(l, t, right, b);
    }

    // ================= 绘制（全部交给 GPU） =================

    /// <summary>
    /// 在渲染目标上重画更新区。
    ///
    /// <para>DComp 路径传的是 BeginDraw 换出的临时渲染目标：① 它<b>不含上一次的内容</b>，必须自己清干净；
    /// ② 更新区在表面里的位置由 <paramref name="offset"/> 给出，不一定等于更新区左上角，
    /// 所以坐标要按 offset 平移。EndDraw 只把更新区回拷到表面，清到区外不会伤到已有墨迹。</para>
    ///
    /// <para>ULW 路径传的是整张离屏纹理的渲染目标，offset 固定为脏区左上角（等价于恒等变换），
    /// 画完按同一块矩形读回。</para>
    /// </summary>
    private void Draw(IntPtr renderTarget, RectI update, POINT offset, bool drawBase, bool drawPreviews)
    {
        var clear = Vtbl.Slot<Vtbl.Clear>(renderTarget, Gfx.Rt.Clear);
        var transparent = new D2D1_COLOR_F(0f, 0f, 0f, 0f);
        clear(renderTarget, ref transparent);

        // 1 单位 = 1 屏幕像素，避免设备上下文自带的 DPI 把墨迹缩放画歪
        var setDpi = Vtbl.Slot<Vtbl.SetDpi>(renderTarget, Gfx.Rt.SetDpi);
        setDpi(renderTarget, 96f, 96f);

        var setTransform = Vtbl.Slot<Vtbl.SetTransform>(renderTarget, Gfx.Rt.SetTransform);
        var matrix = new D2D1_MATRIX_3X2_F
        {
            M11 = 1f,
            M22 = 1f,
            DX = offset.X - _originX - update.L,
            DY = offset.Y - _originY - update.T,
        };
        setTransform(renderTarget, ref matrix);

        // 绘制命令本身没有裁剪，这里显式裁到更新区，省掉区外那部分无用的光栅化
        var clip = new D2D1_RECT_F
        {
            Left = update.L,
            Top = update.T,
            Right = update.R,
            Bottom = update.B,
        };
        var pushClip = Vtbl.Slot<Vtbl.PushClip>(renderTarget, Gfx.Rt.PushAxisAlignedClip);
        pushClip(renderTarget, ref clip, D2D1_ANTIALIAS_MODE_ALIASED);

        var brushes = new Dictionary<uint, IntPtr>();
        try
        {
            // 正式笔画 + 预测：DComp 的墨迹层只画这一半，几何预览在独立图层。
            if (drawBase)
            {
                int intersect = 0;
                _drawnBase = 0;
                foreach (InkStroke st in _strokes)
                {
                    if (!st.Bounds.Intersects(update))
                        continue;
                    intersect++;
                    if (DrawStroke(renderTarget, st, update, brushes, _strokeStyle, st.PendingErase))
                        _drawnBase++;
                }

                // 诊断：更新区里包围盒相交的笔画，却没有真的落墨 —— 屏幕上"墨迹缺一块"
                // 只可能来自这里（清了透明但没画回来）。命中就记一笔，便于定位。
                if (intersect > _drawnBase && _skipLog < 40)
                {
                    _skipLog++;
                    Log.Write($"[缺笔] 区={update.L},{update.T},{update.R},{update.B} "
                            + $"相交={intersect} 已绘={_drawnBase} 原因={_dirtyWhy}");
                }
            }

            // 预测笔尖画在所有真实笔迹之后（它就是最前面那一小段）。
            // 逐段画折线：BuildPrediction 给的是沿圆弧的若干点，单条直线表达不了曲率。
            if (drawBase && _predictActive && _predictPts.Count >= 2)
            {
                // 预测段和真实笔迹一样可能是半透明笔色：整段进图层后统一合成，接缝才不会叠深。
                InkSample predictStyle = _predictPts[0];
                float predictOpacity = predictStyle.A / 255f;
                bool predictLayered = predictOpacity < 0.999f;
                if (predictLayered)
                {
                    var pushLayer = Vtbl.Slot<Vtbl.PushLayer>(renderTarget, Gfx.Rt.PushLayer);
                    var layerParams = Gfx.LayerParams(predictOpacity);
                    pushLayer(renderTarget, ref layerParams, IntPtr.Zero);
                }

                IntPtr predictBrush = GetBrush(renderTarget,
                    predictLayered ? predictStyle with { A = 255 } : predictStyle, brushes);
                try
                {
                    if (predictBrush != IntPtr.Zero)
                    {
                        var drawLine = Vtbl.Slot<Vtbl.DrawLine>(renderTarget, Gfx.SlotRtDrawLine);
                        var fillEllipse = Vtbl.Slot<Vtbl.FillEllipse>(renderTarget, Gfx.SlotRtFillEllipse);
                        float[]? pw = _predictWidths;
                        for (int i = 0; i + 1 < _predictPts.Count; i++)
                        {
                            InkSample p0 = _predictPts[i], p1 = _predictPts[i + 1];
                            // 预测段接在湿墨末端，用同一套实时收锋的宽度才不会有细→粗的喇叭口。
                            float w0 = pw is not null && i < pw.Length ? pw[i] : p0.Width;
                            float w1 = pw is not null && i + 1 < pw.Length ? pw[i + 1] : p1.Width;
                            StrokeSegment(drawLine, fillEllipse, renderTarget, predictBrush,
                                p0.X, p0.Y, p1.X, p1.Y, w0, w1, update, _strokeStyle);
                        }
                    }
                }
                finally
                {
                    if (predictLayered)
                        PopOpacityLayer(renderTarget);
                }
            }

            // 几何预览：和正式笔画走同一条绘制路径，笔刷/宽度/抗锯齿完全一致，
            // 所以抬手后从预览换成正式笔画时视觉上不会跳。
            // 只有 ULW 路径会把它和正式笔画画在同一张纹理里（预览盖在最上面）。
            if (drawPreviews)
            {
                foreach (InkStroke st in _previews.Values)
                {
                    if (st.Bounds.Intersects(update))
                        DrawStroke(renderTarget, st, update, brushes, _strokeStyle, false);
                }
            }
        }
        finally
        {
            foreach (IntPtr brush in brushes.Values)
                Marshal.Release(brush);
        }

        var popClip = Vtbl.Slot<Vtbl.V0>(renderTarget, Gfx.Rt.PopAxisAlignedClip);
        popClip(renderTarget);
    }

    /// <summary>线擦"待删除"预览在笔色 alpha 之上再乘的不透明度。</summary>
    private const float PendingEraseOpacity = 0.35f;

    /// <summary>
    /// 印章式笔刷：沿"中点为端、原始采样为控制点"的二次贝塞尔盖圆，圆自带抗锯齿。
    ///
    /// <para><b>平滑</b>（抄 EasiNote 的 BezierInterpolation / Inkeys 的 DrawCurve 思路）：
    /// 折线直接盖章会有明显折角；把每一对相邻采样取中点当曲线端点、原采样当控制点，
    /// 得到的曲线在采样点处切线连续，视觉上就是顺的。代价是形状永远滞后一个采样 ——
    /// 所以<b>最后一段不插值</b>，直接从上一个中点画到最新的原始采样，笔尖零延迟跟手。</para>
    ///
    /// <para><b>笔锋</b>：最后 <see cref="TaperScale"/>.Length 个采样的笔宽按递减系数收窄（收锋），
    /// 于是湿墨的尖端始终是细的、笔画结束时自然带一个尖尾巴 —— 压感为常数的手指书写也有笔锋。</para>
    ///
    /// <para><b>只画落在更新区里的那几段</b>：一条长笔画可能上千个点，整条重画等于每帧按点数线性烧 CPU
    /// （实测 400 点的笔画让单帧呈现从 2ms 涨到 4ms）。按段的包围盒先筛一遍，长笔画就退化成常数级。</para>
    /// </summary>
    private bool DrawStroke(IntPtr renderTarget, InkStroke st, RectI region, Dictionary<uint, IntPtr> brushes,
        IntPtr style, bool pendingErase)
    {
        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n == 1)
        {
            // 只有一个采样说明还没真正写出去（点按会被宿主 Cancel）。这里不落墨，
            // 否则每次按下都会先闪一个满宽圆点，点按结束后还会留下痕迹。
            return false;
        }

        // 半透明墨迹（半透明笔色，或线擦的待删除预览）不能逐段压低笔刷 alpha：
        // 相邻线段端点的圆头在同一像素上反复合成，接缝处越叠越深，看起来"一段深一段浅"
        // —— 这不是墨没干，是同一条笔画被合成了很多遍。
        // 做法：整条笔画先按不透明画进一个图层，弹出时整体按目标透明度合成一次。
        float opacity = pts[0].A / 255f;
        if (pendingErase)
            opacity *= PendingEraseOpacity;
        bool layered = opacity < 0.999f;
        if (layered)
        {
            var pushLayer = Vtbl.Slot<Vtbl.PushLayer>(renderTarget, Gfx.Rt.PushLayer);
            var layerParams = Gfx.LayerParams(opacity);
            pushLayer(renderTarget, ref layerParams, IntPtr.Zero);   // layer=NULL：D2D 自己分配图层资源
        }

        IntPtr brush = GetBrush(renderTarget, layered ? pts[0] with { A = 255 } : pts[0], brushes);
        if (brush == IntPtr.Zero)
        {
            if (layered) PopOpacityLayer(renderTarget);
            return false;
        }

        var drawLine = Vtbl.Slot<Vtbl.DrawLine>(renderTarget, Gfx.SlotRtDrawLine);
        var fillEllipse = Vtbl.Slot<Vtbl.FillEllipse>(renderTarget, Gfx.SlotRtFillEllipse);

        // 湿墨末端走实时收锋：用这一帧算出来的有效宽度，而不是点上的原始宽度。
        float[]? live = st.LiveWidths;
        int liveFrom = st.LiveFrom;

        try
        {
            // 轮廓填充：整条笔画生成一次闭合轮廓，一次 FillGeometry 画完。
            // 相比逐段 DrawLine，斜线/粗笔不再有"圆头反复合成"的接缝台阶，
            // 变宽段也不用切成平头子线拼楔形。
            if (InkSettings.OutlineFill && _d2dFactory != IntPtr.Zero &&
                TryFillOutline(renderTarget, brush, pts, live, liveFrom, region))
                return true;

            // 采样点本身已经是平滑的（模型输出间隔 240Hz，约 2~3px 一段），直接连折线即可：
            // 圆头圆角的 style 保证段与段之间不会有缺口。
            for (int i = 0; i < n - 1; i++)
            {
                StrokeSegment(drawLine, fillEllipse, renderTarget, brush,
                    pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y,
                    WidthAt(pts, live, liveFrom, i), WidthAt(pts, live, liveFrom, i + 1), region, style);
            }
        }
        finally
        {
            if (layered)
                PopOpacityLayer(renderTarget);
        }

        return true;
    }

    /// <summary>结束一次不透明度图层（必须与 PushLayer 成对）。</summary>
    private static void PopOpacityLayer(IntPtr renderTarget)
    {
        var popLayer = Vtbl.Slot<Vtbl.V0>(renderTarget, Gfx.Rt.PopLayer);
        popLayer(renderTarget);
    }

    /// <summary>第 i 个采样实际使用的笔宽（实时收锋值优先，否则用点上固化的宽度）。</summary>
    private static float WidthAt(List<InkSample> pts, float[]? live, int from, int i)
    {
        if (live is not null && from >= 0 && i >= from && i - from < live.Length)
            return live[i - from];
        return pts[i].Width;
    }

    /// <summary>
    /// 把一笔按圆外连续段切开。圆内的采样点以及跨圆边界的插值点被丢掉，
    /// 每段圆外点重新组成一支笔画；整笔都在圆内时返回空列表。
    /// </summary>
    private List<InkStroke> SplitOutside(InkStroke st, float cx, float cy, float radius)
    {
        var result = new List<InkStroke>();
        var current = new List<InkSample>();
        bool anyOutside = false;
        List<InkSample> source = DensifySamples(st.Points, 2.0f);

        for (int i = 0; i < source.Count; i++)
        {
            InkSample p = source[i];
            bool inside = Distance(p.X, p.Y, cx, cy) <= radius;

            if (!inside)
            {
                if (current.Count == 0 && i > 0)
                {
                    InkSample prev = source[i - 1];
                    AddCircleCrossing(current, prev, p, cx, cy, radius);
                }
                current.Add(p);
                anyOutside = true;
            }
            else
            {
                if (current.Count > 0)
                {
                    InkSample prev = source[i - 1];
                    AddCircleCrossing(current, prev, p, cx, cy, radius);
                    FlushSplit(result, current);
                }
            }
        }
        FlushSplit(result, current);

        if (!anyOutside)
            result.Clear();
        return result;
    }

    /// <summary>矩形擦的命中判定：任一采样点（含笔宽）落进矩形就算碰到。</summary>
    private static bool TouchesRect(InkStroke st, float cx, float cy, float halfW, float halfH)
    {
        float left = cx - halfW, right = cx + halfW, top = cy - halfH, bottom = cy + halfH;
        foreach (InkSample p in st.Points)
        {
            float pad = p.Width * 0.5f;
            if (p.X + pad >= left && p.X - pad <= right && p.Y + pad >= top && p.Y - pad <= bottom)
                return true;
        }
        return false;
    }

    /// <summary>把笔画按矩形切成"框外"的连续段；框内那一段丢弃。按 2px 加密采样，切口误差不超过 2px。</summary>
    private static List<InkStroke> SplitOutsideRect(InkStroke st, float cx, float cy, float halfW, float halfH)
    {
        var result = new List<InkStroke>();
        var current = new List<InkSample>();
        bool anyOutside = false;
        float left = cx - halfW, right = cx + halfW, top = cy - halfH, bottom = cy + halfH;
        List<InkSample> source = DensifySamples(st.Points, 2.0f);

        foreach (InkSample p in source)
        {
            bool inside = p.X >= left && p.X <= right && p.Y >= top && p.Y <= bottom;
            if (!inside)
            {
                current.Add(p);
                anyOutside = true;
            }
            else if (current.Count > 0)
            {
                FlushSplit(result, current);
            }
        }
        FlushSplit(result, current);

        if (!anyOutside)
            result.Clear();
        return result;
    }

    private static RectI RectAround(float x, float y, float halfW, float halfH) =>
        new((int)MathF.Floor(x - halfW - 2), (int)MathF.Floor(y - halfH - 2),
            (int)MathF.Ceiling(x + halfW + 2), (int)MathF.Ceiling(y + halfH + 2));

    private static List<InkSample> DensifySamples(List<InkSample> points, float step)
    {
        var result = new List<InkSample>();
        if (points.Count == 0)
            return result;
        result.Add(points[0]);
        for (int i = 1; i < points.Count; i++)
        {
            InkSample a = points[i - 1], b = points[i];

            // 零宽点是"断笔"标记（几何图形的多条子路径靠它分隔）。这里必须原样照搬、
            // 绝不能插值：一旦跨过它插值，宽度就从 0 渐变成实线，子路径直接被连起来。
            if (a.Width <= 0.01f || b.Width <= 0.01f)
            {
                result.Add(b);
                continue;
            }

            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            int n = Math.Max(1, (int)MathF.Ceiling(len / step));
            for (int k = 1; k <= n; k++)
            {
                float t = (float)k / n;
                result.Add(a with
                {
                    X = a.X + dx * t,
                    Y = a.Y + dy * t,
                    Width = a.Width + (b.Width - a.Width) * t,
                    Ticks = 0,
                });
            }
        }
        return result;
    }

    private static void FlushSplit(List<InkStroke> output, List<InkSample> points)
    {
        if (points.Count >= 2)
        {
            var copy = new List<InkSample>(points);
            output.Add(new InkStroke
            {
                Id = 0,
                Points = copy,
                Bounds = BoundsOf(copy),
            });
        }
        points.Clear();
    }

    /// <summary>线段 a→b 与圆的两个交点中，靠近 a 的那个；没有交点就不加。</summary>
    private static void AddCircleCrossing(List<InkSample> output, InkSample a, InkSample b,
        float cx, float cy, float radius)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float fx = a.X - cx, fy = a.Y - cy;
        float A = dx * dx + dy * dy;
        if (A < 1e-6f)
            return;
        float B = 2 * (fx * dx + fy * dy);
        float C = fx * fx + fy * fy - radius * radius;
        float disc = B * B - 4 * A * C;
        if (disc < 0)
            return;
        float root = MathF.Sqrt(disc);
        float t1 = (-B - root) / (2 * A);
        float t2 = (-B + root) / (2 * A);
        float t = t1 is > 0 and < 1 ? t1 : (t2 is > 0 and < 1 ? t2 : -1);
        if (t < 0)
            return;
        output.Add(a with
        {
            X = a.X + dx * t,
            Y = a.Y + dy * t,
            Width = a.Width + (b.Width - a.Width) * t,
        });
    }

    private static float Distance(float x1, float y1, float x2, float y2)
    {
        float dx = x1 - x2, dy = y1 - y2;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    // ================= 实时收锋（湿墨笔尖） =================

    /// <summary>
    /// 每帧给"还在写的笔画"算一遍末段有效笔宽（照抄 Inkeys 3 的 <c>ApplyLiveTipTaper</c>）。
    ///
    /// <para><b>为什么必须实时</b>：只在抬笔时收锋的话，书写中末端是个满宽圆头，抬手那一帧才变成
    /// 锥形 —— 屏幕上看到的和最后留下的对不上，就是"抬完墨尾巴闪几下"。实时收锋让书写中的形状
    /// 就是最终形状，抬笔只把这一帧的宽度固化成点数据（零跳变）。</para>
    ///
    /// <para><b>预测段一起算</b>：预测点用真实末点的原始笔宽做基准，收锋系数沿同一条弧长曲线连续
    /// 施加，所以"真实段 → 预测段"不会出现细→粗的喇叭口。预测段自带那套 taper
    /// （<see cref="StrokeModeler.BuildPrediction"/> 里的）在这里被统一覆盖。</para>
    /// </summary>
    private void UpdateLiveTaper()
    {
        _predictWidths = null;
        foreach (InkStroke st in _active.Values)
        {
            List<InkSample>? predict = ReferenceEquals(_liveStroke, st) && _predictActive && _predictPts.Count >= 2
                ? _predictPts
                : null;

            int oldFrom = st.LiveFrom;
            int first = ComputeLiveTaper(st, predict, out float[]? widths, out float[]? predWidths);

            // 收锋算不出来（first < 0）时**保留上一次的结果**，不要清空。
            //
            // 为什么：ComputeLiveTaper 里有效长度带"停笔时间衰减"
            // (1 - smoothstep(age / LiveTailSeconds))，超过 55ms 就整条尾巴消失。
            // 鼠标抬手几乎是即时的，age≈0，没问题；但触摸屏抬手要等
            // ContactTracker 的抬手确认（LiftConfirmMs，几百毫秒），
            // 到 CmdEnd 时 age 早就超出窗口 —— 于是湿墨期间看得见的笔锋，
            // 一抬手就没了，最终形态变成"硬笔"。保留上一次的非空结果即可。
            if (first < 0 && st.LiveWidths is { Length: > 0 })
                continue;

            // 新窗口 ∪ 旧窗口一起标脏：旧窗口里被收细的点离开窗口后必须恢复满宽，
            // 否则会在笔迹中段永远留着一个细腰。
            int markFrom = oldFrom >= 0 && first >= 0 ? Math.Min(oldFrom, first) : Math.Max(oldFrom, first);
            if (markFrom >= 0)
                MarkDirty(BoundsFrom(st, markFrom));

            st.LiveWidths = widths;
            st.LiveFrom = first;
            if (ReferenceEquals(_liveStroke, st))
                _predictWidths = predWidths;
        }
    }

    /// <summary>
    /// 实时/最终共用的收锋（Inkeys 3 的 <c>ApplyLiveTipTaper</c>）：窗口按末点往回
    /// <see cref="LiveTailSeconds"/> 秒取，笔尖比例由<b>窗口弧长 / 笔半径</b>决定，
    /// 再沿<b>弧长</b>施加。
    ///
    /// <para><b>为什么不能按“点龄比例”施加</b>：收尾时手会自然减速，最后几像素占掉大半个
    /// 时间窗，按时间比例就会把那几像素一路压到 0.3× —— 看起来就是“最后一段骤然变细”。
    /// 按弧长施加时同样的收锋量摊在同样长的<b>距离</b>上，减速不会让尾巴变尖。</para>
    ///
    /// <para><b>笔尖比例</b> = 1 - 0.7 × smoothstep(有效弧长 / (4 × 半径))：有效长度达到
    /// 2 倍笔身直径才收到 30%，1 倍直径约 65%，0.5 倍约 89%，停住（0）完全不收 —— 短锋不会被收成针。</para>
    /// </summary>
    private static int ComputeLiveTaper(InkStroke st, List<InkSample>? predict,
        out float[]? widths, out float[]? predictWidths)
    {
        widths = null;
        predictWidths = null;

        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n < 2 || pts[0].Ticks == 0 || !InkSettings.Taper)
            return -1;

        // ① 时间窗：从末点往回 LiveTailSeconds，窗口弧长 = 速度 × 时间窗
        long endTicks = pts[n - 1].Ticks;
        long windowTicks = (long)(LiveTailSeconds * Stopwatch.Frequency);
        long startTicks = endTicks - windowTicks;
        int first = n - 1;
        while (first > 0 && pts[first - 1].Ticks >= startTicks)
            first--;

        float windowLength = 0f;
        float refRadius = pts[first].Width * 0.5f;
        for (int i = first + 1; i < n; i++)
        {
            windowLength += Dist(pts[i - 1], pts[i]);
            refRadius = MathF.Max(refRadius, pts[i].Width * 0.5f);
        }
        if (windowLength <= 0.5f || refRadius <= 0.1f)
            return -1;

        // 时间窗在高回报率下可能只覆盖几个像素（120Hz 面板、快速甩笔时尤其明显），
        // 于是收锋被压在一个极短的弧长里，看起来就是"一刀切"。
        // 给窗口设一个弧长下限：至少能容纳 2 倍笔身直径，收锋才有渐进的余地。
        float minWindow = 4f * refRadius;
        if (windowLength < minWindow)
        {
            // 从末点往回补点，直到弧长够；补不动（整条笔画就这么短）就按现有长度收，
            // 但把有效长度限制在窗口弧长内，避免"窗口比整条笔画还长"导致 TipScale 恒为最细。
            float accumulated = 0f;
            int index = n - 1;
            while (index > 0 && accumulated < minWindow)
            {
                accumulated += Dist(pts[index - 1], pts[index]);
                index--;
            }
            windowLength = MathF.Max(windowLength, MathF.Min(accumulated, minWindow));
        }

        // ② 预测段是同一条收锋曲线的延续，弧长要一起算：否则真实笔尖先被收到最细，
        //    预测段再等宽接出去，看起来就是末端突然细一截 + 一根细针。
        float predictLength = 0f;
        if (predict is { Count: >= 2 })
        {
            for (int i = 1; i < predict.Count; i++)
                predictLength += Dist(predict[i - 1], predict[i]);
        }

        // ③ 停笔时间吃掉有效长度：抬笔时 age≈0 是完整收锋，停住越久尾巴越短
        double age = SecondsSince(endTicks);
        float sourceLength = windowLength + predictLength;
        float effective = sourceLength * (1f - SmoothStep01((float)(age / LiveTailSeconds)));

        // 同一个输入间期内收锋长度只能缩短不能变长（Inkeys liveTipLength），
        // 否则补点/渲染帧率会让笔尖每帧“呼吸”。
        if (st.LiveInputTicks == endTicks && st.LiveEffective > 0f && effective > st.LiveEffective)
            effective = st.LiveEffective;
        st.LiveInputTicks = endTicks;
        st.LiveEffective = effective;

        if (effective <= 0.5f)
            return -1;

        float tipScale = 1f + (TaperTipScaleMax - 1f) * SmoothStep01(effective / (4f * refRadius));
        float taperStart = sourceLength - effective;

        // ④ 沿弧长施加：收锋区之前保持原宽
        float[] w = new float[n - first];
        w[0] = pts[first].Width;
        float arc = 0f;
        for (int i = first + 1; i < n; i++)
        {
            arc += Dist(pts[i - 1], pts[i]);
            w[i - first] = pts[i].Width * TaperFactor(arc, taperStart, effective, tipScale);
        }
        widths = w;

        if (predict is { Count: >= 2 })
        {
            // 预测点自带的 taper 在这里被统一覆盖：笔宽一律以真实末点的原始宽度为基准，
            // 系数沿弧长继续走，所以“真实段 → 预测段”不会有细→粗的喇叭口。
            float baseW = pts[n - 1].Width;
            float[] pw = new float[predict.Count];
            float parc = arc;
            pw[0] = baseW * TaperFactor(parc, taperStart, effective, tipScale);
            for (int i = 1; i < predict.Count; i++)
            {
                parc += Dist(predict[i - 1], predict[i]);
                pw[i] = baseW * TaperFactor(parc, taperStart, effective, tipScale);
            }
            predictWidths = pw;
        }

        return first;
    }

    /// <summary>
    /// 用轮廓填充画一条笔画。返回 false = 这条没有可画内容或几何创建失败，
    /// 调用方退回逐段 DrawLine（观感退一档，但仍然正确）。
    /// </summary>
    private bool TryFillOutline(IntPtr renderTarget, IntPtr brush, List<InkSample> pts,
        float[]? live, int liveFrom, RectI region)
    {
        // 只画落在更新区里的那些段：裁剪到脏区附近，长笔画不会每帧重算整条轮廓。
        int from = 0, to = pts.Count - 1;
        while (from < to && !WidthAt(pts, live, liveFrom, from + 1).Equals(0f) &&
               !SegmentTouches(pts[from], pts[from + 1], MathF.Max(WidthAt(pts, live, liveFrom, from), WidthAt(pts, live, liveFrom, from + 1)), region))
            from++;
        while (to > from && !SegmentTouches(pts[to - 1], pts[to], MathF.Max(WidthAt(pts, live, liveFrom, to - 1), WidthAt(pts, live, liveFrom, to)), region))
            to--;
        if (to - from < 1)
            return false;

        // 两端各多带一个点，避免轮廓在脏区边界被切成没有半圆的开口。
        int start = Math.Max(0, from - 1);
        int end = Math.Min(pts.Count - 1, to + 1);
        var slice = start == 0 && end == pts.Count - 1 ? pts : pts.GetRange(start, end - start + 1);
        // 笔宽一律"按点的绝对下标"展开成与切片一一对应的数组。
        // ⚠ 原来是把 live 数组按 start-LiveFrom 切片（而且符号还写反了），只要
        // LiveFrom 落在切片内部，宽度就会整体错位若干个点 —— 表现就是
        // "湿墨期间全是毛刺、抬笔后立刻正常"（抬笔时 LiveWidths 被置空，
        // 退回点上的原始宽度，错位消失）。
        float[] sliceWidths = new float[slice.Count];
        for (int i = 0; i < slice.Count; i++)
            sliceWidths[i] = WidthAt(pts, live, liveFrom, start + i);

        List<List<Gfx.D2D1_POINT_2F>>? loops = StrokeOutline.Build(slice, sliceWidths, 0);
        if (loops is null)
            return false;
        bool ok = StrokeOutline.FillOutline(renderTarget, brush, loops, _d2dFactory);
        if (!_loggedOutline)
        {
            _loggedOutline = true;
            Log.Write($"[轮廓填充] 笔画={pts.Count}点 切片={slice.Count} 环={loops.Count} 结果={(ok ? "成功" : "失败→退回逐段")}");
        }
        return ok;
    }

    /// <summary>两端带笔宽的线段包围盒是否与更新区相交。</summary>
    private static bool SegmentTouches(InkSample a, InkSample b, float width, RectI region)
    {
        float pad = width * 0.5f + 2f;
        float l = MathF.Min(a.X, b.X) - pad, r = MathF.Max(a.X, b.X) + pad;
        float t = MathF.Min(a.Y, b.Y) - pad, bo = MathF.Max(a.Y, b.Y) + pad;
        return l < region.R && region.L < r && t < region.B && region.T < bo;
    }

    /// <summary>某个弧长位置的收锋系数（1 = 原始笔宽，<see cref="TaperTipScaleMax"/> = 最细的笔尖）。</summary>
    private static float TaperFactor(float arc, float taperStart, float effective, float tipScale)
    {
        if (arc <= taperStart)
            return 1f;
        float progress = Math.Clamp((arc - taperStart) / effective, 0f, 1f);
        return 1f + (tipScale - 1f) * SmoothStep01(progress);
    }

    /// <summary>从某个采样到末尾的包围盒（实时收锋窗口的重画范围）。</summary>
    private static RectI BoundsFrom(InkStroke st, int from)
    {
        List<InkSample> pts = st.Points;
        RectI r = RectI.Empty;
        for (int i = Math.Max(0, from); i < pts.Count; i++)
            r = RectI.Union(r, pts[i].BoundsAt());
        return r;
    }

    /// <summary>
    /// 抬笔固化：把最后一帧渲染用的有效笔宽写回点数据，形状原样留下，不再按抬笔时刻重算收锋。
    /// <para>返回 false = 没有缓存（刚按下就抬起、或合成样本），调用方退回 <see cref="ApplyTaper"/>。</para>
    /// </summary>
    private static bool SolidifyLiveTaper(InkStroke st)
    {
        if (st.LiveWidths is not { Length: > 0 } live || st.LiveFrom < 0)
            return false;

        List<InkSample> pts = st.Points;
        int from = st.LiveFrom;
        for (int i = from; i < pts.Count; i++)
        {
            // 缓存之后又追加的点（弹簧追平）沿用末端宽度，保持笔尖形状。
            float w = i - from < live.Length ? live[i - from] : live[^1];
            pts[i] = pts[i] with { Width = w };
        }

        st.LiveWidths = null;
        st.LiveFrom = -1;
        st.LiveEffective = 0f;
        st.LiveInputTicks = 0;
        return true;
    }

    /// <summary>
    /// 抬笔收锋：照抄 Inkeys 3 的 <c>ApplyLiveTipTaper</c>。
    ///
    /// <para>① 用<b>时间</b>定窗口：从末点往回取最后 <see cref="LiveTailSeconds"/> 秒那段，
    /// 于是窗口弧长 = 速度 × 时间窗（写快尾巴长、写慢尾巴短）。
    /// ② <paramref name="ageSeconds"/> = 抬笔时刻距最后一次输入的时间，停笔越久尾巴越短，
    /// 超过时间窗就完全不出尾巴（圆头收笔，Inkeys 3 就是这样）。
    /// ③ 尖端比例 = 1 - 0.7 × smoothstep(窗口弧长 / (4 × 笔半径))：短尾巴只轻微收，长尾巴收到 30%。</para>
    ///
    /// <para>必须在抬笔时一次性改宽度并重画（不能每帧按"距笔尖第几个点"重算，那样离开重画窗口的
    /// 点不会被更新，宽度序列里会留下凹点）。</para>
    /// </summary>
    private static void ApplyTaper(InkStroke st, double ageSeconds)
    {
        // 矢量形状（矩形/三角形/直线/圆）用 Ticks=0 创建，明确不要收锋。
        if (st.Points.Count == 0 || st.Points[0].Ticks == 0)
            return;
        if (!InkSettings.Taper)
            return;

        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n < 2)
            return;

        // ① 时间窗：末点所在时间往回 LiveTailSeconds
        double endT = Seconds(pts[n - 1].Ticks);
        double startT = endT - LiveTailSeconds;
        int first = n - 1;
        while (first > 0 && Seconds(pts[first - 1].Ticks) >= startT)
            first--;

        // ② 窗口弧长 / 参考半径（窗口内最大笔宽的一半）
        float windowLength = 0f;
        float refRadius = pts[first].Width * 0.5f;
        bool hasTime = false;
        for (int i = first + 1; i < n; i++)
        {
            windowLength += Dist(pts[i - 1], pts[i]);
            refRadius = MathF.Max(refRadius, pts[i].Width * 0.5f);
            hasTime |= pts[i].Ticks != pts[i - 1].Ticks;
        }
        // 没有时间戳（合成/测试样本）：给一个中性窗口，避免退化成"完全不收锋"
        if (!hasTime)
            windowLength = MathF.Max(pts[n - 1].Width * 4f, 14f);
        if (windowLength <= 0.5f || refRadius <= 0.1f)
            return;

        // ② 停笔时间吃掉窗口：抬笔那一刻 age≈0 就是完整窗口。
        //    ⚠ 触摸屏的抬手是"确认"出来的（ContactTracker.LiftConfirmMs），
        //    CmdEnd 到达时 age 往往是几百毫秒，直接 clamp 到窗口上限会把尾巴整条吃掉，
        //    结果就是"写的时候有笔锋、抬手后变硬笔"。这里让 age 只作为微调，
        //    不再能把收锋完全清零。
        double age = Math.Clamp(ageSeconds, 0.0, LiveTailSeconds * 0.5);
        float effective = windowLength * (1f - SmoothStep01((float)(age / LiveTailSeconds)));
        if (effective <= 0.5f)
            return;

        float tipScale = 1f - 0.7f * SmoothStep01(effective / (4f * refRadius));

        // ③ 沿弧长施加：收锋区之前不动
        float taperStart = windowLength - effective;
        float arc = 0f;
        for (int i = first + 1; i < n; i++)
        {
            arc += Dist(pts[i - 1], pts[i]);
            if (arc <= taperStart)
                continue;

            float progress = Math.Clamp((arc - taperStart) / effective, 0f, 1f);
            float factor = 1f + (tipScale - 1f) * SmoothStep01(progress);
            pts[i] = pts[i] with { Width = pts[i].Width * factor };
            st.Bounds = RectI.Union(st.Bounds, pts[i].BoundsAt());
        }
    }

    /// <summary>跟 Chromium/Inkeys 的 SmoothStep01 一致：clamp 后 smoothstep。</summary>
    private static float SmoothStep01(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static double Seconds(long ticks) =>
        ticks <= 0 ? 0 : ticks / (double)Stopwatch.Frequency;

    /// <summary>距某个时间戳过了多久（秒）。</summary>
    private static double SecondsSince(long ticks)
    {
        if (ticks <= 0)
            return 0;
        long now = Stopwatch.GetTimestamp();
        return now <= ticks ? 0 : (now - ticks) / (double)Stopwatch.Frequency;
    }

    private static float Dist(InkSample a, InkSample b)
    {
        float dx = a.X - b.X, dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// 画一段直线（两端笔宽 wa/wb）。
    ///
    /// <para>等宽段：一条圆头线即可（相邻段的圆头互相补位，拐角不缺口）。</para>
    ///
    /// <para>变宽段（收锋尾巴、接触尺寸模式）不能再用圆头：每条子线宽度恒定，宽子线的圆头端
    /// 会盖住窄子线，台阶全是半圆弧 —— 一条收锋尾巴看起来就是"一堆圆堆出来的"。
    /// 改用<b>平头</b>子线拼成连续楔形：子线共享端点，宽度阶差 ≤0.6px，
    /// 楔形的两条边在抗锯齿下就是平滑渐变；末端补一个半径 = 末端半宽的小圆 ——
    /// 笔画中间它恰好被下一段的圆头盖掉（同半径），笔画末尾它就是圆笔尖。</para>
    /// </summary>
    private static void StrokeSegment(Vtbl.DrawLine drawLine, Vtbl.FillEllipse fillEllipse, IntPtr rt, IntPtr brush,
        float ax, float ay, float bx, float by, float wa, float wb, RectI region, IntPtr style)
    {
        // 宽度 0 的采样是"断笔"标记：图形由多条不相连的子路径组成（坐标轴、虚线、立方体的隐藏边），
        // 展开成一条折线时用零宽点分隔。这里跳过跨过它的那一段，等于在这两个子路径之间抬笔。
        if (wa <= 0.01f || wb <= 0.01f)
            return;

        if (!BoxTouches(ax, ay, bx, by, MathF.Max(wa, wb), region))
            return;

        if (MathF.Abs(wb - wa) <= 0.6f)
        {
            drawLine(rt, Vtbl.PackPoint(ax, ay), Vtbl.PackPoint(bx, by), brush,
                MathF.Max(0.35f, (wa + wb) * 0.5f), style);
            return;
        }

        int steps = Math.Clamp((int)MathF.Ceiling(MathF.Abs(wb - wa) / 0.6f), 2, 24);
        float px = ax, py = ay, pw = wa;
        for (int k = 1; k <= steps; k++)
        {
            float u = (float)k / steps;
            float nx = ax + (bx - ax) * u;
            float ny = ay + (by - ay) * u;
            float nw = wa + (wb - wa) * u;
            drawLine(rt, Vtbl.PackPoint(px, py), Vtbl.PackPoint(nx, ny), brush,
                MathF.Max(0.35f, (pw + nw) * 0.5f), IntPtr.Zero);
            px = nx;
            py = ny;
            pw = nw;
        }

        float r = wb * 0.5f;
        if (r >= 0.2f)
        {
            var tip = new Gfx.D2D1_ELLIPSE(bx, by, r, r);
            fillEllipse(rt, ref tip, brush);
        }
    }

    /// <summary>线段（含两端笔宽）的包围盒是否与更新区相交。坐标是屏幕物理像素。</summary>
    private static bool BoxTouches(float ax, float ay, float bx, float by, float width, RectI region)
    {
        float pad = width * 0.5f + 1f;
        float l = MathF.Min(ax, bx) - pad, r = MathF.Max(ax, bx) + pad;
        float t = MathF.Min(ay, by) - pad, bo = MathF.Max(ay, by) + pad;
        return l < region.R && region.L < r && t < region.B && region.T < bo;
    }

    private static IntPtr GetBrush(IntPtr renderTarget, InkSample s, Dictionary<uint, IntPtr> brushes)
    {
        uint key = ((uint)s.A << 24) | ((uint)s.R << 16) | ((uint)s.G << 8) | s.B;
        if (brushes.TryGetValue(key, out IntPtr cached))
            return cached;

        var color = new D2D1_COLOR_F(s.R / 255f, s.G / 255f, s.B / 255f, s.A / 255f);
        var createBrush = Vtbl.Slot<Vtbl.CreateBrush>(renderTarget, Gfx.SlotRtCreateSolidColorBrush);
        int hr = createBrush(renderTarget, ref color, IntPtr.Zero, out IntPtr brush);
        if (hr < 0 || brush == IntPtr.Zero)
        {
            Log.Hr("CreateSolidColorBrush", hr);
            brushes[key] = IntPtr.Zero;
            return IntPtr.Zero;
        }
        brushes[key] = brush;
        return brush;
    }

    // ================= 清理 =================

    private void ReleaseAll()
    {
        ReleaseUlwResources();
        Vtbl.Release(_previewSurface);
        Vtbl.Release(_previewVisual);
        Vtbl.Release(_surface);
        Vtbl.Release(_visual);
        Vtbl.Release(_target);
        Vtbl.Release(_strokeStyle);
        _previewSurface = IntPtr.Zero;
        _previewVisual = IntPtr.Zero;
        _surface = IntPtr.Zero;
        _visual = IntPtr.Zero;
        _target = IntPtr.Zero;
        _strokeStyle = IntPtr.Zero;

        if (_device is not null)
        {
            Vtbl.Release(_device.Ptr);
            _device = null;
        }
        Vtbl.Release(_d2dFactory);
        _d2dFactory = IntPtr.Zero;
        Vtbl.Release(_d3dContext);
        _d3dContext = IntPtr.Zero;
        Vtbl.Release(_d3dDevice);
        _d3dDevice = IntPtr.Zero;
    }

    public override void Dispose()
    {
        base.Dispose();
        try { _thread?.Join(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _initDone.Dispose();
    }
}

internal static class InkSampleExtensions
{
    public static RectI BoundsAt(this InkSample s) => RectI.Around(s.X, s.Y, s.Width / 2f);
}
