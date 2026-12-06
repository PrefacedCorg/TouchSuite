using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TouchSuite.RawInput;

namespace TouchSuite.Ink;

/// <summary>
/// 上层 WPF 窗口：工具栏 + 输入 + 模式切换。
///
/// <para>层次是靠两个窗口的 HWND 顺序实现的（不是同一窗口叠两层）：底层是原生画布核心
/// （<see cref="NativeSurface"/>，由 AOT DLL 创建的全屏 Win32 窗口）承载 DComp 墨迹，本窗口置顶并铺满整屏，批注模式下它就是输入目标；鼠标模式给本窗口加上
/// WS_EX_TRANSPARENT，点击就穿到桌面去。</para>
/// </summary>
public partial class MainWindow : Window, IMouseHost
{
    private const int HWND_TOPMOST = -1;

    /// <summary>点按判定半径（屏幕物理像素）：所有采样都在这个圆内就算"点一下"，抬手取消不留墨。</summary>
    private const double TapCancelDistancePx = 5.0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    }

    [DllImport("user32.dll")] private static extern bool ClipCursor(ref RECT rect);
    [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr rect);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extraInfo);
    [DllImport("user32.dll")] private static extern int ShowCursor(bool show);

    // ---- DWM 合成计时：区分"显示/合成器只有 30Hz"和"我们自己画得慢" ----
    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_RATE
    {
        public uint Numerator, Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_TIMING_INFO
    {
        public uint cbSize;
        public DWM_RATE rateRefresh;
        public ulong qpcRefreshPeriod;
        public DWM_RATE rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong cFramePending;
        public ulong cFrameUpdates;
        public ulong qpcFrameComplete;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO info);

    private IInkSurface? _inkWindow;
    private IInkLayer? _layer;

    /// <summary>右上角调试浮层的帧统计：每 500ms 从墨迹层取一次增量算 FPS / 帧时间。</summary>
    private readonly DispatcherTimer _perfTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _perfFrames;
    private long _perfBusyTicks;
    private long _perfStamp;

    /// <summary>工具栏状态的唯一来源（MVVM）：模式/工具/颜色/粗细/橡皮/双指/手掌擦/几何。</summary>
    private readonly InkToolViewModel _vm;

    private int _widthMode;
    private double _widthScale = 2.5;
    private double _pressureInfluence;

    /// <summary>XAML 加载完成前不算用户改粗细：初始化时滑块被 Minimum 强制改值会误写 settings.json。</summary>
    private bool _uiReady;

    private int _eraserCursorPointer = -1;

    private readonly Dictionary<int, Point> _shapeAnchors = new();
    private ContextMenu? _shapeMenu;
    private double _eraserAreaSize = 40;
    private float _lastContactW;
    private float _lastContactH;

    private int _strokeSeq;

    /// <summary>落笔在工具栏内的触点：整笔作废到抬笔。</summary>
    private readonly HashSet<int> _toolbarSuppressed = new();

    /// <summary>抬手确认窗口内已冻结预测尾巴的笔画。</summary>
    private readonly HashSet<int> _predictionHeld = new();

    // ---- 输入：RawInput（触摸 HID 自解析 + 鼠标 RAWMOUSE） ----
    private readonly HashSet<int> _mouseDown = new();

    /// <summary>原生鼠标路由用过的 pointerId（0=首只鼠标，之后是 -1、-2……）。用来和触摸 id 区分。</summary>
    private readonly HashSet<int> _mousePointers = new();
    private readonly Dictionary<int, FrameworkElement> _mouseCursors = new();

    /// <summary>当前是否"隐藏系统指针 + 每只鼠标一个软件光标"（多鼠标模式）。单鼠标时用真实系统指针。</summary>
    private bool _softwareCursors;

    /// <summary>
    /// 已经确认过"两只鼠标同时在使用"，只在<b>批注模式内</b>保持。
    /// 一旦退出批注就清掉：点回批注仍是单鼠标（系统指针），必须重新满足"≥2 只同时动"才回到多鼠标。
    /// </summary>
    private bool _multiMouseLatched;
    private readonly Dictionary<int, FrameworkElement> _toolbarItems = new();
    private bool _cursorPinned;

    /// <summary>滑块拖动 / 下拉弹层期间把系统光标交还给 WPF，这时软件光标与原生路由都暂停。</summary>
    private bool _systemCursor;
    private ComboBox? _openCombo;

    /// <summary>是否已经用 ShowCursor(false) 把系统指针隐藏（成对调用，别把计数器弄歪）。</summary>
    private bool _cursorHidden;

    /// <summary>模态设置对话框打开期间暂停原生鼠标路由，避免把对话框上的点击画进画布。</summary>
    private bool _settingsOpen;

    private readonly HashSet<ComboBox> _hookedCombos = new();
    private bool _hitsLogged;

    /// <summary>工具栏条的屏幕矩形：指针进到这片区域才把系统指针露出来。</summary>
    private Rect _toolbarScreenRect;
    private DispatcherTimer? _rawMouseWatch;
    private DispatcherTimer? _liftWatch;

    /// <summary>
    /// 诊断开关（TSSUITE_SMALL_WINDOW=1）：把上层窗口缩成工具栏大小，等于把整张全屏 layered WPF 层
    /// 从 DWM 合成里摘掉。用来对比 DWM 的 GPU 占用，判断 4K 掉帧的成本在这层 WPF 还是墨迹的 DComp 表面。
    /// 代价：ShapeGrid / 光标层这些全屏覆盖层会被窗口裁掉，落笔遮挡判定也要临时关闭。
    /// </summary>
    private readonly bool _diagSmallWindow =
        Environment.GetEnvironmentVariable("TSSUITE_SMALL_WINDOW") == "1";

    private IntPtr _hwnd;
    private HwndSource? _hwndSrc;
    private HwndSourceHook? _wndProcHook;    // 必须存字段，否则委托被 GC 后回调悬空
    private ContactTracker? _tracker;

    // ---- 输入源诊断计数：状态栏里直接看"这条路上有没有报文"，不用翻日志 ----




    /// <summary>跟踪日志用的消息序号与上一消息时刻（--inputtrace）。</summary>
    private long _traceSeq;
    private long _lastTraceTicks;

    private readonly List<ContactTracker.ContactEvent> _events = new();
    private string _rawInfo = "";
    private bool _touchRawOk;
    private bool _mouseRawOk;
    private int _touchDeviceCount;

    /// <summary>DComp 没能启用时的原因（成功则空），右上角调试浮层显示。</summary>
    private string _backendReason = "";

    /// <summary>正在用线擦的触点（全部抬起才提交删除）。</summary>
    private readonly HashSet<int> _lineErasePointers = new();

    // ---- 手势阈值 ----
    private const float PalmMinSizePx = 24f;
    private readonly HashSet<int> _palmPointers = new();
    private readonly HashSet<int> _gestureIgnore = new();
    private bool _gestureActive;
    private int _gestureA, _gestureB;
    private readonly Dictionary<int, Point> _gestureCurrent = new();
    private readonly Dictionary<int, Point> _gestureLast = new();

    /// <summary>两指间距至少这么远才可能是"有意双指"；太近多半是同一根手指被重复上报。</summary>
    private const double GestureMinSeparationPx = 40.0;

    // 双指手势模式（常规）：够用就好；单指书写不误触发靠"两指都必须移动"保证。
    private const long GestureHoldMs = 100;
    private const double GestureEachPx = 12.0;
    private const double GestureMidPx = 24.0;
    private const double GestureSpanPx = 24.0;
    private const double GestureAngleDeg = 10.0;

    // 自动手势模式（严苛）：只认"双指捏合/张开"，别的动作一律按多指书写。
    private const long AutoGestureHoldMs = 200;

    /// <summary>间距至少变化这么多才算捏合/张开。</summary>
    private const double AutoGestureSpanPx = 40.0;

    /// <summary>每根手指沿两指连线方向至少要移动这么多（方向和连线垂直的那种不算）。</summary>
    private const double AutoGesturePinchEachPx = 16.0;

    /// <summary>捏合时中点不该乱跑；漂移超过这个就当成"各自在写"。</summary>
    private const double AutoGestureMidDriftPx = 50.0;

    /// <summary>捏合不该带明显旋转。</summary>
    private const double AutoGestureAngleDeg = 12.0;

    /// <summary>起手两指离得太远（左右各坐着一个人）不认，单人手势的跨度不会这么大。</summary>
    private const double AutoGestureMaxSeparationPx = 400.0;

    /// <summary>自动模式的候选期最长存活时间：两个人一直写下去，候选早晚会凑出"像捏合"的数据。</summary>
    private const long AutoGestureCandidateTtlMs = 1200;

    private long ArmHoldMs => _vm.StrictGesture ? AutoGestureHoldMs : GestureHoldMs;

    /// <summary>候选期状态：第二指刚落，还没确认是手势；期间原笔画照常书写。</summary>
    private bool _gestureCandidate;
    private int _gestureCandA, _gestureCandB;
    private Point _gestureCandStartA, _gestureCandStartB;
    private Point _gestureCandCurA, _gestureCandCurB;
    private long _gestureCandTicks;

    // 虚拟屏范围 + 墨迹层范围（层只铺主屏，RawInput 坐标按虚拟屏换算后裁剪进来）
    private int _vx, _vy, _vw, _vh, _layerW, _layerH;

    // 探针计数（--inputprobe 用）
    private int _probeFrames, _probeSubReports, _probeContacts;

    /// <summary>当前帧的来源设备短名（日志用）：三台触摸设备同时注册时，必须能分清笔画/抬手来自哪个设备。</summary>
    private string _curDevice = "";
    private int _rawWmInputCount;             // WM_INPUT 消息总数（不管解没解出来），用来区分"没来"与"来了解不出"
    private Stopwatch? _probeWatch;

    /// <summary>
    /// 本次要用的采样时间戳（QPC）。0 = 用当前时刻。
    /// <para>一条消息里带回多个历史子帧时，它们必须是<b>不同</b>的时间戳；否则
    /// <see cref="StrokeModeler.Update"/> 会因 dt&lt;=0 直接跳过建模，那些点退化成未平滑的原始点，
    /// 笔画出现折角、速度估计失真，快写/转圈时就会"一顿一甩"。RawInput 按子帧数把消息间隔回推分摊。</para>
    /// </summary>
    private long _pendingSampleTicks;

    /// <summary>上一批 RawInput 消息到达的时刻（用来把一次批量里的多个子帧还原成时间正序）。</summary>
    private long _lastRawBatchTicks;

    // ---- 输入投递延迟探针：输入线程收到 WM_INPUT → UI 线程真正开始处理 ----
    // 这一段纯粹是"WakeMessage 排到 UI 消息队列后面"的等待，和渲染无关；画一笔就能看出它有多少。
    private readonly long[] _uiHop = new long[256];
    private int _uiHopCount, _uiHopIndex, _uiHopSamples;
    // 最近一次 [输入延迟] 窗口的 P50/P95（ticks），调试浮层用
    private long _uiHopP50Ticks, _uiHopP95Ticks;

    // 厂商时间戳 0x0D:0x80 → QPC 时间轴（按 ~1ms/单位映射，跳变时回退到消息到达时间）
    private bool _hasScanTime;
    private uint _lastScanTime;
    private long _lastScanQpc;
    private readonly double _ticksPerScanUnit = Stopwatch.Frequency / 1000.0;

    /// <summary>触点 id → 本次笔画 id（0 表示"这根在擦"，不建笔画）。多指的关键就是这份表。</summary>
    private readonly Dictionary<int, int> _strokeOfPointer = new();

    /// <summary>触点 id → 它最近一次的落点（只用于「互斥失效」同刻断言，不参与绘制）。</summary>
    private readonly Dictionary<int, Point> _lastPointOf = new();
    private readonly Dictionary<int, List<InkSample>> _strokeSamples = new();
    private readonly Dictionary<int, Point> _strokeStart = new();
    private readonly Dictionary<int, long> _strokeDownTicks = new();
    private readonly Dictionary<int, long> _strokeFirstMoveTicks = new();
    private readonly List<Point> _snapEndpoints = new();
    private const double SnapRadiusPx = 14.0;
    private const int MaxSnapEndpoints = 256;

    /// <summary>几何网格间距（屏幕物理像素）：拖动生成图形时，靠近交点的起止点会被吸过去。</summary>
    private const double ShapeGridStepPx = 24.0;

    /// <summary>网格磁吸半径：只有离交点这么近才对齐，其余位置保留手指原样，画起来才不顺拐。</summary>
    private const double ShapeSnapRadiusPx = 12.0;



    /// <summary>边长标签的复用池（拖动时每帧更新文字与位置，不反复创建控件）。</summary>
    private readonly List<Border> _shapeLabelPool = new();

    /// <summary>每个触点当前占用的几何预览槽位（子路径按 baseId+i 分开，避免被连成折线）。</summary>
    private readonly Dictionary<int, int[]> _shapePreviewIds = new();

    public MainWindow()
    {
        InkSettings.Load();
        RawHidTouch.OverflowMergeEnabled = InkSettings.OverflowMerge;
        Log.Write($"[输入算法] CID0算法={InkSettings.CidZeroAlgorithm} 接触数>槽位合并={InkSettings.OverflowMerge}");
        _vm = new InkToolViewModel();
        _widthMode = InkSettings.WidthMode;
        _widthScale = InkSettings.WidthScale;
        _pressureInfluence = InkSettings.PressureInfluence;
        InitializeComponent();
        DataContext = _vm;

        // 诊断：窗口缩成工具栏大小（只用于测量 DWM 合成成本，见字段注释）
        if (_diagSmallWindow)
        {
            WindowState = WindowState.Normal;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0;
            Top = 0;
            // 窗口只有工具栏那么大，调试浮层挪到工具栏下方，免得盖住右侧按钮。
            DebugPanel.Margin = new Thickness(0, 96, 16, 0);
            Loaded += (_, _) =>
            {
                Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2;
                Log.Write($"[诊断] 上层窗口缩为工具栏大小 {ActualWidth:0}x{ActualHeight:0}（TSSUITE_SMALL_WINDOW=1）");
            };
        }

        ToolbarBorder.LayoutUpdated += (_, _) => PublishToolbarHits();
        // 系统光标临时交还 WPF 期间，鼠标抬起就收回（下拉弹层/菜单开着时等它们关闭）。
        // 用一次性的 Dispatcher 回调而不是定时器：等这一轮输入（含 Button.Click 弹菜单）处理完再判断。
        PreviewMouseUp += (_, _) =>
        {
            if (_systemCursor)
                Dispatcher.BeginInvoke(new Action(ExitSystemCursorIfIdle), DispatcherPriority.Background);
        };
        // 系统指针交还 WPF 后原生路由只放行不转发，指针离开工具栏就靠 WPF 自己的移动事件收回。
        PreviewMouseMove += (_, e) =>
        {
            if (!_systemCursor || RawMouseInput.IsLeftButtonDown)
                return;
            UpdateHoverCursor(PointToScreen(e.GetPosition(this)));
        };
        // 滑块加载时 Minimum=2 会把默认 Value=0 强制成 2 并触发 ValueChanged，
        // 必须先关掉持久化，再按 settings.json 里的值复位，否则每次启动都会把粗细写回 2。
        _uiReady = true;
        _vm.StrokeWidth = InkSettings.Width;
        WidthSlider.Value = _vm.StrokeWidth;
        _eraserAreaSize = InkSettings.EraserAreaSize;

        // 启动时还没有鼠标上报：默认单鼠标系统指针模式。
        _multiMouseLatched = false;
        _softwareCursors = false;
        RawMouseInput.UseSystemPointerPosition = !_softwareCursors;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>
    /// 句柄与 HwndSource 在这里取（不是 Loaded）：WPF 官方建议的时机，保证早于第一次输入。
    /// hook 用来收 WM_INPUT（RawInput）。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSrc = PresentationSource.FromVisual(this) as HwndSource;
        _wndProcHook = WndProcHook;
        _hwndSrc?.AddHook(_wndProcHook);

        _vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        _vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        _vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        _vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
        _layerW = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXSCREEN));
        _layerH = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYSCREEN));
        _tracker = new ContactTracker(_layerW, _layerH) { CidZeroAlgorithm = InkSettings.CidZeroAlgorithm };
        if (InputTrace.Enabled)
            _tracker.Trace = s => InputTrace.Write("K " + s);
        StartLiftWatch();

        Log.Write($"[输入] 句柄=0x{_hwnd.ToInt64():X} hook={(_hwndSrc is not null)} "
                + $"虚拟屏=({_vx},{_vy},{_vw},{_vh}) 墨迹层={_layerW}x{_layerH} "
                + $"DPI={VisualTreeHelper.GetDpi(this).DpiScaleX:0.##}");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (App.InputProbe)
        {
            RunInputProbe();
            return;
        }

        // AOT 核心缺失时不再静默回退：明确告知用户，点确定后再走托管实现。
        if (!NativeCanvas.Available && !App.SelfTest)
        {
            Log.Write("[AOT] 未找到或无法加载 TouchSuite.Ink.Core.dll，等待用户确认后回退托管渲染");
            MessageBox.Show(
                "未找到或无法加载 AOT 画布核心 TouchSuite.Ink.Core.dll。\n\n"
                + "点“确定”后将以托管渲染实现继续启动（DComp 不可用时再回退到 D2D + ULW）。\n\n"
                + "如果这台机器应该有原生核心，请确认该 DLL 与 TouchSuite.Ink.exe 位于同一目录。",
                "TouchSuite 画布核心缺失",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 后端选择顺序：DComp（GPU 合成）→ D2D + ULW（无 DComp 的 GPU 路径）。
        // 两个后端都是独立的纯 Win32 窗口，WPF 窗口只负责工具栏。
        _inkWindow = CreateSurface(layered: false);

        IInkLayer? dcomp = null;
        _backendReason = "";
        if (!InkSettings.DComp)
        {
            _backendReason = "设置里关闭";
            Log.Write("设置：DComp 已关闭 → 直接用 ULW 回退后端");
        }
        else if (_inkWindow.Handle != IntPtr.Zero)
        {
            dcomp = CreateLayer(_inkWindow);
            Log.Write("准备初始化 DComp 墨迹层……");
            if (dcomp.Initialize())
            {
                _layer = dcomp;
                Log.Write($"墨迹层后端 = {dcomp.BackendName}");
            }
            else
            {
                _backendReason = dcomp.LastError;
                Log.Write($"DComp 初始化失败：{dcomp.LastError} → 回退 ULW 层");
            }
        }
        else
        {
            _backendReason = "画布窗口创建失败（AOT 核心未加载？）";
            Log.Write("底层墨迹窗口创建失败 → 回退 ULW 层");
        }

        if (_layer is null)
        {
            string reason = dcomp?.LastError
                ?? (InkSettings.DComp ? "底层窗口创建失败" : "设置里关掉了 DComp");
            dcomp?.Dispose();
            _inkWindow.Dispose();

            // ULW 需要 WS_EX_LAYERED 窗口，DComp 窗口不能复用。
            _inkWindow = CreateSurface(layered: true);
            if (_inkWindow.Handle != IntPtr.Zero)
            {
                // 先试 GPU 的 D2D + ULW：和 DComp 后端共用同一套绘制代码，
                // 平滑/笔锋/预测/半透明合成都一样，只是提交换成脏区读回 + ULW。
                IInkLayer? ulwGpu = CreateLayerUlwGpu(_inkWindow);
                Log.Write($"准备初始化 D2D+ULW 回退层（原因：{reason}）……");
                if (ulwGpu.Initialize())
                {
                    _layer = ulwGpu;
                    Log.Write($"墨迹层后端 = {ulwGpu.BackendName}");
                }
                else
                {
                    // 没有第三个后端了：D2D 连 WARP 都起不来（无 WDDM 驱动的虚拟机、部分远程桌面）
                    // 就只能没有画布 —— 这类机器本来也没有可用的 GPU 合成路径。
                    Log.Write($"D2D+ULW 回退层初始化失败：{ulwGpu.LastError} → 无可用的墨迹后端");
                    _backendReason = ulwGpu.LastError;
                    ulwGpu.Dispose();
                }
            }
            else
            {
                Log.Write("ULW 回退窗口创建失败");
            }
        }

        if (_layer is null)
        {
            Log.Write("没有可用的墨迹后端：本次只显示工具栏，落笔无效");
            _inkWindow?.Dispose();
            _inkWindow = null;
        }

        SetAnnotating(true);

        // 输入统一挂在独立的输入线程上：HID 触摸与 RAWMOUSE 共用同一个消息循环。
        if (_inkWindow is not null)
        {
            _inkWindow.SetMouseHost(this);
            PublishToolbarHits();
            RegisterRawInput(_inkWindow.Handle);
            Log.Write($"[多鼠标] 初始模式={(_softwareCursors ? "软件光标" : "系统指针")} "
                    + $"设备={RawMouseInput.DeviceCount} 开关={(InkSettings.MultiMouse ? "开" : "关")}");
        }

        if (App.SelfTest)
            RunSelfTest();

        _perfTimer.Tick += OnPerfTick;
        _perfTimer.Start();
    }

    /// <summary>
    /// 画布窗口：有 AOT 原生核心就用它；没有（本机没装 MSVC 链接器、原生核心压根没发布）
    /// 就用宿主内的托管实现 —— 两者是同一份源码，行为一致，画布照常能画。
    /// </summary>
    private static IInkSurface CreateSurface(bool layered) =>
        NativeCanvas.Available ? new NativeSurface(layered) : new InkSurfaceWindow(layered);

    /// <summary>墨迹层：原生核心可用时走 P/Invoke，否则直接在宿主里 new 托管后端。</summary>
    private static IInkLayer CreateLayer(IInkSurface surface)
    {
        int x = surface.X, y = surface.Y, w = surface.Width, h = surface.Height;
        if (NativeCanvas.Available)
            return new NativeLayer(surface.Handle, x, y, w, h);
        return new DCompInkLayer(surface.Handle, x, y, w, h);
    }

    /// <summary>无 DComp 时的 GPU 路径：D2D 渲染到纹理 + ULW 脏区提交。</summary>
    private static IInkLayer CreateLayerUlwGpu(IInkSurface surface)
    {
        int x = surface.X, y = surface.Y, w = surface.Width, h = surface.Height;
        if (NativeCanvas.Available)
            return new NativeLayer(surface.Handle, x, y, w, h, d2dUlw: true);
        return new DCompInkLayer(surface.Handle, x, y, w, h, ulwMode: true);
    }

    /// <summary>当前墨迹层是不是 DComp 后端（原生 P/Invoke 版与宿主托管版都算）。</summary>
    private bool IsDCompLayer => _layer switch
    {
        NativeLayer layer => layer.IsDComp,
        DCompInkLayer layer => !layer.IsUlwGpu,
        _ => false,
    };

    /// <summary>自检：推一条正弦测试笔画，2.5 秒后自动退出（用于验证 DComp 画没画出来）。</summary>
    private void RunSelfTest()
    {
        if (_layer is null)
            return;

        int id = ++_strokeSeq;
        // 带真实时间戳：收锋（按时间窗取弧长）和速度→笔宽都要 ticks 才生效，
        // 没有 ticks 的自检笔画会绕过这两条通路，看不出观感差异。
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long dt = System.Diagnostics.Stopwatch.Frequency / 120;   // 120Hz 采样
        // 粗笔 + 强烈变宽：逐段 DrawLine 的"圆头反复合成"和"平头子线拼楔形"
        // 在这个尺度下才会明显露出来，细笔看不出来。
        float baseW = App.SelfTestThick ? 34f : 9f;
        float wobble = App.SelfTestThick ? 22f : 0f;
        _layer.Begin(id, new InkSample(300, 340, baseW, 26, 111, 235, 255, t0), false);
        for (int i = 1; i <= 120; i++)
        {
            // 先加速后减速，收尾那段减速正好考验收锋窗口
            float speed = 6f + 14f * MathF.Sin(MathF.PI * i / 120f);
            float x = 300 + i * speed;
            float y = 340 + 90f * MathF.Sin(i / 14f);
            float w = baseW + wobble * MathF.Sin(i / 6f);
            _layer.Extend(id, new InkSample(x, y, w, 26, 111, 235, 255, t0 + i * dt));
        }
        _layer.End(id);
        Log.Write("[自检] 已推入测试笔画");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(App.SelfTestHold ? 12 : 2.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Log.Write("[自检] 关闭窗口");
            Close();
        };
        timer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _perfTimer.Stop();
        InputThread.Stop();
        _layer?.Dispose();
        _inkWindow?.Dispose();
        Log.Write("MainWindow 已关闭");
    }

    // ================= 输入：RawInput（触摸 HID + 鼠标 RAWMOUSE） =================

    /// <summary>
    /// WPF 窗口不再收 WM_INPUT：RawInput 全部注册在输入线程的窗口上。
    /// 这里只保留设置变化（指针方案切换）。
    /// </summary>
    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 触摸/笔只走 RawInput：独立输入线程通过 RIDEV_INPUTSINK 收全量 HID 报文。
        // （WM_POINTER / WM_TOUCH 在分层置顶窗上投递不到，已移除。）
        if (msg == InputThread.WakeMessage)
            DrainInput();
        else if (msg == Win32.WM_SETTINGCHANGE)
        {
            // 用户可能在"鼠标指针"设置里换了指针方案，软件光标要跟着换。
            CursorImage.Reload();
            RefreshMouseCursorImages();
        }
        return IntPtr.Zero;
    }

    private readonly List<InputItem> _inputBatch = new();

    /// <summary>触点事件缓冲（复用，避免每条消息分配）。</summary>
    private readonly List<ContactTracker.ContactEvent> _pointerEventsBuffer = new();

    /// <summary>
    /// <summary>
    /// 把一批触点事件喂给既有的落笔/移动/抬笔通路（RawInput 与 RTS 共用）。
    /// </summary>
    private void DispatchPointerEvents(IReadOnlyList<ContactTracker.ContactEvent> events)
    {
        foreach (ContactTracker.ContactEvent e in events)
        {
            var p = new Point(e.X, e.Y);
            // 图形拖动 / 手势 / 线擦都在 PointerDown/Move/Up 内部判定，
            // 和 RawInput 路径共用同一套业务逻辑，这里不分叉。
            switch (e.Kind)
            {
                case ContactTracker.Kind.Down:
                    if (!_strokeOfPointer.ContainsKey(e.StableId))
                        PointerDown(e.StableId, p, e.Pressure01, e.W, e.H);
                    break;
                case ContactTracker.Kind.Move:
                    PointerMove(e.StableId, p, e.Pressure01, e.W, e.H);
                    break;
                case ContactTracker.Kind.Up:
                    PointerUp(e.StableId);
                    break;
            }
        }
    }

    /// <summary>
    /// 输入线程一次性投递过来的积压：按到达顺序逐项还原成触摸帧 / 鼠标报文。
    /// 触摸帧仍走原来的「一帧一条 WM_INPUT」处理，鼠标报文直接交给原生路由。
    /// </summary>
    private void DrainInput()
    {
        if (!InputThread.Drain(_inputBatch))
            return;

        try
        {
            // 只记本批第一个触摸项：它才是"输入线程 → UI 线程"这一跳的真实等待；
            // 同一批后面的项要等前面的处理完，记进去会把排队时间算成本跳延迟。
            bool hopRecorded = false;
            foreach (InputItem item in _inputBatch)
            {
                if (item.IsMouse)
                {
                    if (_inkWindow is not null)
                        _inkWindow.HandleMouse(item.Mouse);
                    else
                        OnRawMouse(item.Mouse);
                }
                else
                {
                    if (!hopRecorded)
                    {
                        hopRecorded = true;
                        NoteUiHop(Stopwatch.GetTimestamp() - item.Ticks);
                    }
                    OnHidFrames(item.Frames!, item.Ticks);
                }
            }
        }
        finally
        {
            _inputBatch.Clear();
        }
    }

    private void NoteUiHop(long ticks)
    {
        if (ticks <= 0 || ticks > Stopwatch.Frequency)
            return;
        _uiHop[_uiHopIndex] = ticks;
        _uiHopIndex = (_uiHopIndex + 1) % _uiHop.Length;
        if (_uiHopCount < _uiHop.Length)
            _uiHopCount++;
        _uiHopSamples++;
        if (_uiHopCount < 64 || _uiHopSamples % 120 != 0)
            return;

        long[] a = new long[_uiHopCount];
        Array.Copy(_uiHop, a, _uiHopCount);
        Array.Sort(a);
        double ToMs(long t) => t * 1000.0 / Stopwatch.Frequency;
        Log.Write($"[输入延迟] 输入线程→UI线程 样本={a.Length} P50={ToMs(a[a.Length / 2]):0.0}ms "
                + $"P95={ToMs(a[Math.Min(a.Length - 1, (int)(a.Length * 0.95))]):0.0}ms 最大={ToMs(a[^1]):0.0}ms");
        // 缓存给调试浮层用；日志窗口照旧重置，浮层用的是"最近一次窗口"的结果。
        _uiHopP50Ticks = a[a.Length / 2];
        _uiHopP95Ticks = a[Math.Min(a.Length - 1, (int)(a.Length * 0.95))];
        _uiHopCount = 0;
        _uiHopIndex = 0;
    }

    /// <summary>屏幕坐标是否落在工具栏上。只在落笔时调用一次，不在每个移动事件上做视觉树命中。</summary>
    private bool IsToolbarHit(Point screenPx)
    {
        if (ToolbarBorder is null)
            return false;
        Point local = PointFromScreen(screenPx);
        return InputHitTest(local) is DependencyObject hit && ToolbarBorder.IsAncestorOf(hit);
    }

    private const uint GA_ROOT = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT32 { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT32 pt);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint colorKey, out byte alpha, out uint flags);

    private int _coverLog;

    /// <summary>
    /// 这个窗口在命中测试里是否"穿过去"：置顶全屏的悬浮层、录制/投屏叠加层、OSD 提示条常这么写。
    /// <para>判定依据：<c>WS_EX_TRANSPARENT</c>（显式声明鼠标穿透），或者分层窗整窗 alpha=0
    /// （命中测试按 alpha 走，等于整块点穿）。它挡不住输入，所以不能算遮挡。</para>
    /// </summary>
    private static bool IsClickThrough(IntPtr h)
    {
        int ex = GetWindowLong(h, GWL_EXSTYLE);
        if ((ex & WS_EX_TRANSPARENT) != 0)
            return true;
        if ((ex & WS_EX_LAYERED) != 0
            && GetLayeredWindowAttributes(h, out _, out byte alpha, out uint flags)
            && (flags & LWA_ALPHA) != 0 && alpha == 0)
            return true;
        return false;
    }

    /// <summary>
    /// RawInput 是 RIDEV_INPUTSINK 的全局低级输入：不管焦点、不管命中测试，任何时刻都会送到我们这。
    /// 所以落笔时必须自己判断"这一点上是不是压着别的窗口"（设置窗、下拉弹层、任务管理器、悬浮球…），
    /// 是就整笔作废 —— 否则会隔着别人的窗口在画布上偷偷落墨。
    ///
    /// <para>口径直接对齐系统给 pointer/鼠标派发消息时的命中测试：用 <see cref="WindowFromPoint"/>
    /// 问"这一点会交给谁"。分层窗按像素 alpha、显式穿透窗按穿透处理，和真实输入完全一致 ——
    /// 不会因为一个置顶全屏但可穿透的悬浮层就把整屏判成遮挡。</para>
    ///
    /// <para>命中自己（主窗 / 墨迹层）= 画布；命中别的窗口（含本进程的弹层 Popup）= 被挡。</para>
    /// </summary>
    private bool IsCoveredByOtherWindow(Point screenPx)
    {
        IntPtr hit = WindowFromPoint(new POINT32 { X = (int)screenPx.X, Y = (int)screenPx.Y });
        if (hit == IntPtr.Zero)
            return false;

        IntPtr root = GetAncestor(hit, GA_ROOT);
        IntPtr self = GetAncestor(_hwnd, GA_ROOT);
        IntPtr ink = _inkWindow is null ? IntPtr.Zero : GetAncestor(_inkWindow.Handle, GA_ROOT);
        if (root == self || root == ink)
            return false;                           // 这一点按 pointer 的命中就是画布自己

        // WindowFromPoint 对"非分层 + WS_EX_TRANSPARENT"窗口各版本口径不完全一致，这里再兜一层。
        if (IsClickThrough(root))
            return false;

        if (_coverLog < 5)
        {
            _coverLog++;
            Log.Write($"[输入] 落笔点命中上层窗口 hwnd=0x{root.ToInt64():X}，本笔作废");
        }
        return true;
    }

    /// <summary>
    /// 落点是否压在本进程自己的弹层上：笔菜单（Popup）、几何菜单（ContextMenu）、打开的下拉框弹层。
    /// <para>主判定已经是 <see cref="WindowFromPoint"/>（Popup 是独立 HWND，系统会把它当命中目标）；
    /// 这里再按控件自身的屏幕矩形补一次，避免某些分层/透明组合下系统把命中还给我们主窗。</para>
    /// </summary>
    private bool IsOwnOverlayHit(Point screenPx)
    {
        if (PenMenu is { IsOpen: true } && ElementHit(PenMenu.Child as FrameworkElement, screenPx))
            return true;
        if (_shapeMenu is { IsOpen: true } && ElementHit(_shapeMenu, screenPx))
            return true;
        if (ComboDropDownHit(CmbEraserMode, screenPx) || ComboDropDownHit(CmbTwoFinger, screenPx)
            || ComboDropDownHit(_openCombo, screenPx))
            return true;
        return false;
    }

    private static bool ComboDropDownHit(ComboBox? combo, Point screenPx)
    {
        if (combo is not { IsDropDownOpen: true })
            return false;
        Popup? popup = combo.Template?.FindName("PART_Popup", combo) as Popup;
        return popup is not null && ElementHit(popup.Child as FrameworkElement, screenPx);
    }

    private static bool ElementHit(FrameworkElement? el, Point screenPx)
    {
        if (el is null || !el.IsVisible || el.ActualWidth <= 0 || el.ActualHeight <= 0)
            return false;
        try
        {
            Point tl = el.PointToScreen(new Point(0, 0));
            return screenPx.X >= tl.X && screenPx.X < tl.X + el.ActualWidth
                && screenPx.Y >= tl.Y && screenPx.Y < tl.Y + el.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;   // 还没挂到 PresentationSource 上
        }
    }

    /// <summary>落笔在工具栏内则整笔抑制到抬笔；返回 true 表示本次事件不落笔。</summary>
    private bool Blocked(int id, Point screenPx, bool down, bool up)
    {
        if (down)
        {
            // 窗口化诊断模式下桌面本来就露在外面，遮挡判定必然命中桌面，这里临时放行。
            if (IsToolbarHit(screenPx) || IsOwnOverlayHit(screenPx)
                || (!_diagSmallWindow && IsCoveredByOtherWindow(screenPx)))
                _toolbarSuppressed.Add(id);
            else
                _toolbarSuppressed.Remove(id);
        }
        if (!_toolbarSuppressed.Contains(id))
            return false;
        if (up)
            _toolbarSuppressed.Remove(id);
        return true;
    }

    /// <summary>
    /// 抬手确认窗口内冻结预测尾巴：否则它会按 age 缩回，等到 CmdEnd 才重新 Finish，
    /// 表现就是快速笔画末尾先消失一下再闪现。
    /// </summary>
    private void SyncPredictionHold()
    {
        if (_tracker is null || _layer is null)
            return;

        foreach (KeyValuePair<int, int> kv in _strokeOfPointer)
        {
            int pointer = kv.Key, stroke = kv.Value;
            if (pointer <= 0 || stroke <= 0)
                continue;

            if (_tracker.IsPendingLift(pointer))
            {
                if (_predictionHeld.Add(stroke))
                    _layer.HoldPrediction(stroke);
            }
            else if (_predictionHeld.Remove(stroke))
            {
                _layer.ReleasePrediction(stroke);
            }
        }

        _predictionHeld.RemoveWhere(s => !_strokeOfPointer.ContainsValue(s));
    }

    /// <summary>鼠标 RAWMOUSE：每只物理鼠标独立 pointerId / 虚拟光标 / 按键状态。</summary>
    private void OnRawMouse(RawMouseInput.Event mouse)
    {
        // 触摸提升副本：HID 接触已经画了同一路输入（探针模式没有画布路由，只能在这里挡）。
        if (mouse.Promoted)
            return;

        int id = mouse.PointerId;
        _mousePointers.Add(id);
        var screen = new Point(mouse.X, mouse.Y);
        UpdateHoverCursor(screen);
        UpdateMouseCursor(id, screen);

        if (InputTrace.Enabled)
            InputTrace.Write($"MOUSE dev={id} x={mouse.X} y={mouse.Y} left={mouse.LeftDown} "
                           + $"move={mouse.Move} down={mouse.Down} up={mouse.Up}");

        if (_shapeMenu is { IsOpen: true })
            return;

        bool wasDown = _mouseDown.Contains(id);
        bool down = mouse.Down || (mouse.LeftDown && !wasDown);
        bool up = mouse.Up || (!mouse.LeftDown && wasDown);

        // 双指手势期间鼠标不落墨；触摸提升副本已在 RawMouseInput 源头丢弃。
        if (_gestureActive)
            return;

        Point local = PointFromScreen(screen);
        if (local.X < 0 || local.Y < 0 || local.X > ActualWidth || local.Y > ActualHeight)
            return;

        if (down && !wasDown)
        {
            _mouseDown.Add(id);
            if (!Blocked(id, screen, down: true, up: false))
                PointerDown(id, screen, 1f);
            StartRawMouseWatch();
            return;
        }

        if (Blocked(id, screen, down: false, up: up))
        {
            if (up)
                _mouseDown.Remove(id);
            StopRawMouseWatch();
            return;
        }

        if (up)
        {
            _mouseDown.Remove(id);
            PointerUp(id);
            StopRawMouseWatch();
        }
        else if (mouse.Move && wasDown)
        {
            PointerMove(id, screen, 1f);
        }
    }

    /// <summary>软件光标：每只物理鼠标一个系统箭头位图，位置按热点对齐。</summary>
    private void UpdateMouseCursor(int id, Point screen)
    {
        if (!_softwareCursors)
            return;   // 单鼠标/关闭多鼠标：显示真实系统指针，不画软件箭头

        FrameworkElement? cursor = _mouseCursors.GetValueOrDefault(id);
        if (cursor is null)
        {
            cursor = CreateCursorView();
            _mouseCursors[id] = cursor;
            CursorLayer.Children.Add(cursor);
        }

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        Point local = PointFromScreen(screen);
        Canvas.SetLeft(cursor, local.X - CursorImage.Arrow.HotspotX / scale);
        Canvas.SetTop(cursor, local.Y - CursorImage.Arrow.HotspotY / scale);
    }

    /// <summary>
    /// 同时移动窗口：两只鼠标都在这个时间窗内有过真实移动/按键，才算"同时在用"。
    /// 一条轨迹的报点间隔通常 1~20ms，1.5s 足够覆盖两只手交替落笔的节奏，
    /// 又不会把"先用一只、十秒后换另一只"误判成多鼠标。
    /// </summary>
    private const double MultiMouseConcurrentSeconds = 1.5;

    /// <summary>
    /// 多鼠标模式的判定：
    /// ① 开关打开；② 在批注模式内；③ 至少两只鼠标在
    /// <see cref="MultiMouseConcurrentSeconds"/> 内都动过（确认过就在本次批注里保持，避免写到一半掉回单鼠标）。
    /// <para>退出批注 → 立刻回到系统指针，并清掉"已确认"标记；
    /// 点回批注仍是单鼠标，要重新出现"两只同时动"才会再进多鼠标模式。</para>
    /// </summary>
    private void UpdateMouseMode()
    {
        if (!_vm.Annotating || !InkSettings.MultiMouse)
            _multiMouseLatched = false;
        else if (RawMouseInput.ConcurrentActiveCount(MultiMouseConcurrentSeconds) >= 2)
            _multiMouseLatched = true;

        bool want = InkSettings.MultiMouse && _multiMouseLatched && _vm.Annotating;
        if (want == _softwareCursors)
            return;

        _softwareCursors = want;
        // 两种模式的坐标基准不同（真实系统指针 vs 裸计数累计），切换时把手上的鼠标笔画作废，避免跳笔。
        CancelMouseStrokes();

        if (want)
        {
            RawMouseInput.UseSystemPointerPosition = false;
            RawMouseInput.ReseedPositionsFromSystem();
            Log.Write($"[多鼠标] 软件光标模式（设备 {RawMouseInput.DeviceCount} 只，"
                    + $"同时活动 {RawMouseInput.ConcurrentActiveCount(MultiMouseConcurrentSeconds)} 只）");
            if (_vm.Annotating)
                PinSystemCursor();
            foreach ((int id, int px, int py) in RawMouseInput.SnapshotPositions())
                UpdateMouseCursor(id, new Point(px, py));
        }
        else
        {
            RawMouseInput.UseSystemPointerPosition = true;
            ClearMouseCursors();
            UnpinSystemCursor();   // 真实指针重新可见
            Log.Write($"[多鼠标] 系统指针模式（开关={(InkSettings.MultiMouse ? "开" : "关")}，"
                    + $"批注={_vm.Annotating} 锁存={_multiMouseLatched} "
                    + $"设备 {RawMouseInput.DeviceCount} 只）");
        }

        UpdateStatus();
    }

    /// <summary>模式切换时取消所有鼠标正在写的笔画和几何预览。</summary>
    private void CancelMouseStrokes()
    {
        foreach (int id in _mousePointers)
        {
            if (_strokeOfPointer.Remove(id, out int stroke) && stroke > 0)
                _layer?.Cancel(stroke);
            if (_shapeAnchors.Remove(id))
            {
                _layer?.ShapePreviewCancel(id);
                _shapePreviewIds.Remove(id);
            }
            _lastPointOf.Remove(id);
        }
        _mouseDown.Clear();
        RawMouseInput.ResetButtons();
        StopRawMouseWatch();
    }

    /// <summary>收掉所有软件光标（切回系统指针时用）。</summary>
    private void ClearMouseCursors()
    {
        foreach (FrameworkElement cursor in _mouseCursors.Values)
            CursorLayer.Children.Remove(cursor);
        _mouseCursors.Clear();
    }

    /// <summary>系统箭头位图（WPF 侧缓存）。<see cref="CursorImage"/> 只给 BGRA 缓冲区，转位图这一步留在窗口里。</summary>
    private BitmapSource? _cursorBitmap;

    /// <summary>把当前箭头位图的 BGRA 缓冲转成 WPF 位图；取不到返回 null。指针方案变了要重转。</summary>
    private BitmapSource? ReloadCursorBitmap()
    {
        CursorImage icon = CursorImage.Arrow;
        _cursorBitmap = icon.Pixels is { Length: > 0 } pixels
                        && icon.PixelWidth > 0 && icon.PixelHeight > 0
            ? BitmapSource.Create(icon.PixelWidth, icon.PixelHeight, 96, 96,
                PixelFormats.Bgra32, null, pixels, icon.PixelWidth * 4)
            : null;
        return _cursorBitmap;
    }

    /// <summary>指针方案变了：把已经建好的软件光标全部换成新位图。</summary>
    private void RefreshMouseCursorImages()
    {
        BitmapSource? bmp = ReloadCursorBitmap();
        if (bmp is null)
            return;
        CursorImage icon = CursorImage.Arrow;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        foreach (FrameworkElement cursor in _mouseCursors.Values)
        {
            if (cursor is not Image image)
                continue;
            image.Source = bmp;
            image.Width = icon.PixelWidth / scale;
            image.Height = icon.PixelHeight / scale;
        }
    }

    /// <summary>系统箭头位图；万一取不到才退回手画箭头。</summary>
    private FrameworkElement CreateCursorView()
    {
        CursorImage icon = CursorImage.Arrow;
        BitmapSource? bmp = _cursorBitmap ?? ReloadCursorBitmap();
        if (bmp is not null)
        {
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            return new Image
            {
                Source = bmp,
                Width = icon.PixelWidth / scale,
                Height = icon.PixelHeight / scale,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
            };
        }

        return new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L0,18 L4.5,13.5 L7.5,20 L10,19 L7,12.5 L13,12.5 Z"),
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 1,
            IsHitTestVisible = false,
        };
    }

    /// <summary>屏幕坐标是否落在这个窗口里（全屏批注时约等于整个屏幕）。</summary>
    private bool ScreenContains(Point screen)
    {
        try
        {
            Point tl = PointToScreen(new Point(0, 0));
            Point br = PointToScreen(new Point(ActualWidth, ActualHeight));
            return screen.X >= tl.X && screen.Y >= tl.Y && screen.X <= br.X && screen.Y <= br.Y;
        }
        catch (InvalidOperationException)
        {
            return true;   // 还没挂上 PresentationSource：按窗口内处理，别乱切指针
        }
    }

    /// <summary>指针是不是在需要系统指针的界面元素上：工具栏条、下拉弹层、几何菜单。</summary>
    private bool OverChrome(Point screen)
    {
        if (_openCombo?.IsDropDownOpen == true
            || CmbEraserMode?.IsDropDownOpen == true || CmbTwoFinger?.IsDropDownOpen == true
            || _shapeMenu is { IsOpen: true } || PenMenu is { IsOpen: true })
            return true;
        return _toolbarScreenRect.Width > 0 && _toolbarScreenRect.Contains(screen);
    }

    /// <summary>
    /// 多鼠标软件光标模式下，每收到一次鼠标位置就判一次是否该把系统指针交还 WPF：
    /// 指针进入工具栏/下拉/弹层时交还（不补点击，真实点击本来就归 WPF），离开后收回。
    /// <para>单鼠标一律使用系统指针、不画软件光标，所以这里直接返回，每个事件零额外开销。</para>
    /// </summary>
    private void UpdateHoverCursor(Point screen)
    {
        // 单鼠标：系统指针就是唯一指针，全程可见，这里直接返回——不做事也就没有额外开销。
        if (_settingsOpen || !_softwareCursors)
            return;

        if (ScreenContains(screen) && OverChrome(screen))
        {
            if (!_systemCursor)
                EnterSystemCursor((int)screen.X, (int)screen.Y, injectClick: false);
            return;
        }

        if (_systemCursor)
            ExitSystemCursor();
    }

    // ---- IMouseHost：原生鼠标路由的回调（输入不经过 WPF 事件） ----

    void IMouseHost.MouseDown(int pointerId, float x, float y) =>
        PointerDown(pointerId, new Point(x, y), 1f);

    void IMouseHost.MouseMove(int pointerId, float x, float y) =>
        PointerMove(pointerId, new Point(x, y), 1f);

    void IMouseHost.MouseUp(int pointerId) => PointerUp(pointerId);

    public void MouseCursor(int pointerId, float x, float y, bool down, bool visible)
    {
        _mousePointers.Add(pointerId);
        UpdateHoverCursor(new Point(x, y));
        UpdateMouseMode();   // 第二只鼠标首次上报会在这一帧切到软件光标模式
        if (_softwareCursors && visible)
            UpdateMouseCursor(pointerId, new Point(x, y));
    }

    /// <summary>这个 pointerId 是不是鼠标（多鼠标各占一个 id，不能拿"0"当唯一鼠标）。</summary>
    private bool IsMousePointer(int pointerId) => _mousePointers.Contains(pointerId);

    bool IMouseHost.Annotating => _vm.Annotating;

    bool IMouseHost.SystemCursorActive => _systemCursor || _settingsOpen;

    /// <summary>单鼠标/关闭多鼠标支持：鼠标就是真实系统指针，工具栏点击交给 WPF。</summary>
    bool IMouseHost.SystemPointerMode => !_softwareCursors;

    /// <summary>菜单/弹层/设置对话框开着：鼠标事件是在操作 UI，不能落笔。</summary>
    bool IMouseHost.MouseInputSuppressed =>
        _shapeMenu is { IsOpen: true } || PenMenu is { IsOpen: true }
        || _openCombo?.IsDropDownOpen == true
        || CmbEraserMode?.IsDropDownOpen == true || CmbTwoFinger?.IsDropDownOpen == true
        || _settingsOpen;

    /// <summary>
    /// 普通按钮直接执行点击；滑块/下拉框把系统光标交还给 WPF，拖动与弹层选择走系统鼠标原生逻辑。
    /// 返回值 = 是否接管了系统光标。
    /// </summary>
    bool IMouseHost.ToolbarDown(int itemId, int x, int y)
    {
        FrameworkElement? el = _toolbarItems.GetValueOrDefault(itemId);
        Log.Write($"[工具栏] 按下 id={itemId} → {el?.GetType().Name ?? "无"}");
        if (el is ComboBox combo)
        {
            _openCombo = combo;
            EnterSystemCursor(x, y);
            return true;
        }
        if (el is Slider)
        {
            EnterSystemCursor(x, y);
            return true;
        }
        if (el is Button shapeButton && ReferenceEquals(shapeButton, ShapeButton))
        {
            // 几何按钮要弹 ContextMenu。直接在按下时 raise Click 会让菜单刚开就被这一轮的
            // 物理抬起当成"点外面"关掉（闪一下就没）；所以交还系统光标，补真实按下，
            // 让菜单在物理抬起完成的 Click 里打开，之后用真光标选菜单项。
            EnterSystemCursor(x, y);
            return true;
        }
        if (el is ButtonBase penButton && ReferenceEquals(penButton, ToolPen)
            && _vm.Tool == InkToolKind.Pen && _vm.ShapeTool == ShapeToolKind.None)
        {
            // 已经在笔模式：这一下是"打开笔菜单"，同样必须等物理抬起后的 Click 再弹，
            // 否则 Popup 会把这次抬起当成点在外面、弹出来立刻关掉。
            EnterSystemCursor(x, y);
            return true;
        }
        if (el is ButtonBase button)
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return false;
    }

    /// <summary>
    /// 把系统光标临时还给 WPF：松开裁剪、移到按下位置、显示系统指针，再补一次真实左键按下。
    /// 物理按下已经被原生路由消费掉了，不补这一下 WPF 的滑块/下拉框收不到点击。
    /// 之后的移动和抬起都是系统真实鼠标消息，WPF 按原生逻辑处理。
    /// </summary>
    private void EnterSystemCursor(int x, int y, bool injectClick = true)
    {
        // 已经是"交还"状态就只把指针重新露出来（防止上一次异常收尾后卡在隐藏状态）。
        if (_systemCursor)
        {
            ShowSystemCursor();
            return;
        }
        _systemCursor = true;
        ReleaseClip();
        ShowSystemCursor();
        SetCursorPos(x, y);
        Cursor = Cursors.Arrow;
        if (InputSurface is not null)
            InputSurface.Cursor = Cursors.Arrow;
        if (CursorLayer is not null)
            CursorLayer.Visibility = Visibility.Collapsed;
        Log.Write($"[系统光标] 交还 WPF at=({x},{y}){(injectClick ? "" : "（悬停）")}");
        // 悬停交还只是让指针露出来；补按下会把 WPF 还没处理的那一下变成双击。
        if (injectClick)
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, new UIntPtr(RawMouseInput.InjectedMarker));
    }

    /// <summary>收回系统光标：重新钉住并隐藏，恢复软件光标。</summary>
    private void ExitSystemCursor()
    {
        if (!_systemCursor)
            return;
        _systemCursor = false;
        _openCombo = null;
        Log.Write("[系统光标] 收回");
        if (_vm.Annotating)
            PinSystemCursor();
        else
            UnpinSystemCursor();

        // 软件光标之前停在交还前的位置；用设备当前真实位置立刻摆回去，下一次移动才不会闪一下。
        foreach (int id in _mousePointers)
        {
            if (RawMouseInput.TryGetPosition(id, out int px, out int py))
                UpdateMouseCursor(id, new Point(px, py));
        }
    }

    /// <summary>
    /// 抬手后判断这一轮交互是不是结束了：没有弹层/菜单挂着、物理键也松开了，就收回系统光标。
    /// 只在 MouseUp 后跑一次，不用定时器。
    /// </summary>
    private void ExitSystemCursorIfIdle()
    {
        if (!_systemCursor)
            return;
        if (_openCombo?.IsDropDownOpen == true)
            return;
        if (_shapeMenu is { IsOpen: true })
            return;
        if (PenMenu is { IsOpen: true })
            return;
        if (RawMouseInput.IsLeftButtonDown)
            return;
        ExitSystemCursor();
    }

    /// <summary>下拉弹层关闭（选中项/点外面/Esc）就收回光标。</summary>
    private void HookCombo(ComboBox combo)
    {
        if (!_hookedCombos.Add(combo))
            return;
        combo.DropDownClosed += (_, _) =>
        {
            if (_openCombo != combo)
                return;
            _openCombo = null;
            if (_systemCursor)
                ExitSystemCursor();
        };
    }

    /// <summary>
    /// 把工具栏控件发布成屏幕矩形给原生路由。WPF 只负责“有哪些项、在哪”，
    /// 命中和点击归属都在画布窗口，不再用 InputHitTest / 系统光标。
    /// </summary>
    private void PublishToolbarHits()
    {
        if (ToolbarBorder is null)
            return;

        // ActualWidth/Height 是 DIP，DPI≠100% 时不能直接加到屏幕坐标上，两个角各自换算。
        // 指针可见性只依赖这个矩形，所以放在"有没有原生墨迹窗"的判断之前；
        // LayoutUpdated 可能早于窗口句柄，那时 PointToScreen 会抛，等下一次布局更新再取。
        try
        {
            _toolbarScreenRect = new Rect(
                ToolbarBorder.PointToScreen(new Point(0, 0)),
                ToolbarBorder.PointToScreen(new Point(ToolbarBorder.ActualWidth, ToolbarBorder.ActualHeight)));
        }
        catch (InvalidOperationException)
        {
        }

        if (_inkWindow is null)
            return;   // 纯托管回退：工具栏点击本来就归 WPF，命中表不用发布

        var hits = new List<ToolbarHit>();
        Point bp = ToolbarBorder.PointToScreen(new Point(0, 0));
        hits.Add(new ToolbarHit(0,
            (int)Math.Floor(bp.X), (int)Math.Floor(bp.Y),
            (int)Math.Ceiling(bp.X + ToolbarBorder.ActualWidth),
            (int)Math.Ceiling(bp.Y + ToolbarBorder.ActualHeight)));

        _toolbarItems.Clear();
        int id = 1;
        CollectToolbarItems(ToolbarBorder, hits, ref id);

        _inkWindow.SetToolbarHits(hits);
        _hitsLogged = true;
    }

    /// <summary>
    /// 只发布最外层的可交互控件：碰到 ComboBox / Slider / Button 就收下并停止下钻，
    /// 否则 ComboBox 模板里的 ToggleButton、Slider 里的 RepeatButton 会盖在控件上抢命中。
    /// </summary>
    private void CollectToolbarItems(DependencyObject root, List<ToolbarHit> hits, ref int id)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ComboBox or Slider or ButtonBase)
            {
                var fe = (FrameworkElement)child;
                if (fe.IsVisible && fe.ActualWidth >= 1 && fe.ActualHeight >= 1)
                {
                    if (fe is ComboBox combo)
                        HookCombo(combo);
                    Point p = fe.PointToScreen(new Point(0, 0));
                    var hit = new ToolbarHit(id,
                        (int)Math.Floor(p.X), (int)Math.Floor(p.Y),
                        (int)Math.Ceiling(p.X + fe.ActualWidth),
                        (int)Math.Ceiling(p.Y + fe.ActualHeight));
                    hits.Add(hit);
                    _toolbarItems[id] = fe;
                    if (!_hitsLogged)
                        Log.Write($"[工具栏] hit id={id} {fe.GetType().Name} "
                                + $"rect=({hit.Left},{hit.Top},{hit.Right},{hit.Bottom})");
                    id++;
                }
                continue;
            }
            CollectToolbarItems(child, hits, ref id);
        }
    }

    private void PinSystemCursor()
    {
        if (_systemCursor)
            return;   // 交还给 WPF 期间不能把指针藏起来
        if (!_softwareCursors)
        {
            // 单鼠标/关闭多鼠标支持：系统指针就是唯一指针，始终可见，不裁剪也不画软件光标。
            UnpinSystemCursor();
            return;
        }
        // 每次钉住都顺手确认一次全局隐藏，防止别的地方把指针又露出来。
        HideSystemCursor();
        if (_cursorPinned)
            return;
        int cx = GetSystemMetrics(0) / 2;
        int cy = GetSystemMetrics(1) / 2;
        SetCursorPos(cx, cy);
        var r = new RECT(cx, cy, cx + 1, cy + 1);
        _cursorPinned = ClipCursor(ref r);
        Log.Write($"[CursorPin] Center=({cx},{cy}) ClipCursor={_cursorPinned} err={Marshal.GetLastWin32Error()}");
        Cursor = Cursors.None;
        if (InputSurface is not null)
            InputSurface.Cursor = Cursors.None;
        if (CursorLayer is not null)
            CursorLayer.Visibility = Visibility.Visible;
    }

    /// <summary>两个窗口都是 topmost，靠 SetWindowPos 明确把 WPF 这层压到墨迹层上面。</summary>
    private void RaiseWpfAboveInk()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SetWindowPos(hwnd, new IntPtr(HWND_TOPMOST), 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
        }
    }

    private void HideSystemCursor()
    {
        if (_cursorHidden)
            return;
        _cursorHidden = true;
        // 显示计数是全局有符号计数，可能被别处改过；一直减到 <= -1 才算真隐藏。
        for (int i = 0; i < 10 && ShowCursor(false) >= 0; i++)
        {
        }
    }

    private void ShowSystemCursor()
    {
        if (!_cursorHidden)
            return;
        _cursorHidden = false;
        // 反过来一直加回 >= 0；否则交还系统光标时指针仍是隐形的。
        for (int i = 0; i < 10 && ShowCursor(true) < 0; i++)
        {
        }
    }

    private void ReleaseClip()
    {
        if (!_cursorPinned)
            return;
        ClipCursor(IntPtr.Zero);
        _cursorPinned = false;
    }

    private void UnpinSystemCursor()
    {
        ReleaseClip();
        ShowSystemCursor();
        Cursor = Cursors.Arrow;
        if (InputSurface is not null)
            InputSurface.Cursor = Cursors.Arrow;
        if (CursorLayer is not null)
            CursorLayer.Visibility = Visibility.Collapsed;
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_vm.Annotating)
            PinSystemCursor();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_systemCursor)
            ExitSystemCursor();
        UnpinSystemCursor();
    }

    protected override void OnClosed(EventArgs e)
    {
        UnpinSystemCursor();
        base.OnClosed(e);
    }

    private void StartRawMouseWatch()
    {
        if (_rawMouseWatch is null)
        {
            _rawMouseWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _rawMouseWatch.Tick += (_, _) =>
            {
                if (_mouseDown.Count == 0 || RawMouseInput.IsLeftButtonDown)
                    return;
                foreach (int id in _mouseDown.ToArray())
                {
                    if (_toolbarSuppressed.Remove(id))
                        continue;
                    PointerUp(id);
                }
                _mouseDown.Clear();
                StopRawMouseWatch();
            };
        }
        _rawMouseWatch.Start();
    }

    private void StopRawMouseWatch()
    {
        if (_mouseDown.Count == 0)
            _rawMouseWatch?.Stop();
    }

    /// <summary>
    /// 抬手确认定时器：真实抬手后设备不再发 WM_INPUT，没有新帧就没有 <see cref="ContactTracker.Sync"/>，
    /// 抬手只能靠这里补齐（见 <see cref="ContactTracker.FlushPendingLifts"/>）。
    /// </summary>
    private void StartLiftWatch()
    {
        if (_liftWatch is not null)
            return;
        _liftWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        _liftWatch.Tick += (_, _) =>
        {
            if (_tracker is null || !_vm.Annotating)
                return;
            if (_tracker.FlushPendingLifts(_events))
            {
                Log.Write($"[抬手确认] {_events.Count} 个触点结束（确认窗口内无后续报文）");
                FeedEvents();
                SyncPredictionHold();
            }
        };
        _liftWatch.Start();
    }

    /// <summary>
    /// 触摸的一批子帧（输入线程解析好的一条 WM_INPUT）。
    /// 一条 WM_INPUT 里可能带**多份子报文**（等于多份历史采样），逐份按"一帧"回放，
    /// 绝不合并取最后一条（Android 端踩过这个坑）。
    /// </summary>
    /// <param name="frames">这一条 WM_INPUT 解出的全部子帧。</param>
    /// <param name="batchNow">输入线程收到它的 QPC 时刻。</param>
    private void OnHidFrames(IReadOnlyList<RawHidTouch.RawFrame> frames, long batchNow)
    {
        if (frames.Count == 0)
            return;

        if (InputTrace.Enabled)
        {
            double dt = _lastTraceTicks == 0 ? 0 : (batchNow - _lastTraceTicks) * 1000.0 / Stopwatch.Frequency;
            _lastTraceTicks = batchNow;
            InputTrace.Messages++;
            InputTrace.Write($"M seq={_traceSeq++} dt={dt:0.00}ms annot={(_vm.Annotating ? 1 : 0)} "
                           + $"frames={frames.Count}");
        }

        _rawWmInputCount++;
        if (!_vm.Annotating)
            return;

        _probeFrames++;
        _probeSubReports += frames.Count;

        var ins = new List<ContactTracker.TrackIn>();

        // 一批 WM_INPUT 里可能挤着多个子帧（等于多份历史采样）。它们的真实采样时刻是均匀分布的，
        // 只是"到得晚"。按子帧数把本批的消息间隔均摊回去，让模型看到的时间轴保持真实
        // —— 否则同一批所有子帧共用"处理时刻"，dt≈0 的点会被模型直接跳过（退化成未平滑点）。
        long span = _lastRawBatchTicks == 0 ? 0 : batchNow - _lastRawBatchTicks;
        _lastRawBatchTicks = batchNow;
        if (span < 0 || span > Stopwatch.Frequency / 4)
            span = 0;                                  // 停很久/时钟异常：不猜，交给模型自己判断
        int subCount = frames.Count;

        for (int f = 0; f < frames.Count; f++)
        {
            RawHidTouch.RawFrame frame = frames[f];
            _curDevice = frame.Device;
            _probeContacts += frame.Contacts.Count;
            ins.Clear();
            foreach (RawHidTouch.RawContact c in frame.Contacts)
                ins.Add(ToTrackIn(c));

            // 前几帧把「原始量纲 → 换算像素」打出来：一眼能看出量程适配对不对（量程错会全部挤在左上角）
            if (_probeFrames <= 6)
            {
                for (int i = 0; i < frame.Contacts.Count && i < ins.Count; i++)
                {
                    RawHidTouch.RawContact c = frame.Contacts[i];
                    ContactTracker.TrackIn t = ins[i];
                    Log.Write($"[RawInput明细] 设备={_curDevice} 子帧{frame.SubIndex}/{frame.SubCount} 槽={c.Link} CID={c.ContactId} "
                            + $"按下={c.Down} 原始({c.XLogical}/{c.XLogMax}, {c.YLogical}/{c.YLogMax}) "
                            + $"→ px=({t.X:0.#},{t.Y:0.#}) 尺寸={t.W:0.#}x{t.H:0.#} 压感={t.Pressure01:0.###}");
                }
            }

            if (InputTrace.Enabled)
            {
                InputTrace.Frames++;
                InputTrace.Contacts += frame.Contacts.Count;
                InputTrace.Write($"F sub={frame.SubIndex}/{frame.SubCount} zero={(frame.CountZero ? 1 : 0)} "
                               + $"n={frame.Contacts.Count} dev={_curDevice}");
                for (int i = 0; i < frame.Contacts.Count && i < ins.Count; i++)
                {
                    RawHidTouch.RawContact c = frame.Contacts[i];
                    ContactTracker.TrackIn t = ins[i];
                    InputTrace.Write($"C link={c.Link} cid={(c.HasCid ? c.ContactId.ToString() : "-")} "
                                   + $"down={(c.Down ? 1 : 0)} raw=({c.XLogical}/{c.XLogMax},{c.YLogical}/{c.YLogMax}) "
                                   + $"wh=({c.WLogical}/{c.HLogical}) p={c.Pressure01?.ToString("0.###") ?? "-"} "
                                   + $"-> px=({t.X:0.0},{t.Y:0.0}) size=({t.W:0.0}x{t.H:0.0})");
                }
            }

            // 有厂商时间戳就按硬件采样时间排；没有才退回"按子帧数均摊消息间隔"。
            if (frame.ScanTime is uint scan)
            {
                if (!_hasScanTime)
                {
                    _hasScanTime = true;
                    _lastScanTime = scan;
                    _lastScanQpc = batchNow;
                }
                ushort scanDelta = (ushort)(scan - _lastScanTime);
                if (scanDelta <= 5000)
                {
                    _pendingSampleTicks = _lastScanQpc + (long)(scanDelta * _ticksPerScanUnit);
                    _lastScanTime = scan;
                    _lastScanQpc = _pendingSampleTicks;
                }
                else
                {
                    // 计数器跳变（设备重启/长时间空闲）：不猜，回到消息到达时间。
                    _lastScanTime = scan;
                    _lastScanQpc = batchNow;
                    _pendingSampleTicks = batchNow;
                }
            }
            else
            {
                _pendingSampleTicks = subCount <= 1
                    ? batchNow
                    : batchNow - (subCount - 1 - f) * span / subCount;
            }

            _tracker!.Sync(ins, frame.CountZero, _events);

            if (InputTrace.Enabled)
            {
                InputTrace.Events += _events.Count;
                foreach (ContactTracker.ContactEvent e in _events)
                {
                    InputTrace.Write($"E id={e.StableId} kind={e.Kind} pos=({e.X:0.0},{e.Y:0.0}) "
                                   + $"size=({e.W:0.0}x{e.H:0.0}) p={e.Pressure01:0.###}");
                }
            }

            FeedEvents();
            SyncPredictionHold();
        }
        _pendingSampleTicks = 0;

        if (_probeFrames % 240 == 0)
        {
            _rawInfo = $"HID 0x0D RIDEV_INPUTSINK 消息={_probeFrames} {_tracker!.Describe()}";
            if (InputTrace.Enabled)
                InputTrace.Write($"S frames={_probeFrames} {_tracker.Describe()}");
            UpdateStatus();
        }
    }

    /// <summary>原始 HID 量纲 → 屏幕像素：按虚拟屏换算，再裁剪进墨迹层（层只铺主屏）。</summary>
    private ContactTracker.TrackIn ToTrackIn(RawHidTouch.RawContact c)
    {
        float px = 0, py = 0, w = 0, h = 0;
        if (c.XLogMax > 0)
        {
            double nx = Math.Clamp((double)c.XLogical / c.XLogMax, 0, 1);
            px = (float)Math.Clamp(_vx + nx * _vw, 0, _layerW - 1);
            w = (float)((double)c.WLogical / c.XLogMax * _vw);
        }
        if (c.YLogMax > 0)
        {
            double ny = Math.Clamp((double)c.YLogical / c.YLogMax, 0, 1);
            py = (float)Math.Clamp(_vy + ny * _vh, 0, _layerH - 1);
            h = (float)((double)c.HLogical / c.YLogMax * _vh);
        }
        return new ContactTracker.TrackIn(c.Link, c.HasCid, c.ContactId, c.Down, px, py, w, h,
            (float)(c.Pressure01 ?? 1.0));
    }

    /// <summary>把合成后的手指事件落到既有的落笔/移动/抬笔函数上（不另开绘制通路）。</summary>
    private void FeedEvents()
    {
        if (!_vm.Annotating || _layer is null)
            return;

        foreach (ContactTracker.ContactEvent e in _events)
        {
            var p = new Point(e.X, e.Y);

            // 与鼠标同规则：落笔在工具栏内整笔作废，落笔在外则进出都画。
            if (Blocked(e.StableId, p,
                down: e.Kind == ContactTracker.Kind.Down,
                up: e.Kind == ContactTracker.Kind.Up))
                continue;

            if (InputTrace.Enabled)
            {
                bool palm = _vm.PalmEraseEnabled && e.W >= PalmMinSizePx && e.H >= PalmMinSizePx;
                InputTrace.Write($"D id={e.StableId} kind={e.Kind} pos=({e.X:0.0},{e.Y:0.0}) "
                               + $"size=({e.W:0.0}x{e.H:0.0}) p={e.Pressure01:0.###} palm={palm} "
                               + $"gestActive={_gestureActive} cand={_gestureCandidate} "
                               + $"stroke={_strokeOfPointer.GetValueOrDefault(e.StableId, -1)} ");
            }

            // 手势余波：pair 已抬起但还有手指按着时，不画也不重新起手，等全部抬起。
            if (_gestureIgnore.Contains(e.StableId))
            {
                if (e.Kind == ContactTracker.Kind.Up)
                    _gestureIgnore.Remove(e.StableId);
                continue;
            }

            // 手掌：接触面积超过阈值时当成手掌，直接擦除，不建笔画。
            if (_vm.PalmEraseEnabled && e.W >= PalmMinSizePx && e.H >= PalmMinSizePx)
            {
                HandlePalm(e, p);
                continue;
            }

            if (_vm.GestureEnabled)
            {
                if (_gestureActive)
                {
                    if (e.StableId == _gestureA || e.StableId == _gestureB)
                    {
                        if (e.Kind == ContactTracker.Kind.Up)
                        {
                            FinishGesture(e.StableId);
                        }
                        else
                        {
                            _gestureCurrent[e.StableId] = p;
                            UpdateGesture();
                        }
                    }
                    else
                    {
                        if (e.Kind == ContactTracker.Kind.Down)
                            _gestureIgnore.Add(e.StableId);
                        else if (e.Kind == ContactTracker.Kind.Up)
                            _gestureIgnore.Remove(e.StableId);
                    }
                    continue;
                }

                // 候选期：第二指刚落下。先不撤正在写的笔画 —— 它可能只是误触。
                // 只有两指都明显移动且按住够久，才正式转成手势；否则原笔画继续。
                if (_gestureCandidate && (e.StableId == _gestureCandA || e.StableId == _gestureCandB))
                {
                    bool writingFinger = e.StableId == _gestureCandA;
                    if (e.Kind == ContactTracker.Kind.Up)
                    {
                        CancelGestureCandidate(e.StableId);
                        // 手势模式：第二指候选期不落笔，抬起直接丢弃；自动模式按多指书写正常抬笔
                        if (!writingFinger && !_vm.StrictGesture)
                            continue;
                    }
                    else
                    {
                        UpdateGestureCandidate(e.StableId, p);
                        if (TryArmGesture())
                            continue;
                        if (!writingFinger && !_vm.StrictGesture)
                            continue;   // 候选期第二指不落笔（自动模式下它会正常书写）
                    }
                }
                else if (_gestureCandidate && !_vm.StrictGesture)
                {
                    // 候选期里的第三根手指：一律不落笔（自动模式按多指书写，放行）
                    if (e.Kind == ContactTracker.Kind.Down)
                        _gestureIgnore.Add(e.StableId);
                    else if (e.Kind == ContactTracker.Kind.Up)
                        _gestureIgnore.Remove(e.StableId);
                    continue;
                }
                else if (_gestureCandidate && _vm.StrictGesture && e.Kind == ContactTracker.Kind.Down)
                {
                    // 自动模式：只有恰好两指才可能成手势，第三根一落下就作废候选，回到普通多指书写。
                    CancelGestureCandidate(_gestureCandA);
                }

                if (e.Kind == ContactTracker.Kind.Down && TryHandleSecondFinger(e.StableId, p))
                {
                    // 双指手势模式：第二指不落笔，直接接管这一下。
                    // 自动模式：先按多指书写照常落笔，真判定成手势时再把两笔一起撤掉。
                    if (!_vm.StrictGesture)
                    {
                        CancelPointerStroke(e.StableId);
                        continue;
                    }
                }
            }

            switch (e.Kind)
            {
                case ContactTracker.Kind.Down:
                    if (!_strokeOfPointer.ContainsKey(e.StableId))
                        PointerDown(e.StableId, p, e.Pressure01, e.W, e.H);
                    break;
                case ContactTracker.Kind.Move:
                    PointerMove(e.StableId, p, e.Pressure01, e.W, e.H);
                    break;
                case ContactTracker.Kind.Up:
                    PointerUp(e.StableId);
                    break;
            }
        }
    }

    private void HandlePalm(ContactTracker.ContactEvent e, Point p)
    {
        float size = Math.Max(e.W, e.H);
        float radius = Math.Max(size * 0.55f, (float)EraserRadius);
        switch (e.Kind)
        {
            case ContactTracker.Kind.Down:
                _palmPointers.Add(e.StableId);
                _lastPointOf[e.StableId] = p;
                _layer!.Erase((float)p.X, (float)p.Y, radius);
                ShowEraserCursor(e.StableId, p, radius, circle: true);
                break;
            case ContactTracker.Kind.Move:
                if (_palmPointers.Contains(e.StableId))
                {
                    _lastPointOf[e.StableId] = p;
                    _layer!.Erase((float)p.X, (float)p.Y, radius);
                    ShowEraserCursor(e.StableId, p, radius, circle: true);
                }
                break;
            case ContactTracker.Kind.Up:
                _palmPointers.Remove(e.StableId);
                _lastPointOf.Remove(e.StableId);
                HideEraserCursor(e.StableId);
                break;
        }
    }

    /// <summary>
    /// 第二根非手掌手指落下时接管这一下：够远 → 进入候选期；太近 → 当作同一根手指被重复上报，直接忽略。
    /// 返回 true 表示这一下已处理（调用方不要再当普通笔画）。
    /// </summary>
    private bool TryHandleSecondFinger(int id, Point p)
    {
        if (_vm.ShapeTool != ShapeToolKind.None || !_vm.GestureEnabled || _gestureCandidate)
            return false;
        // 自动模式：只有恰好两指在场时才可能是手势；已经三指及以上就按多指书写。
        if (_vm.StrictGesture && _tracker is not null && _tracker.ActiveCount > 2)
            return false;
        if (IsMousePointer(id) || _palmPointers.Contains(id))
            return false;

        int other = 0;
        Point otherPoint = default;
        foreach (int candidate in _strokeOfPointer.Keys)
        {
            // 鼠标通道不能当手势手指：触摸被提升成鼠标时会混进来。
            if (candidate == id || IsMousePointer(candidate)
                || _palmPointers.Contains(candidate) || !_lastPointOf.ContainsKey(candidate))
                continue;
            other = candidate;
            otherPoint = _lastPointOf[candidate];
            break;
        }
        if (other == 0)
            return false;

        double dx = p.X - otherPoint.X, dy = p.Y - otherPoint.Y;
        if (dx * dx + dy * dy < GestureMinSeparationPx * GestureMinSeparationPx)
        {
            // 自动模式：太近也照常按多指书写落笔，不拦。
            if (_vm.StrictGesture)
                return false;
            // 双指手势模式：太近多半是同一根手指被重复上报，别让它再画一笔，等它抬起。
            _gestureIgnore.Add(id);
            Log.Write($"[手势] 第二指 {id} 距书写指仅 {Math.Sqrt(dx * dx + dy * dy):0.#}px，按重复上报忽略");
            return true;
        }

        // 双指手势模式：候选期只保留 A 这一根继续书写；其它在场笔画撤掉 ——
        // 否则它们的移动会被候选期丢弃，留下永远不结束的湿墨。
        // 自动模式是多指书写兜底，其它手指的笔画不用动。
        if (!_vm.StrictGesture)
        {
            foreach (int otherId in new List<int>(_strokeOfPointer.Keys))
            {
                if (otherId != other && otherId != id && !_palmPointers.Contains(otherId))
                    CancelPointerStroke(otherId);
            }
        }

        _gestureCandidate = true;
        _gestureCandA = other;       // 原有那一指：候选期间继续书写
        _gestureCandB = id;          // 新落下的那一指：候选期间不落笔
        _gestureCandStartA = otherPoint;
        _gestureCandStartB = p;
        _gestureCandCurA = otherPoint;
        _gestureCandCurB = p;
        _gestureCandTicks = Environment.TickCount64;
        Log.Write($"[手势] 候选 A={other}({otherPoint.X:0.#},{otherPoint.Y:0.#}) "
                + $"B={id}({p.X:0.#},{p.Y:0.#}) 间距={Math.Sqrt(dx * dx + dy * dy):0.#}");
        return true;
    }

    private void UpdateGestureCandidate(int id, Point p)
    {
        if (id == _gestureCandA)
            _gestureCandCurA = p;
        else if (id == _gestureCandB)
            _gestureCandCurB = p;
    }

    /// <summary>
    /// 候选期判定：按住够久 + 两指都动过 + 中点位移/间距变化/旋转角度任一过阈值 → 正式进入手势。
    /// 按住不动的第二根手指会让"两指都动过"不成立，写字时误触不会触发手势。
    /// </summary>
    private bool TryArmGesture()
    {
        // 自动模式：屏幕上必须恰好两指 —— 三指及以上一律不算手势，交给多指书写。
        if (_vm.StrictGesture && _tracker is not null && _tracker.ActiveCount > 2)
            return false;

        if (Environment.TickCount64 - _gestureCandTicks < ArmHoldMs)
            return false;

        // 自动模式：候选挂太久就不是"捏合"了（两个人各自写字会一直挂着它），直接作废。
        if (_vm.StrictGesture && Environment.TickCount64 - _gestureCandTicks > AutoGestureCandidateTtlMs)
        {
            CancelGestureCandidate(_gestureCandA);
            return false;
        }

        Point a0 = _gestureCandStartA, b0 = _gestureCandStartB;
        Point a = _gestureCandCurA, b = _gestureCandCurB;

        double midMove = Distance(
            new Point((a0.X + b0.X) * 0.5, (a0.Y + b0.Y) * 0.5),
            new Point((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5));
        double spanDelta = Math.Abs(Distance(a, b) - Distance(a0, b0));
        double angleDelta = Math.Abs(WrapDegrees(
            Math.Atan2(b.Y - a.Y, b.X - a.X) - Math.Atan2(b0.Y - a0.Y, b0.X - a0.X)));

        if (_vm.StrictGesture)
        {
            // 自动模式只认"双指捏合/张开"：两指沿连线方向反向移动、间距明显变化，中点基本不动。
            // 左右两个人各自写字时，两指的运动方向与连线无关，中点也会漂，因此不会被误判。
            if (Distance(a0, b0) > AutoGestureMaxSeparationPx)
                return false;
            if (spanDelta < AutoGestureSpanPx || midMove > AutoGestureMidDriftPx
                || angleDelta > AutoGestureAngleDeg)
                return false;
            if (!IsPinchLike(a0, b0, a, b))
                return false;
        }
        else
        {
            // 双指手势模式：宽松些，中点平移 / 缩放 / 旋转任一达标就进。
            if (Distance(a0, a) < GestureEachPx || Distance(b0, b) < GestureEachPx)
                return false;
            if (midMove < GestureMidPx && spanDelta < GestureSpanPx && angleDelta < GestureAngleDeg)
                return false;
        }

        ArmGesture(midMove, spanDelta, angleDelta);
        return true;
    }

    /// <summary>
    /// 判定两指的运动是不是"捏合/张开"：以起手两指的连线为轴，两根手指必须沿轴方向反向移动，
    /// 且各自垂直于轴的分量很小。两个人各写各的时，运动方向不会这样贴着对方连线。
    /// </summary>
    private static bool IsPinchLike(Point a0, Point b0, Point a, Point b)
    {
        double axisX = b0.X - a0.X, axisY = b0.Y - a0.Y;
        double axisLen = Math.Sqrt(axisX * axisX + axisY * axisY);
        if (axisLen < 1.0)
            return false;
        double ux = axisX / axisLen, uy = axisY / axisLen;

        double dax = a.X - a0.X, day = a.Y - a0.Y;
        double dbx = b.X - b0.X, dby = b.Y - b0.Y;

        double alongA = dax * ux + day * uy;      // >0：A 朝 B 靠近
        double alongB = dbx * ux + dby * uy;      // <0：B 朝 A 靠近
        double perpA = Math.Abs(dax * -uy + day * ux);
        double perpB = Math.Abs(dbx * -uy + dby * ux);

        if (Math.Abs(alongA) < AutoGesturePinchEachPx || Math.Abs(alongB) < AutoGesturePinchEachPx)
            return false;
        if (perpA > Math.Abs(alongA) * 0.6 + 4 || perpB > Math.Abs(alongB) * 0.6 + 4)
            return false;
        return (alongA * alongB) < 0;             // 方向相反 = 捏合或张开
    }

    private static double Distance(Point p, Point q)
    {
        double dx = p.X - q.X, dy = p.Y - q.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>弧度差折算到 (-180,180]，避免跨 ±π 时算成接近 360°。</summary>
    private static double WrapDegrees(double radians)
    {
        double deg = radians * (180.0 / Math.PI);
        while (deg > 180)
            deg -= 360;
        while (deg <= -180)
            deg += 360;
        return deg;
    }

    /// <summary>正式进入双指手势：撤销湿墨与刚提交的笔画，以当前两指位置为起点（不会跳一下）。</summary>
    private void ArmGesture(double midMove, double spanDelta, double angleDelta)
    {
        int a = _gestureCandA, b = _gestureCandB;
        if (InputTrace.Enabled)
            InputTrace.Write($"G arm a={a} b={b} mid={midMove:0.0} span={spanDelta:0.0} angle={angleDelta:0.0}");
        Point pa = _gestureCandCurA, pb = _gestureCandCurB;

        CancelPointerStroke(a);
        CancelPointerStroke(b);
        // 只清在途笔画：已经提交的笔画是用户写/画完的，手势起手不能把它吃掉。
        _layer?.CancelAllActive();
        _strokeOfPointer.Clear();
        _lastPointOf.Clear();
        ClearStrokeTracking();
        _palmPointers.Clear();

        _gestureCandidate = false;
        _gestureActive = true;
        _gestureA = a;
        _gestureB = b;
        _gestureCurrent.Clear();
        _gestureLast.Clear();
        _gestureCurrent[a] = pa;
        _gestureCurrent[b] = pb;
        _gestureLast[a] = pa;
        _gestureLast[b] = pb;
        Log.Write($"[手势] 开始 A={a}({pa.X:0.#},{pa.Y:0.#}) B={b}({pb.X:0.#},{pb.Y:0.#}) "
                + $"中点位移={midMove:0.#} 间距变化={spanDelta:0.#} 角度={angleDelta:0.#}° "
                + $"候选期={Environment.TickCount64 - _gestureCandTicks}ms");
    }

    /// <summary>
    /// 候选没到阈值就结束了：<b>不撤销原笔画</b>（第二指误触时书写可以接着进行）。
    /// 写字的指头先抬起时，另一根若还按着就记进忽略集合，避免它接着落笔。
    /// </summary>
    private void CancelGestureCandidate(int lifter)
    {
        if (InputTrace.Enabled)
            InputTrace.Write($"G cancelCand lifter={lifter} a={_gestureCandA} b={_gestureCandB}");

        bool writingFinger = lifter == _gestureCandA;
        int other = writingFinger ? _gestureCandB : _gestureCandA;
        // 自动模式下第二指本来就在正常书写，别把它塞进忽略集合 —— 那样它的 Up 会被吞掉，湿墨永远不结束。
        if (writingFinger && other != 0 && !_strokeOfPointer.ContainsKey(other))
            _gestureIgnore.Add(other);
        Log.Write($"[手势] 候选取消 lifted={lifter} 候选期={Environment.TickCount64 - _gestureCandTicks}ms（未达阈值，笔画保留）");
        _gestureCandidate = false;
        _gestureCandA = 0;
        _gestureCandB = 0;
    }

    private void CancelPointerStroke(int id)
    {
        _lastPointOf.Remove(id);
        if (_strokeOfPointer.Remove(id, out int strokeId) && strokeId != 0)
            _layer!.Cancel(strokeId);
    }

    private void UpdateGesture()
    {
        if (!_gestureActive || !_gestureCurrent.TryGetValue(_gestureA, out Point a) ||
            !_gestureCurrent.TryGetValue(_gestureB, out Point b) ||
            !_gestureLast.TryGetValue(_gestureA, out Point la) ||
            !_gestureLast.TryGetValue(_gestureB, out Point lb))
            return;

        var oldMid = new Point((la.X + lb.X) * 0.5, (la.Y + lb.Y) * 0.5);
        var newMid = new Point((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
        double oldDx = lb.X - la.X, oldDy = lb.Y - la.Y;
        double newDx = b.X - a.X, newDy = b.Y - a.Y;
        double oldDist = Math.Sqrt(oldDx * oldDx + oldDy * oldDy);
        double newDist = Math.Sqrt(newDx * newDx + newDy * newDy);
        if (oldDist < 1.0 || newDist < 1.0)
            return;

        double scale = Math.Clamp(newDist / oldDist, 0.2, 5.0);
        double angle = Math.Atan2(newDy, newDx) - Math.Atan2(oldDy, oldDx);
        double cos = Math.Cos(angle) * scale, sin = Math.Sin(angle) * scale;
        double m11 = cos, m12 = sin, m21 = -sin, m22 = cos;
        double ox = newMid.X - (m11 * oldMid.X + m21 * oldMid.Y);
        double oy = newMid.Y - (m12 * oldMid.X + m22 * oldMid.Y);
        _layer!.Transform(new InkMatrix((float)m11, (float)m12, (float)m21, (float)m22, (float)ox, (float)oy));

        _gestureLast[_gestureA] = a;
        _gestureLast[_gestureB] = b;
    }

    private void FinishGesture(int lifted)
    {
        int remaining = lifted == _gestureA ? _gestureB : _gestureA;
        if (InputTrace.Enabled)
            InputTrace.Write($"G finish lifted={lifted} remaining={remaining}");
        _gestureActive = false;
        _gestureCurrent.Clear();
        _gestureLast.Clear();
        _gestureA = 0;
        _gestureB = 0;
        if (remaining != 0)
            _gestureIgnore.Add(remaining);
        Log.Write($"[手势] 结束 lifted={lifted} remaining={remaining}");
    }

    /// <summary>
    /// 启动唯一的输入线程：HID 触摸（WM_INPUT 自解析）+ 鼠标 RAWMOUSE 都注册在它的窗口上，
    /// 解析完按到达顺序投给本窗口（<see cref="InputThread.WakeMessage"/>）。
    /// 注册失败不静默，状态栏会显示实际生效情况；鼠标注册失败时鼠标不能落笔。
    /// </summary>
    private void RegisterRawInput(IntPtr target)
    {
        _tracker?.Reset();
        _rawInfo = "";
        _touchRawOk = false;
        _mouseRawOk = false;
        _touchDeviceCount = 0;
        _hasScanTime = false;
        StopRawMouseWatch();
        _mouseDown.Clear();
        RawMouseInput.ResetTouchShadow();

        if (!InputThread.Start(_hwnd, out string detail, out List<RawHidTouch.HidDeviceInfo> devices))
        {
            _rawInfo = string.IsNullOrEmpty(detail) ? "输入线程启动失败" : $"输入线程启动失败：{detail}";
            Log.Write($"[输入源] {_rawInfo}");
            UpdateStatus();
            return;
        }

        _touchRawOk = true;
        _mouseRawOk = true;
        _touchDeviceCount = devices.Count;
        _rawInfo = $"HID 0x0D + 鼠标 RAWMOUSE 同一输入线程，设备 {devices.Count}";
        _probeFrames = _probeSubReports = _probeContacts = 0;
        foreach (RawHidTouch.HidDeviceInfo d in devices)
        {
            Log.Write($"[输入源] 设备 0x{d.UsagePage:X2}:0x{d.Usage:X2} 槽={d.LinkCount} "
                    + $"CID={d.HasContactId} Tip={d.HasTipSwitch} Count={d.HasContactCount} "
                    + $"宽高={d.HasWidth}/{d.HasHeight} 压感={d.HasPressure}  {d.Name}");
        }
        if (devices.Count == 0)
            Log.Write("[输入源] 提示：没枚举到触摸/数字化器 HID 集合，RawInput 收不到报文");
        else if (!devices.TrueForAll(d => d.HasContactId))
            Log.Write("[输入源] 提示：设备未声明 Contact Identifier(0x0D:0x51)，手指身份走最近邻跟踪");
        if (!devices.Exists(d => d.HasPressure))
            Log.Write("[输入源] 提示：本机设备未声明压感(0x0D:0x30)，笔宽按满压感");
        if (!devices.Exists(d => d.HasWidth && d.HasHeight))
            Log.Write("[输入源] 提示：本机设备未声明接触宽高(0x0D:0x48/0x49)，接触尺寸拿不到");

        Log.Write($"[输入源] {_rawInfo} 画布=0x{target.ToInt64():X}");

        Log.Write("[输入源] 笔/手指 = RawInput HID 自解析；鼠标 = RawInput");
        UpdateStatus();
    }

    // ================= 输入探针（--inputprobe） =================

    /// <summary>只测不画：注册 → 打设备清单 → 收 10 秒报文 → 打帧/子报文/触点直方图 → 退出。</summary>
    private void RunInputProbe()
    {
        Log.Write("[探针] 输入源=RawInput，开始收集 10 秒（请在这 10 秒内触摸屏幕）……");
        SetAnnotating(true);            // hook 里的输入处理受这个门控（探针也要收报文）
        RegisterRawInput(_hwnd);        // 探针模式没有画布窗口，临时挂回 WPF 窗口
        _probeWatch = Stopwatch.StartNew();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Log.Write(ProbeSummary());
            Close();
        };
        timer.Start();
    }

    private string ProbeSummary()
    {
        double sec = Math.Max(0.001, _probeWatch?.Elapsed.TotalSeconds ?? 0);
        return "[探针] 结果 "
             + $"WM_INPUT总数={_rawWmInputCount}（解出消息={_probeFrames} 子报文={_probeSubReports} 触点={_probeContacts}，"
             + $"{_probeFrames / sec:0.#} 消息/秒，{_probeContacts / sec:0.#} 点/秒） "
             + $"身份={_tracker?.Describe() ?? "无"}";
    }

    // ================= 模式切换 =================

    /// <summary>
    /// 批注模式：本窗口正常接收输入（落笔区 InputSurface 显示，整屏 alpha=1 可命中）；
    /// 鼠标模式：收起落笔区，窗口其余像素 alpha=0 —— 分层窗口按 alpha 做命中测试，点击就穿到桌面上。
    ///
    /// <para>不用 WS_EX_TRANSPARENT：它作用于整个窗口，工具栏会被一起变成穿透的（点不回来）；
    /// 而且底下的 DComp 墨迹窗口不是 layered 窗口，HTTRANSPARENT 只在同线程窗口间传递，
    /// 挡不住它吃点击 —— 所以鼠标模式必须把墨迹窗口也藏起来。</para>
    /// </summary>
    private void SetAnnotating(bool on)
    {
        if (_systemCursor)
            ExitSystemCursor();
        _vm.Annotating = on;   // 两个 Toggle 由绑定跟着刷新
        InputSurface.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _inkWindow?.SetVisible(on);
        // 网格只在几何工具 + 批注模式下显示：切到鼠标模式时一起收起。
        if (ShapeGrid is not null)
            ShapeGrid.Visibility = on && _vm.ShapeTool != ShapeToolKind.None
                ? Visibility.Visible
                : Visibility.Collapsed;

        RaiseWpfAboveInk();

        // 多鼠标模式只在批注模式里成立：切到鼠标模式立刻回到系统指针（锁存保留，切回来就恢复）。
        UpdateMouseMode();

        if (on)
            PinSystemCursor();
        else
            UnpinSystemCursor();

        Log.Write($"[模式] 批注={on} 落笔区={(on ? "显示" : "收起")} 墨迹窗口={(on ? "显示" : "隐藏")}");
        UpdateStatus();
    }

    // ================= 笔画生命周期（多指：一根手指一条笔画） =================

    private void PointerDown(int pointerId, Point screenPx, float pressure, float contactWpx = 0, float contactHpx = 0)
    {
        if (_layer is null || _strokeOfPointer.ContainsKey(pointerId))
            return;

        if (_vm.ShapeTool != ShapeToolKind.None)
        {
            if (_shapeAnchors.ContainsKey(pointerId))
                return;
            // 起点在按下那一刻就对一次网格：之后拖动全程跟手，不会在途中被格子拽走。
            Point anchor = SnapPoint(screenPx);
            _shapeAnchors[pointerId] = anchor;
            _strokeOfPointer[pointerId] = 0;
            _lastPointOf[pointerId] = screenPx;
            // 同一个触点号可能被复用：先清掉上次残留的预览（可能有多个子路径槽）。
            RemoveShapePreview(pointerId);
            return;
        }

        if (!IsMousePointer(pointerId))
        {
            if (_gestureIgnore.Contains(pointerId))
                return;
            if (_gestureActive)
            {
                _gestureIgnore.Add(pointerId);
                return;
            }
            if (_vm.PalmEraseEnabled && contactWpx >= PalmMinSizePx && contactHpx >= PalmMinSizePx)
            {
                _palmPointers.Add(pointerId);
                _strokeOfPointer[pointerId] = 0;
                _lastPointOf[pointerId] = screenPx;
                float palmRadius = Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)EraserRadius);
                _layer.Erase((float)screenPx.X, (float)screenPx.Y, palmRadius);
                ShowEraserCursor(pointerId, screenPx, palmRadius, circle: true);
                return;
            }
        }

        if (_vm.Tool == InkToolKind.Eraser)
        {
            _strokeOfPointer[pointerId] = 0;   // 0 = 只标记"这根在擦"，不建笔画
            _lastPointOf[pointerId] = screenPx;
            if (_vm.EraserShape == EraserShape.Line)
                _lineErasePointers.Add(pointerId);
            float radius = EraserRadiusFor(contactWpx, contactHpx);
            EraseAt(screenPx, radius);
            ShowEraserCursor(pointerId, screenPx, radius);
            return;
        }

        // 互斥自检：同一位置冒出另一条来源不同的新笔画 = 门控失效（同一根手指被画了两遍）
        if (CheckDoubleDraw(pointerId, screenPx))
            return;

        _lastContactW = contactWpx;
        _lastContactH = contactHpx;
        int src = SourceOf(pointerId);
        int strokeId = ++_strokeSeq;
        _strokeOfPointer[pointerId] = strokeId;
        _lastPointOf[pointerId] = screenPx;
        // 新的一笔：速度→宽度的跟随状态必须从这一笔重新起算，不能沿用上一笔的末值。
        _widthState.Remove(pointerId);
        var firstSample = MakeSample(pointerId, screenPx, pressure, contactWpx, contactHpx);
        _strokeSamples[pointerId] = new List<InkSample> { firstSample };
        _strokeStart[pointerId] = screenPx;
        _strokeDownTicks[pointerId] = Environment.TickCount64;
        _strokeFirstMoveTicks[pointerId] = 0;
        // 预测按输入源分开：触摸屏与鼠标各自独立开关。
        bool predict = src == 0 ? InkSettings.PredictionMouse : InkSettings.PredictionTouch;
        _layer.Begin(strokeId, firstSample, predict);
        Log.Write($"[落笔] 触点={pointerId} 来源={SourceName(src)} 设备={_curDevice} 笔画={strokeId} "
                + $"px=({screenPx.X:0.#},{screenPx.Y:0.#}) 压感={pressure:0.##} 宽度={_vm.StrokeWidth:0.#} "
                + $"接触尺寸={contactWpx:0.#}x{contactHpx:0.#}px 同时在场={_strokeOfPointer.Count}");
        if (InputTrace.Enabled)
            InputTrace.Write($"SD id={pointerId} stroke={strokeId} src={SourceName(src)} "
                           + $"pos=({screenPx.X:0.0},{screenPx.Y:0.0}) p={pressure:0.###} "
                           + $"size=({contactWpx:0.0}x{contactHpx:0.0})");
    }

    /// <summary>来源代码：0=鼠标，1=RawInput。用于互斥自检与日志。</summary>
    private int SourceOf(int pointerId) => IsMousePointer(pointerId) ? 0 : 1;

    private static string SourceName(int code) => code == 0 ? "鼠标" : "RawInput";

    /// <summary>
    /// 同一位置（&lt;3px）有另一条来源不同的在场笔画 → 记 WARN 并拒绝这一笔。
    /// 兜底用：触摸提升副本已在 RawMouseInput 源头按接触坐标丢弃，正常不会走到这里。
    /// </summary>
    private bool CheckDoubleDraw(int pointerId, Point screenPx)
    {
        int src = SourceOf(pointerId);
        foreach (KeyValuePair<int, int> kv in _strokeOfPointer)
        {
            if (kv.Key == pointerId || SourceOf(kv.Key) == src || kv.Value == 0)
                continue;
            if (!_lastPointOf.TryGetValue(kv.Key, out Point other))
                continue;
            double dx = other.X - screenPx.X, dy = other.Y - screenPx.Y;
            if (dx * dx + dy * dy > 9.0)
                continue;
            Log.Write($"WARN [互斥失效] 触点={pointerId}({SourceName(src)}) 与 触点={kv.Key}({SourceName(SourceOf(kv.Key))}) "
                    + $"落在同一点 ({screenPx.X:0.#},{screenPx.Y:0.#})，已拒绝第二笔");
            return true;
        }
        return false;
    }

    private void PointerMove(int pointerId, Point screenPx, float pressure, float contactWpx = 0, float contactHpx = 0)
    {
        if (_layer is null)
            return;

        if (_shapeAnchors.TryGetValue(pointerId, out Point shapeAnchor))
        {
            _lastPointOf[pointerId] = screenPx;
            UpdateShapePreview(pointerId, shapeAnchor, screenPx);
            return;
        }

        if (_palmPointers.Contains(pointerId))
        {
            _lastPointOf[pointerId] = screenPx;
            float palmRadius = Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)EraserRadius);
            _layer.Erase((float)screenPx.X, (float)screenPx.Y, palmRadius);
            ShowEraserCursor(pointerId, screenPx, palmRadius, circle: true);
            return;
        }
        if (_gestureActive && (pointerId == _gestureA || pointerId == _gestureB))
        {
            _gestureCurrent[pointerId] = screenPx;
            UpdateGesture();
            return;
        }
        if (_gestureIgnore.Contains(pointerId))
            return;

        if (!_strokeOfPointer.TryGetValue(pointerId, out int strokeId))
            return;

        _lastPointOf[pointerId] = screenPx;
        _lastContactW = contactWpx;
        _lastContactH = contactHpx;

        if (_vm.Tool == InkToolKind.Eraser || strokeId == 0)
        {
            float radius = EraserRadiusFor(contactWpx, contactHpx);
            EraseAt(screenPx, radius);
            ShowEraserCursor(pointerId, screenPx, radius);
            return;
        }
        var moveSample = MakeSample(pointerId, screenPx, pressure, contactWpx, contactHpx);
        _layer.Extend(strokeId, moveSample);
        TrackStrokeSample(pointerId, moveSample, screenPx);
    }

    private void PointerUp(int pointerId)
    {
        _predictionHeld.Remove(_strokeOfPointer.GetValueOrDefault(pointerId, -1));
        _widthState.Remove(pointerId);

        if (InputTrace.Enabled)
            InputTrace.Write($"SU id={pointerId} stroke={_strokeOfPointer.GetValueOrDefault(pointerId, -1)} "
                           + $"gest={_gestureActive} palm={_palmPointers.Contains(pointerId)}");

        HideEraserCursor(pointerId);
        if (_gestureActive && (pointerId == _gestureA || pointerId == _gestureB))
        {
            FinishGesture(pointerId);
            _strokeOfPointer.Remove(pointerId);
            _lastPointOf.Remove(pointerId);
            return;
        }
        if (_palmPointers.Remove(pointerId))
        {
            _strokeOfPointer.Remove(pointerId);
            _lastPointOf.Remove(pointerId);
            return;
        }
        if (_gestureIgnore.Remove(pointerId))
            return;

        if (_shapeAnchors.Remove(pointerId, out Point shapeAnchor))
        {
            Point shapeEnd = _lastPointOf.TryGetValue(pointerId, out Point shapeLast) ? shapeLast : shapeAnchor;
            _strokeOfPointer.Remove(pointerId);
            _lastPointOf.Remove(pointerId);
            // 起点在按下时已经吸过一次；松开时再对终点吸一次。拖动过程本身完全不吸附，
            // 所以不会出现"手指经过格子就被拽走"的顿挫感。
            Point a = shapeAnchor;
            Point b = SnapPoint(shapeEnd);
            HideShapeLabels();
            // 先提交正式笔迹、再撤预览：反过来会有一帧既没有预览也没有笔迹，看起来就是"闪一下"。
            DrawShapeDrag(a, b, _vm.ShapeTool);
            RemoveShapePreview(pointerId);
            return;
        }

        _lastPointOf.Remove(pointerId);
        if (_layer is null || !_strokeOfPointer.Remove(pointerId, out int strokeId))
            return;
        if (strokeId != 0)
        {
            bool isTap = IsTapStroke(pointerId);
            if (isTap)
            {
                // 点一下（几乎没位移）不留墨迹：取消这一笔，同时把它的撤销记录也拿掉。
                CleanupStrokeTracking(pointerId);
                _layer.Cancel(strokeId);
                Log.Write($"[点按] 触点={pointerId} 笔画={strokeId} 位移<{TapCancelDistancePx:0}px，不落墨");
            }
            else
            {
                RememberRegularEndpoints(pointerId);
                DumpStrokeTail(pointerId, strokeId);
                CleanupStrokeTracking(pointerId);
                _layer.End(strokeId);
            }
        }
        else
        {
            CleanupStrokeTracking(pointerId);
            // 线擦：所有擦除触点都抬起后才真正删除（拖动期间只显示半透明预览）。
            if (_lineErasePointers.Remove(pointerId) && _lineErasePointers.Count == 0)
                _layer.EraseCommit();
        }
    }

    /// <summary>
    /// 诊断（--inputtrace）：抬手时打印一笔的尾部原始采样。
    /// <para>用来区分"末尾跳一下"是输入侧（最后一两个采样点突然远离）还是渲染侧（收尾补点）。</para>
    /// </summary>
    private void DumpStrokeTail(int pointerId, int strokeId)
    {
        if (Environment.GetEnvironmentVariable("TSINK_INPUT_TRACE") != "1")
            return;
        if (!_strokeSamples.TryGetValue(pointerId, out List<InkSample>? list) || list.Count < 2)
            return;

        // 只看最后 12 个采样：末尾跳一定出现在这里。
        int from = Math.Max(1, list.Count - 12);
        float worst = 0;
        int worstAt = -1;
        for (int i = from; i < list.Count; i++)
        {
            float dx = list[i].X - list[i - 1].X;
            float dy = list[i].Y - list[i - 1].Y;
            float d = MathF.Sqrt(dx * dx + dy * dy);
            if (d > worst) { worst = d; worstAt = i; }
        }

        InkSample first = list[0];
        InkSample last = list[^1];
        double ms = (last.Ticks - first.Ticks) / (double)Stopwatch.Frequency * 1000.0;
        Log.Write($"[收笔] 笔画={strokeId} 采样={list.Count} 时长={ms:0}ms "
                + $"起=({first.X:0.#},{first.Y:0.#}) 末=({last.X:0.#},{last.Y:0.#}) "
                + $"尾段最大间隔={worst:0.0}px@{(worstAt < 0 ? "-" : worstAt.ToString())}");
    }

    private void TrackStrokeSample(int pointerId, InkSample sample, Point screenPx)
    {
        if (!_strokeSamples.TryGetValue(pointerId, out List<InkSample>? list))
            return;
        if (list.Count < 20000)
            list.Add(sample);
        if (_strokeFirstMoveTicks.TryGetValue(pointerId, out long first) && first == 0
            && _strokeStart.TryGetValue(pointerId, out Point start)
            && Math.Abs(screenPx.X - start.X) + Math.Abs(screenPx.Y - start.Y) > 4)
        {
            _strokeFirstMoveTicks[pointerId] = Environment.TickCount64;
        }
    }

    /// <summary>
    /// 判断这一笔是不是"点一下"：所有采样都挤在以起点为圆心 <see cref="TapCancelDistancePx"/> 的圆里。
    /// 用手指点按/触摸屏抖动会产生这种笔画，落墨就是一个圆点，所以抬手时直接取消。
    /// </summary>
    private bool IsTapStroke(int pointerId)
    {
        if (!_strokeSamples.TryGetValue(pointerId, out List<InkSample>? list) || list.Count == 0)
            return true;

        InkSample first = list[0];
        double maxSq = 0;
        foreach (InkSample s in list)
        {
            double dx = s.X - first.X, dy = s.Y - first.Y;
            double d = dx * dx + dy * dy;
            if (d > maxSq)
                maxSq = d;
        }
        return maxSq < TapCancelDistancePx * TapCancelDistancePx;
    }

    private void CleanupStrokeTracking(int pointerId)
    {
        _strokeSamples.Remove(pointerId);
        _strokeStart.Remove(pointerId);
        _strokeDownTicks.Remove(pointerId);
        _strokeFirstMoveTicks.Remove(pointerId);
    }

    private void ClearStrokeTracking()
    {
        _strokeSamples.Clear();
        _strokeStart.Clear();
        _strokeDownTicks.Clear();
        _strokeFirstMoveTicks.Clear();
    }

    private bool TryRecognizeShape(int pointerId, int strokeId)
    {
        if (_vm.Tool != InkToolKind.Pen || _layer is null)
            return false;
        if (!_strokeSamples.TryGetValue(pointerId, out List<InkSample>? list) || list.Count < 4)
            return false;

        long down = _strokeDownTicks.TryGetValue(pointerId, out long d) ? d : 0;
        long firstMove = _strokeFirstMoveTicks.TryGetValue(pointerId, out long f) ? f : 0;
        bool holdLine = down > 0 && firstMove > down && firstMove - down >= 450;

        // 识别器不依赖 WPF，输入用 ShapePoint。
        var points = new List<ShapePoint>(list.Count);
        foreach (InkSample sample in list)
            points.Add(new ShapePoint(sample.X, sample.Y));

        InkShapeResult shape = ShapeRecognizer.Recognize(points, holdLine);
        if (!shape.Recognized)
            return false;

        _layer.Cancel(strokeId);
        DrawShape(shape, list[0]);
        Log.Write($"[几何] 识别为 {shape.Kind}，顶点={shape.Vertices.Length}，闭合={shape.Closed}");
        return true;
    }

    private void DrawShape(InkShapeResult shape, InkSample prototype)
    {
        if (_layer is null || shape.Vertices.Length < 2)
            return;

        var path = new List<Point>();
        if (shape.Kind == InkShapeKind.Line)
        {
            path.Add(SnapPoint(new Point(shape.Vertices[0].X, shape.Vertices[0].Y)));
            path.Add(SnapPoint(new Point(shape.Vertices[^1].X, shape.Vertices[^1].Y)));
        }
        else if (shape.Kind is InkShapeKind.Circle or InkShapeKind.Ellipse)
        {
            foreach (ShapePoint v in shape.Vertices)
                path.Add(new Point(v.X, v.Y));
        }
        else
        {
            var verts = new List<Point>(shape.Vertices.Length);
            foreach (ShapePoint v in shape.Vertices)
                verts.Add(SnapPoint(new Point(v.X, v.Y)));
            for (int i = 0; i < verts.Count; i++)
                AppendSegment(path, verts[i], verts[(i + 1) % verts.Count], densify: true);
        }

        if (path.Count < 2)
            return;

        int id = ++_strokeSeq;
        var first = prototype with { X = (float)path[0].X, Y = (float)path[0].Y, Ticks = 0 };
        _layer.Begin(id, first, false);
        for (int i = 1; i < path.Count; i++)
            _layer.Extend(id, first with { X = (float)path[i].X, Y = (float)path[i].Y });
        _layer.End(id);

        if (shape.Kind == InkShapeKind.Line)
            RememberSnapPoints(new[] { path[0], path[^1] });
        else if (shape.Kind is InkShapeKind.Circle or InkShapeKind.Ellipse)
            RememberSnapPoints(new[] { path[0], path[path.Count / 4], path[path.Count / 2], path[path.Count * 3 / 4] });
        else
        {
            // 吸附库用 WPF Point（UI 层），几何层给的是 ShapePoint，这里转一次。
            var verts = new Point[shape.Vertices.Length];
            for (int i = 0; i < verts.Length; i++)
                verts[i] = new Point(shape.Vertices[i].X, shape.Vertices[i].Y);
            RememberSnapPoints(verts);
        }
    }

    private static void AppendSegment(List<Point> output, Point a, Point b, bool densify)
    {
        if (output.Count == 0)
            output.Add(a);
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        int steps = Math.Max(1, (int)Math.Ceiling(len / 3.0));
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            output.Add(new Point(a.X + dx * t, a.Y + dy * t));
        }
    }

    private Point SnapPoint(Point p)
    {
        // 几何模式下只在靠近网格交点时才吸附：强制对齐会让每一笔都"顿一下"，手感很卡。
        if (_vm.ShapeTool != ShapeToolKind.None)
        {
            Point grid = new(
                Math.Round(p.X / ShapeGridStepPx) * ShapeGridStepPx,
                Math.Round(p.Y / ShapeGridStepPx) * ShapeGridStepPx);
            double dx = grid.X - p.X, dy = grid.Y - p.Y;
            if (dx * dx + dy * dy <= ShapeSnapRadiusPx * ShapeSnapRadiusPx)
                return grid;
            return p;
        }

        Point best = p;
        double bestDist = SnapRadiusPx * SnapRadiusPx;
        foreach (Point e in _snapEndpoints)
        {
            double dx = e.X - p.X, dy = e.Y - p.Y;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = e;
            }
        }
        return best;
    }

    /// <summary>显示/隐藏几何网格（退出几何工具时收起）。</summary>
    private void SetShapeGrid(bool visible)
    {
        if (ShapeGrid is null)
            return;

        if (!visible)
        {
            ShapeGrid.Visibility = Visibility.Collapsed;
            return;
        }

        if (ShapeGrid.Children.Count == 0)
        {
            // 中性灰：浅色桌面和深色批注背景上都看得见。
            var stroke = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80));
            for (double x = 0; x <= _layerW; x += ShapeGridStepPx)
                ShapeGrid.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = x, Y1 = 0, X2 = x, Y2 = _layerH, Stroke = stroke, StrokeThickness = 1,
                });
            for (double y = 0; y <= _layerH; y += ShapeGridStepPx)
                ShapeGrid.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = 0, Y1 = y, X2 = _layerW, Y2 = y, Stroke = stroke, StrokeThickness = 1,
                });
        }
        ShapeGrid.Visibility = Visibility.Visible;
    }

    private void RememberRegularEndpoints(int pointerId)
    {
        if (_strokeStart.TryGetValue(pointerId, out Point start))
            RememberSnapPoints(new[] { start });
        if (_lastPointOf.TryGetValue(pointerId, out Point end))
            RememberSnapPoints(new[] { end });
    }

    private void RememberSnapPoints(IEnumerable<Point> points)
    {
        foreach (Point p in points)
        {
            bool exists = false;
            foreach (Point e in _snapEndpoints)
            {
                double dx = e.X - p.X, dy = e.Y - p.Y;
                if (dx * dx + dy * dy < 4.0) { exists = true; break; }
            }
            if (!exists)
                _snapEndpoints.Add(p);
        }
        if (_snapEndpoints.Count > MaxSnapEndpoints)
            _snapEndpoints.RemoveRange(0, _snapEndpoints.Count - MaxSnapEndpoints);
    }

    private double EraserRadius => Math.Max(8.0, _vm.StrokeWidth * 2.5);

    /// <summary>圆形/矩形擦：优先用接触框尺寸当擦除范围（手掌/手指按多大擦多大），无接触尺寸才退回设置值。</summary>
    private float EraserAreaRadius(float contactWpx, float contactHpx)
        => Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)Math.Max(EraserRadius, _eraserAreaSize));

    /// <summary>擦除半径：线擦按笔宽的小半径；圆形/矩形擦按面积设置（接触更大时取接触尺寸）。</summary>
    private float EraserRadiusFor(float contactWpx, float contactHpx)
        => _vm.EraserShape == EraserShape.Line ? (float)EraserRadius : EraserAreaRadius(contactWpx, contactHpx);

    /// <summary>按当前橡皮形状擦一下：矩形擦走矩形裁剪，线擦只做半透明预览，圆形擦立即按圆形擦除。</summary>
    private void EraseAt(Point screenPx, float radius)
    {
        if (_layer is null)
            return;
        if (_vm.EraserShape == EraserShape.Rect)
            _layer.EraseRect((float)screenPx.X, (float)screenPx.Y, radius, radius);
        else if (_vm.EraserShape == EraserShape.Line)
            _layer.ErasePreview((float)screenPx.X, (float)screenPx.Y, radius);
        else
            _layer.Erase((float)screenPx.X, (float)screenPx.Y, radius);
    }

    /// <summary>橡皮光标：形状/尺寸跟当前模式走（线擦/圆形擦画圆，矩形擦画方框）。手掌擦始终是圆形。</summary>
    private void ShowEraserCursor(int pointerId, Point screenPx, float radius, bool circle = false)
    {
        if (PresentationSource.FromVisual(this) is not HwndSource src)
            return;

        _eraserCursorPointer = pointerId;
        double scale = src.CompositionTarget.TransformFromDevice.M11;   // 物理像素 → DIP
        Point c = PointFromScreen(new Point(screenPx.X, screenPx.Y));
        double r = Math.Max(2.0, radius * scale);

        if (!circle && _vm.EraserShape == EraserShape.Rect)
        {
            EraserCursorCircle.Visibility = Visibility.Collapsed;
            EraserCursorRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(EraserCursorRect, c.X - r);
            Canvas.SetTop(EraserCursorRect, c.Y - r);
            EraserCursorRect.Width = r * 2;
            EraserCursorRect.Height = r * 2;
        }
        else
        {
            EraserCursorRect.Visibility = Visibility.Collapsed;
            EraserCursorCircle.Visibility = Visibility.Visible;
            Canvas.SetLeft(EraserCursorCircle, c.X - r);
            Canvas.SetTop(EraserCursorCircle, c.Y - r);
            EraserCursorCircle.Width = r * 2;
            EraserCursorCircle.Height = r * 2;
        }
    }

    /// <summary>抬起时收起光标；传 -1 强制收起（切回笔时用）。</summary>
    private void HideEraserCursor(int pointerId)
    {
        if (pointerId != _eraserCursorPointer && pointerId != -1)
            return;
        _eraserCursorPointer = -1;
        EraserCursorCircle.Visibility = Visibility.Collapsed;
        EraserCursorRect.Visibility = Visibility.Collapsed;
    }

    // ================= 几何图形拖动预览 =================

    /// <summary>
    /// 拖动中把当前形状整条喂给原生墨迹层预览（多指各一个 pointerId，互不干扰）。
    /// 走的是层自己的画笔/宽度，抬手后生成的矢量笔迹与预览完全一致，不会"细线跳变"。
    /// </summary>
    private void UpdateShapePreview(int pointerId, Point anchorPx, Point endPx)
    {
        // 预览全程按手指真实位置画（起点在按下时已吸附过），拖动中不再二次吸附。
        // 几何层不依赖 WPF：这里显式把屏幕坐标转成 ShapePoint。
        List<ShapePath> paths = ShapeBuilder.Build(_vm.ShapeTool,
            new ShapePoint(anchorPx.X, anchorPx.Y), new ShapePoint(endPx.X, endPx.Y));
        UpdateShapeLabels(paths);
        if (paths.Count == 0)
        {
            RemoveShapePreview(pointerId);
            return;
        }

        // 每个子路径单独喂一个预览槽。整条 Flatten 成一条折线时，子路径之间的
        // 零宽断笔点在图元层面不一定被所有后端正确跳过，坐标系的网格会连出一堆斜线；
        // 一条子路径一支预览就不会有"连接线"。
        InkSample prototype = MakeShapeSample(anchorPx);
        int baseId = pointerId * 1024;
        var ids = new List<int>(paths.Count);
        for (int i = 0; i < paths.Count && i < 1024; i++)
        {
            var single = new List<ShapePath> { paths[i] };
            var samples = new List<InkSample>();
            ShapeBuilder.Flatten(single, prototype, samples);
            if (samples.Count < 2)
                continue;
            int id = baseId + i;
            _layer?.ShapePreview(id, samples);
            ids.Add(id);
        }

        // 上一帧多出来的槽位要收掉，否则旧子路径会留在预览层上。
        if (_shapePreviewIds.TryGetValue(pointerId, out int[]? oldIds))
        {
            foreach (int stale in oldIds)
            {
                if (!ids.Contains(stale))
                    _layer?.ShapePreviewCancel(stale);
            }
        }
        _shapePreviewIds[pointerId] = ids.ToArray();
    }

    /// <summary>直角直线图形才有"每边长度"可言；曲线和立体图形不标。</summary>
    private static bool HasEdgeLabels(ShapeToolKind kind) => kind is
        ShapeToolKind.Line or ShapeToolKind.DashedLine or ShapeToolKind.DashDotLine or ShapeToolKind.Arrow or
        ShapeToolKind.Rectangle or ShapeToolKind.Square or ShapeToolKind.Parallelogram or ShapeToolKind.Triangle;

    /// <summary>把每条边的格子数画在边中点外侧；单位是网格边长。</summary>
    private void UpdateShapeLabels(List<ShapePath> paths)
    {
        if (!HasEdgeLabels(_vm.ShapeTool) || paths.Count == 0)
        {
            HideShapeLabels();
            return;
        }

        int used = 0;
        foreach (ShapePath path in paths)
        {
            List<ShapePoint> pts = path.Points;
            int sides = path.Closed ? pts.Count : pts.Count - 1;
            if (sides < 1)
                continue;

            // 闭合图形的外法线用整条路径的中心点算。
            double ccx = 0, ccy = 0;
            foreach (ShapePoint q in pts) { ccx += q.X; ccy += q.Y; }
            ccx /= pts.Count;
            ccy /= pts.Count;

            for (int i = 0; i < sides; i++)
            {
                ShapePoint p0 = pts[i], p1 = pts[(i + 1) % pts.Count];
                double len = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y));
                if (len < ShapeGridStepPx)
                    continue;

                double mx = (p0.X + p1.X) / 2, my = (p0.Y + p1.Y) / 2;
                double nx = mx - ccx, ny = my - ccy;
                double nlen = Math.Sqrt(nx * nx + ny * ny);
                if (nlen > 0.5)
                {
                    mx += nx / nlen * 14.0;
                    my += ny / nlen * 14.0;
                }
                else
                {
                    my -= 14.0;
                }

                string text = (len / ShapeGridStepPx).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                PlaceShapeLabel(used++, mx, my, text);
            }
        }

        for (int i = used; i < _shapeLabelPool.Count; i++)
            _shapeLabelPool[i].Visibility = Visibility.Collapsed;
        ShapeLabels.Visibility = used > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlaceShapeLabel(int index, double x, double y, string text)
    {
        while (_shapeLabelPool.Count <= index)
        {
            var chip = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x1B, 0x1B, 0x20)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 1, 4, 1),
                Child = new TextBlock
                {
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xE6, 0xE8, 0xEE)),
                },
            };
            ShapeLabels.Children.Add(chip);
            _shapeLabelPool.Add(chip);
        }

        Border label = _shapeLabelPool[index];
        ((TextBlock)label.Child).Text = text;
        label.Visibility = Visibility.Visible;
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(label, x - label.DesiredSize.Width / 2);
        Canvas.SetTop(label, y - label.DesiredSize.Height / 2);
    }

    private void HideShapeLabels()
    {
        foreach (Border label in _shapeLabelPool)
            label.Visibility = Visibility.Collapsed;
        ShapeLabels.Visibility = Visibility.Collapsed;
    }

    private void RemoveShapePreview(int pointerId)
    {
        if (_shapePreviewIds.TryGetValue(pointerId, out int[]? ids))
        {
            foreach (int id in ids)
                _layer?.ShapePreviewCancel(id);
            _shapePreviewIds.Remove(pointerId);
            return;
        }
        _layer?.ShapePreviewCancel(pointerId);
    }

    /// <summary>
    /// 几何图形的原型样本：固定用设置里的笔宽，不跟接触尺寸（几何拖动的触点尺寸没有意义，
    /// 跟随接触尺寸模式会把图形画成 0.5px 的细线）。Ticks=0 → 不参与平滑与收锋。
    /// </summary>
    private InkSample MakeShapeSample(Point p)
    {
        float w = (float)Math.Clamp(_vm.StrokeWidth, 0.5, 64.0);
        return new InkSample((float)p.X, (float)p.Y, w,
            _vm.PenColor.R, _vm.PenColor.G, _vm.PenColor.B, _vm.PenColor.A, 0);
    }

    private void ClearShapePreviews()
    {
        _shapePreviewIds.Clear();
        _layer?.ShapePreviewClear();
    }

    /// <summary>
    /// 一条采样。笔宽 = 基准宽度 × 压感系数；软笔模式下再乘"速度→宽度"（Inkeys 的
    /// <c>StrokeWidthEstimator</c>）：慢写变粗、快写变细，配合收锋才是完整的软笔，
    /// 缺了它慢写就只有恒定粗细，看起来跟硬笔一样。
    /// </summary>
    private InkSample MakeSample(int pointerId, Point screenPx, float pressure,
        float contactWpx = 0, float contactHpx = 0)
    {
        float t = Math.Clamp(pressure, 0f, 1f);
        double baseWidth = _vm.StrokeWidth;
        if (_widthMode == 1)
            baseWidth = Math.Max(contactWpx, contactHpx);
        else if (_widthMode == 2)
            baseWidth = Math.Max(contactWpx, contactHpx) * _widthScale;
        double pressureFactor = 1.0 - _pressureInfluence + _pressureInfluence * (0.35 + 0.65 * t);
        double width = baseWidth * pressureFactor;
        // 优先用调用方给的**真实采样时刻**（RawInput 子帧回推），
        // 都没有才退化成"处理时刻"。QPC 时间戳：TickCount 只有 15.6ms 粒度，估不准速度。
        long ticks = _pendingSampleTicks != 0 ? _pendingSampleTicks : Stopwatch.GetTimestamp();
        // 速度→宽度已经下沉到 Ink.StrokeModeler（按模型输出点算，和位置同相位）。
        // 这里只保留"手施加的压力 / 接触尺寸"这一层，否则会叠加两次速度系数：
        // 慢写被乘 1.4×1.4、快写被乘 0.8×0.8，笔迹粗细会夸张到失真。
        _ = _widthState;   // 旧的 WPF 侧估计器保留字段，便于 A/B 时临时改回。
        float w = (float)Math.Clamp(width, 0.5, 64.0);
        return new InkSample((float)screenPx.X, (float)screenPx.Y, w, _vm.PenColor.R, _vm.PenColor.G, _vm.PenColor.B, _vm.PenColor.A, ticks);
    }

    // ---- 速度→宽度（Inkeys 的 StrokeWidthEstimator，SimulatedPressure 路径） ----

    /// <summary>参考速度（px/s）：到它时笔宽取最小值。Inkeys 用 500×DPI 缩放。</summary>
    private const double SimulatedExpectedSpeed = 500.0;

    /// <summary>慢写（速度 0）时的笔径比例。</summary>
    private const double SimulatedSlowScale = 1.4;

    /// <summary>快写（达到参考速度）时的笔径比例。</summary>
    private const double SimulatedFastScale = 0.8;

    /// <summary>每根触点/鼠标的笔宽跟随状态（按下建、抬起删）。</summary>
    private sealed class SimulatedWidth
    {
        public double Current;
        public long LastTicks;
        public double LastX, LastY;
    }

    private readonly Dictionary<int, SimulatedWidth> _widthState = new();

    /// <summary>
    /// 按输入速度调整笔径：慢写 1.4×、快写 0.8×，中间按 smoothstep 过渡。
    /// 跟随用一阶低通（时间常数 60ms），再做时间/空间双重限速，
    /// 保证相邻采样的半径差不至于让胶囊失去公切线（与 Inkeys 完全同一套常数）。
    /// </summary>
    private double ApplySimulatedWidth(int pointerId, double baseDiameter, double width,
        Point pos, long ticks)
    {
        if (!_widthState.TryGetValue(pointerId, out SimulatedWidth? state))
        {
            // 起笔保持基准宽度：第一帧没有可靠的速度信息。
            _widthState[pointerId] = new SimulatedWidth
            {
                Current = width, LastTicks = ticks, LastX = pos.X, LastY = pos.Y,
            };
            return width;
        }

        double dt = (ticks - state.LastTicks) / (double)Stopwatch.Frequency;
        if (dt < 0)
            dt = 0;
        double dx = pos.X - state.LastX, dy = pos.Y - state.LastY;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        // 同一批子帧、或同一时刻重复报点：没有可用速度，保持上一帧宽度。
        if (dt >= 0.0005)
        {
            double speed = dist / dt;
            double target = baseDiameter
                * (SimulatedSlowScale + (SimulatedFastScale - SimulatedSlowScale)
                   * SmoothStep01((float)(speed / SimulatedExpectedSpeed)));
            double alpha = Math.Clamp(1.0 - Math.Exp(-dt / 0.060), 0.02, 0.35);
            double desired = state.Current + (target - state.Current) * alpha;

            // 时间限速 3×基准笔径/秒，空间限速 0.35 半径/像素；取更严的一侧。
            double maxDeltaByTime = 0.5 * baseDiameter * 3.0 * dt;
            double maxDeltaByDistance = 0.35 * dist;
            double maxDelta = Math.Min(maxDeltaByTime, maxDeltaByDistance);
            state.Current += Math.Clamp(desired - state.Current, -maxDelta, maxDelta);
        }

        state.LastTicks = ticks;
        state.LastX = pos.X;
        state.LastY = pos.Y;
        return state.Current;
    }

    private static float SmoothStep01(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    // ================= 工具栏 =================

    private void OnModeMouse(object sender, RoutedEventArgs e) => SetAnnotating(false);

    private void OnModeAnnotate(object sender, RoutedEventArgs e) => SetAnnotating(true);

    private void OnToolPen(object sender, RoutedEventArgs e)
    {
        // ToggleButton 点击时自己会翻 IsChecked，而绑定是单向的（VM→UI）：
        // 这里强制勾回去，否则"点同一支笔打开菜单"会把按钮画成未选中。
        ToolPen.IsChecked = true;

        // 已经在笔模式（并且没开几何）：这一下是开关笔菜单，不重复切工具。
        bool penMenuClick = _vm.Tool == InkToolKind.Pen && _vm.ShapeTool == ShapeToolKind.None;

        // 选笔/橡皮等于退出几何，否则 ShapeTool 还留着，所有笔迹都会被当成图形拖动预览。
        if (_vm.ShapeTool != ShapeToolKind.None)
            SelectShapeTool(ShapeToolKind.None);

        if (penMenuClick)
        {
            PenMenu.IsOpen = !PenMenu.IsOpen;
            return;
        }

        // 绑定是单向的：点击后由 VM 统一决定两个 Toggle 的最终状态（不许两个都取消）。
        _vm.Tool = InkToolKind.Pen;
        HideEraserCursor(-1);
        PenMenu.IsOpen = false;
    }

    /// <summary>笔菜单关闭（点外面/Esc/再点一次「笔」）就把系统光标收回来。</summary>
    private void OnPenMenuClosed(object? sender, EventArgs e)
    {
        if (_systemCursor)
            ExitSystemCursor();
    }

    private void OnToolEraser(object sender, RoutedEventArgs e)
    {
        if (_vm.ShapeTool != ShapeToolKind.None)
            SelectShapeTool(ShapeToolKind.None);
        _vm.Tool = InkToolKind.Eraser;
    }

    private void OnTwoFingerModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbTwoFinger is null || StatusText is null)
            return;   // InitializeComponent 期间控件还没赋值

        TwoFingerMode mode = (TwoFingerMode)Math.Clamp(CmbTwoFinger.SelectedIndex, 0, 2);
        if (mode == _vm.TwoFingerMode)
            return;

        // 切换模式时把进行中的候选/手势收尾，避免状态残留。
        if (_gestureCandidate)
            CancelGestureCandidate(_gestureCandA);
        if (_gestureActive)
            FinishGesture(_gestureB);

        _vm.TwoFingerModeIndex = (int)mode;
        Log.Write($"[工具栏] 双指模式={TwoFingerName(mode)}");
        UpdateStatus();
    }

    private static string TwoFingerName(TwoFingerMode mode) => mode switch
    {
        TwoFingerMode.MultiWrite => "多指书写",
        TwoFingerMode.Gesture => "双指手势",
        _ => "自动手势",
    };

    private void OnToolPalm(object sender, RoutedEventArgs e)
    {
        _vm.PalmEraseEnabled = ToolPalm.IsChecked == true;
        if (!_vm.PalmEraseEnabled)
            _palmPointers.Clear();
        Log.Write($"[工具栏] 手掌擦={_vm.PalmEraseEnabled}");
        UpdateStatus();
    }

    private void OnSwatch(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex && ColorConverter.ConvertFromString(hex) is Color c)
        {
            // WPF 的 Color 只在这一处边界上转成工具层的 InkColor。
            _vm.PenColor = new InkColor(c.R, c.G, c.B, c.A);
            Log.Write($"[工具栏] 颜色 → {hex}");
        }
    }

    private void OnWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _vm.StrokeWidth = e.NewValue;
        if (!_uiReady)
            return;
        InkSettings.Width = _vm.StrokeWidth;
        InkSettings.Save();
        UpdateStatus();
    }

    private void OnShapeMenu(object sender, RoutedEventArgs e)
    {
        // 菜单已经开着就再点一次关掉，别叠出第二层。
        if (_shapeMenu is { IsOpen: true })
        {
            _shapeMenu.IsOpen = false;
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = ShapeButton,
            Placement = PlacementMode.Bottom,
        };
        _shapeMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_shapeMenu, menu))
                _shapeMenu = null;
            // 菜单关闭（选中/点外面/Esc）就把系统光标钉回去。
            if (_systemCursor)
                ExitSystemCursor();
        };

        // 一级是类别、二级是具体图形：立体图形那一堆棱柱/棱锥/棱台不再平铺成一条长菜单。
        foreach (var entry in ShapeBuilder.Catalog)
        {
            var parent = new MenuItem { Header = entry.Title };
            foreach (ShapeToolKind kind in entry.Items)
            {
                var item = new MenuItem { Header = ShapeBuilder.Label(kind), Icon = CreateShapeIcon(kind) };
                item.Click += (_, _) => SelectShapeTool(kind);
                parent.Items.Add(item);
            }
            menu.Items.Add(parent);
        }

        menu.Items.Add(new Separator());
        AddShapeMenuItem(menu, "退出几何", ShapeToolKind.None);
        menu.IsOpen = true;
    }

    private void AddShapeMenuItem(ContextMenu menu, string label, ShapeToolKind kind)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => SelectShapeTool(kind);
        menu.Items.Add(item);
    }

    /// <summary>
    /// 菜单图标：用同一个图形生成器在 20×20 的画布里画一遍缩略图 —— 纯矢量，
    /// 和实际画出来的形状永远一致，不用为每种图形单独维护一份 SVG。
    /// </summary>
    private static FrameworkElement CreateShapeIcon(ShapeToolKind kind)
    {
        var canvas = new Canvas { Width = 20, Height = 20, ClipToBounds = true };
        List<ShapePath> paths = ShapeBuilder.Build(kind, new ShapePoint(2, 18), new ShapePoint(18, 4));
        var solid = new SolidColorBrush(Color.FromArgb(0xD0, 0xE6, 0xE8, 0xEE));
        var faint = new SolidColorBrush(Color.FromArgb(0x80, 0xE6, 0xE8, 0xEE));

        foreach (ShapePath path in paths)
        {
            // WPF 的 PointCollection 要 System.Windows.Point：几何层不再依赖 WPF，
            // 所以这里做一次显式转换（boundary 越窄越好）。
            var pts = new PointCollection();
            foreach (ShapePoint p in path.Points)
                pts.Add(new Point(p.X, p.Y));
            if (path.Closed && path.Points.Count > 0)
                pts.Add(new Point(path.Points[0].X, path.Points[0].Y));

            canvas.Children.Add(new System.Windows.Shapes.Polyline
            {
                Points = pts,
                Stroke = path.Style == ShapeLineStyle.Solid ? solid : faint,
                StrokeThickness = path.WidthScale < 0.6f ? 0.7 : 1.1,
            });
        }
        return canvas;
    }

    private void SelectShapeTool(ShapeToolKind kind)
    {
        _shapeMenu?.IsOpen = false;
        _shapeMenu = null;

        // 菜单点击的按下/抬起可能落在弹层窗口上而没走 PointerUp，清掉误开的鼠标笔画。
        foreach (int mouseId in _mousePointers)
        {
            if (_strokeOfPointer.Remove(mouseId, out int staleStroke) && staleStroke != 0)
                _layer?.Cancel(staleStroke);
            _lastPointOf.Remove(mouseId);
            _shapeAnchors.Remove(mouseId);
        }
        _mouseDown.Clear();
        RawMouseInput.ResetButtons();

        _vm.ShapeTool = kind;
        SetShapeGrid(kind != ShapeToolKind.None);
        HideShapeLabels();
        if (kind == ShapeToolKind.None)
        {
            ClearShapePreviews();
            _shapeAnchors.Clear();
            return;
        }
        _vm.Tool = InkToolKind.Pen;
        _vm.Annotating = true;
        UpdateStatus();
    }

    /// <summary>几何菜单：按住起点拖到终点，松手直接生成对应图形（不做手写识别）。</summary>
    private void DrawShapeDrag(Point a, Point b, ShapeToolKind kind)
    {
        if (_layer is null)
            return;

        List<ShapePath> paths = ShapeBuilder.Build(kind,
            new ShapePoint(a.X, a.Y), new ShapePoint(b.X, b.Y));
        if (paths.Count == 0)
            return;

        InkSample prototype = MakeShapeSample(a);
        var samples = new List<InkSample>();
        ShapeBuilder.Flatten(paths, prototype, samples);
        if (samples.Count < 2)
            return;

        int id = ++_strokeSeq;
        _layer.Begin(id, samples[0], false);
        for (int i = 1; i < samples.Count; i++)
            _layer.Extend(id, samples[i]);
        _layer.End(id);

        // 端点吸附库：只收真实顶点，不要把零宽断笔点也算进去。
        foreach (ShapePath path in paths)
        {
            // 端点吸附库用的是 WPF Point（UI 层），几何层给的是 ShapePoint，这里转一次。
            RememberSnapPoints(new[]
            {
                new Point(path.Points[0].X, path.Points[0].Y),
                new Point(path.Points[^1].X, path.Points[^1].Y),
            });
        }

        Log.Write($"[几何] 菜单绘制 {kind}，子路径={paths.Count}，采样={samples.Count}");
    }

    private void OnEraserModeChanged(object sender, SelectionChangedEventArgs e)
    {
        _vm.EraserModeIndex = Math.Clamp(CmbEraserMode.SelectedIndex, 0, 2);
        InkSettings.EraserMode = _vm.EraserModeIndex;
        InkSettings.Save();
        Log.Write($"[工具栏] 橡皮模式={EraserName(_vm.EraserShape)}");
    }

    private static string EraserName(EraserShape shape) => shape switch
    {
        EraserShape.Circle => "圆形擦",
        EraserShape.Rect => "矩形擦",
        _ => "线擦",
    };

    internal void ApplyInkSettings()
    {
        _vm.StrokeWidth = InkSettings.Width;
        _widthMode = InkSettings.WidthMode;
        _widthScale = InkSettings.WidthScale;
        _pressureInfluence = InkSettings.PressureInfluence;
        _eraserAreaSize = InkSettings.EraserAreaSize;
        // 输入算法开关：改完立即生效（影响后续报文解码与触点合成）。
        RawHidTouch.OverflowMergeEnabled = InkSettings.OverflowMerge;
        if (_tracker is not null)
            _tracker.CidZeroAlgorithm = InkSettings.CidZeroAlgorithm;
        // AOT 核心有自己的一份 InkSettings 静态状态，必须显式让它重读文件。
        NativeCanvas.ReloadSettings();
        UpdateMouseMode();   // 多鼠标开关可能变了：立即在系统指针/软件光标之间切换
        UpdateStatus();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => _layer?.Undo();

    private void OnRedo(object sender, RoutedEventArgs e) => _layer?.Redo();

    private void OnClear(object sender, RoutedEventArgs e) => _layer?.Clear();

    /// <summary>
    /// 导出墨迹为 SVG。文件对话框是模态窗口，而墨迹层是独立置顶窗，会盖住对话框；
    /// 所以和打开设置时一样：先藏墨迹层、收回系统光标，关掉对话框再恢复。
    /// </summary>
    private void OnExportSvg(object sender, RoutedEventArgs e)
    {
        if (_layer is null)
            return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出墨迹为 SVG",
            Filter = "SVG 矢量图 (*.svg)|*.svg",
            DefaultExt = "svg",
            FileName = "墨迹.svg",
        };
        try
        {
            dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
        catch { /* 文档目录取不到就让对话框自己决定 */ }

        _settingsOpen = true;
        UnpinSystemCursor();
        _inkWindow?.SetVisible(false);
        Hide();
        try
        {
            if (dlg.ShowDialog(this) == true)
            {
                // 真正写文件在墨迹层的渲染线程里做（只有它持有笔画数据）。
                _layer.ExportSvg(dlg.FileName);
                Log.Write($"[工具栏] 导出 SVG → {dlg.FileName}");
            }
        }
        finally
        {
            _settingsOpen = false;
            Show();
            Topmost = true;
            _inkWindow?.SetVisible(true);
            RaiseWpfAboveInk();
            if (_vm.Annotating)
                PinSystemCursor();
        }
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        // DComp 墨迹窗口是独立置顶窗，会盖住 WPF 对话框；打开设置期间先藏起墨迹层。
        // 同时暂停原生路由：对话框是模态窗口，用真实系统光标操作，不能把点击当成落笔。
        _settingsOpen = true;
        UnpinSystemCursor();
        _inkWindow?.SetVisible(false);
        Hide();
        try
        {
            new SettingsWindow(this).ShowDialog();
        }
        finally
        {
            _settingsOpen = false;
            Show();
            Topmost = true;
            _inkWindow?.SetVisible(true);
            // 墨迹窗口刚 ShowWindow 会跑回 topmost 最前面，必须再把 WPF 这层压上去。
            RaiseWpfAboveInk();
            if (_vm.Annotating)
                PinSystemCursor();
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 右下/右上浮层的帧统计。口径是"真正上屏的帧"：没有脏区时渲染线程不 Present，
    /// 所以停笔后帧率会掉到 0 并标"空闲"，这是正常的。
    /// </summary>
    private void OnPerfTick(object? sender, EventArgs e)
    {
        if (PerfText is null)
            return;

        if (_layer is null)
        {
            PerfText.Text = "帧率：无墨迹层";
            return;
        }

        _layer.GetFrameStats(out long frames, out long busy, out long last);
        long now = Stopwatch.GetTimestamp();
        long dtTicks = _perfStamp == 0 ? 0 : now - _perfStamp;
        long dFrames = _perfStamp == 0 ? 0 : frames - _perfFrames;
        long dBusy = _perfStamp == 0 ? 0 : busy - _perfBusyTicks;
        _perfFrames = frames;
        _perfBusyTicks = busy;
        _perfStamp = now;

        double fps = dtTicks > 0 ? dFrames * (double)Stopwatch.Frequency / dtTicks : 0;
        string frameTime = dFrames > 0
            ? (dBusy * 1000.0 / Stopwatch.Frequency / dFrames).ToString("0.0")
            : "-";
        double lastMs = last * 1000.0 / Stopwatch.Frequency;
        string idle = dFrames > 0 ? "" : "（空闲）";

        // 输入延迟：输入线程→UI 线程这一段（宿主自己记的），以及 采样→墨水提交（原生层记的）。
        double ToMs(long t) => t * 1000.0 / Stopwatch.Frequency;
        string hop = _uiHopP50Ticks > 0
            ? $"{ToMs(_uiHopP50Ticks):0.0}/{ToMs(_uiHopP95Ticks):0.0}ms"
            : "-";
        _layer.GetLatencyStats(out long latP50, out long latP95, out _);
        string inkLat = latP50 > 0 ? $"{ToMs(latP50):0.0}/{ToMs(latP95):0.0}ms" : "-";

        // DWM 自己的合成/刷新节拍：合成速率掉到 30 还是显示本身就是 30，一眼能分开。
        string dwm = "-";
        if (_hwnd != IntPtr.Zero)
        {
            var ti = new DWM_TIMING_INFO { cbSize = (uint)Marshal.SizeOf<DWM_TIMING_INFO>() };
            if (DwmGetCompositionTimingInfo(_hwnd, ref ti) == 0)
            {
                double Rate(DWM_RATE r) => r.Denominator == 0 ? 0 : (double)r.Numerator / r.Denominator;
                dwm = $"合成 {Rate(ti.rateCompose):0}Hz/刷新 {Rate(ti.rateRefresh):0}Hz";
            }
        }

        // 渲染线程"等上一帧被 DWM 合成"的耗时：它直接等于实际帧周期的下限。
        _layer.GetSyncStats(out long syncP50, out long syncP95);
        string sync = syncP50 > 0 ? $"{ToMs(syncP50):0.0}/{ToMs(syncP95):0.0}ms" : "-";

        PerfText.Text = $"帧率 {fps:0.0}fps{idle} · 帧时间 {frameTime}ms · 最近 {lastMs:0.0}ms"
            + $" · 上限 {InkSettings.MaxFps}fps · DWM {dwm}\n"
            + $"输入 {hop} · 墨迹 {inkLat} · 等合成 {sync}（P50/P95） · 接触 {_strokeOfPointer.Count}";
    }

    private void UpdateStatus()
    {
        if (StatusText is null)
            return;   // InitializeComponent 期间控件还没赋值

        string backend = _layer?.BackendName ?? "尚未初始化";

        // 实验渲染开关只对 ULW 回退层生效；DComp 后端始终是 D2D。调试浮层里把这条说清楚。
        bool ulwGpuLayer = _layer is NativeLayer { IsD2DUlw: true } or DCompInkLayer { IsUlwGpu: true };
        if (InkSettings.D3DRender)
        {
            if (ulwGpuLayer)
                backend += " · 纯 D3D11 渲染";
            else if (IsDCompLayer)
                backend += " · 纯 D3D11 设置未生效（DComp 只能用 D2D）";
        }

        string dcomp = IsDCompLayer
            ? "DComp：启用成功"
            : "DComp：未启用" + (string.IsNullOrEmpty(_backendReason) ? "" : $"（{_backendReason}）");

        string gpu = _layer switch
        {
            NativeLayer { IsD2DUlw: true, IsHardwareGpu: true } =>
                InkSettings.D3DRender ? "GPU：是（纯 D3D11 渲染 + ULW 脏区提交）" : "GPU：是（D2D 渲染 + ULW 脏区提交）",
            NativeLayer { IsD2DUlw: true } =>
                InkSettings.D3DRender ? "GPU：否（D3D11/WARP 软件光栅 + ULW）" : "GPU：否（D2D/WARP 软件光栅 + ULW）",
            NativeLayer { IsHardwareGpu: true } => "GPU：是（纯 GPU：硬件 D3D11 + D2D）",
            NativeLayer => "GPU：否（WARP 软件光栅）",
            DCompInkLayer { IsUlwGpu: true, IsHardwareGpu: true } =>
                InkSettings.D3DRender ? "GPU：是（纯 D3D11 渲染 + ULW 脏区提交）" : "GPU：是（D2D 渲染 + ULW 脏区提交）",
            DCompInkLayer { IsUlwGpu: true } =>
                InkSettings.D3DRender ? "GPU：否（D3D11/WARP 软件光栅 + ULW）" : "GPU：否（D2D/WARP 软件光栅 + ULW）",
            DCompInkLayer { IsHardwareGpu: true } => "GPU：是（纯 GPU：硬件 D3D11 + D2D）",
            DCompInkLayer => "GPU：否（WARP 软件光栅）",
            _ => "GPU：—",
        };

        // 显示"收到的报文数"：一眼看出触摸有没有数据进来。
        string touch = _touchRawOk
            ? $"笔/手指：RawInput（HID 设备 {_touchDeviceCount}，帧 {_rawWmInputCount}）"
            : "笔/手指：RawInput 未启用";
        string mouseMode = InkSettings.MultiMouse
            ? (_softwareCursors ? $"多鼠标·软件光标（{RawMouseInput.DeviceCount} 只）" : "单鼠标·系统指针")
            : "系统指针（多鼠标支持已关）";
        string mouse = _mouseRawOk ? $"鼠标 RawInput：已启用（RAWMOUSE · {mouseMode}）" : "鼠标 RawInput：未启用";

        string hint = _vm.Annotating ? "批注模式（可落笔）" : "鼠标模式（点击穿透）";
        string gestures = $"手掌擦={(_vm.PalmEraseEnabled ? "开" : "关")} 双指={TwoFingerName(_vm.TwoFingerMode)}";

        _vm.StatusText = $"后端：{backend}\n{dcomp}\n{gpu}\n{touch}\n{mouse}\n{hint} · {gestures}";
    }
}
