using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TouchSuite.Ink;

/// <summary>
/// 上层 WPF 窗口：工具栏 + 输入 + 模式切换。
///
/// <para>层次是靠两个窗口的 HWND 顺序实现的（不是同一窗口叠两层）：底层是 <see cref="InkSurfaceWindow"/>
/// 承载 DComp 墨迹，本窗口置顶并铺满整屏，批注模式下它就是输入目标；鼠标模式给本窗口加上
/// WS_EX_TRANSPARENT，点击就穿到桌面去。</para>
/// </summary>
public partial class MainWindow : Window
{
    private const int HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    private InkSurfaceWindow? _inkWindow;
    private IInkLayer? _layer;

    private InkToolKind _tool = InkToolKind.Pen;
    private Color _color = Color.FromRgb(0xE2, 0x3D, 0x3D);
    private double _width = 6;
    private int _widthMode;
    private double _widthScale = 2.5;
    private double _pressureInfluence;
    private bool _eraserAreaMode;
    private InkShapeKind _shapeTool;
    private readonly Dictionary<int, Point> _shapeAnchors = new();
    private ContextMenu _shapeMenu;
    private double _eraserAreaSize = 40;
    private float _lastContactW;
    private float _lastContactH;
    private bool _annotating;

    private const int MousePointerId = 0;

    /// <summary>
    /// 同一次物理点击的去抖窗口：触摸会同时产生 Stylus 与 Touch 两条通道，
    /// 还可能被 WPF 再提升成一份鼠标事件 —— 三者都算"一次点击"。
    /// </summary>
    private static readonly long TapDedupeTicks = Stopwatch.Frequency / 4;   // 250ms

    private long _lastToolbarTapStamp;
    private object? _lastToolbarTapTarget;
    private long _menuOpenedStamp;

    // 正在拖动的滑块（触摸/触笔没有 WPF 的 Thumb 拖拽，只能自己跟手）
    private Slider? _sliderDragTarget;
    private int _sliderDragChannel;   // 0=无 1=触笔 2=触摸
    private int _sliderDragId;

    private int _strokeSeq;

    // ---- 输入源（工具栏下拉框） ----
    private const int WM_INPUT = 0x00FF;

    /// <summary>WM_POINTER 的 pointerId 加这个偏移当笔画键，避免与 RawInput 的 StableId 撞键。</summary>
    private const uint PointerIdBase = 100000;

    private InkInputMode _mode = InkInputMode.RawHid;

    /// <summary>WPF 的 Stylus/Touch 通道是否放行。非 WPF 模式下这两条通道必须门掉，否则会被提升重复落笔。</summary>
    private bool _wpfChannelActive;
    private bool _rawMouseRegistered;
    private bool _rawMouseDown;
    private int _lastCommittedStrokeId;
    private long _lastCommittedTicks;
    private DispatcherTimer? _rawMouseWatch;

    private IntPtr _hwnd;
    private HwndSource? _hwndSrc;
    private HwndSourceHook? _wndProcHook;    // 必须存字段，否则委托被 GC 后回调悬空
    private ContactTracker? _tracker;

    private readonly List<ContactTracker.ContactEvent> _events = new();
    private string _rawInfo = "";
    private string _pointerInfo = "";
    private int _rawActiveCount;
    private int _pointerActiveCount;
    private int _gateDroppedStylus;
    private int _gateDroppedMouse;
    private long _pointerFrames;

    // ---- 手掌擦 / 双指手势 ----
    private bool _palmEnabled = true;
    private bool _gestureEnabled = true;
    private bool _multiWritingEnabled;
    private const float PalmMinSizePx = 24f;
    private readonly HashSet<int> _palmPointers = new();
    private readonly HashSet<int> _gestureIgnore = new();
    private bool _gestureActive;
    private int _gestureA, _gestureB;
    private readonly Dictionary<int, Point> _gestureCurrent = new();
    private readonly Dictionary<int, Point> _gestureLast = new();

    // 虚拟屏范围 + 墨迹层范围（层只铺主屏，RawInput 坐标按虚拟屏换算后裁剪进来）
    private int _vx, _vy, _vw, _vh, _layerW, _layerH;

    // 探针计数（--inputprobe 用）
    private int _probeFrames, _probeSubReports, _probeContacts;
    private int _rawWmInputCount;             // WM_INPUT 消息总数（不管解没解出来），用来区分"没来"与"来了解不出"
    private Stopwatch? _probeWatch;

    /// <summary>
    /// 本次要用的采样时间戳（QPC）。0 = 用当前时刻。
    /// <para>一条消息里带回多个历史子帧时，它们必须是<b>不同</b>的时间戳；否则
    /// <see cref="StrokeModeler.Update"/> 会因 dt&lt;=0 直接跳过建模，那些点退化成未平滑的原始点，
    /// 笔画出现折角、速度估计失真，快写/转圈时就会"一顿一甩"。WM_POINTER 用系统给的
    /// <c>POINTER_INFO.PerformanceCount</c>，RawInput 按子帧数把消息间隔回推分摊。</para>
    /// </summary>
    private long _pendingSampleTicks;

    /// <summary>上一批 RawInput 消息到达的时刻（用来把一次批量里的多个子帧还原成时间正序）。</summary>
    private long _lastRawBatchTicks;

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

    /// <summary>同时在场的触笔指针数（>0 时鼠标事件忽略，避免同一根手指画两遍）。</summary>
    private int _stylusActiveCount;

    /// <summary>见过触笔通道后就不再走 Touch 通道 —— 触摸会被 WPF 提升成 Stylus，两边都收会重复落笔。</summary>
    private bool _sawStylus;

    private int _histLogged;

    public MainWindow()
    {
        InkSettings.Load();
        _width = InkSettings.Width;
        _widthMode = InkSettings.WidthMode;
        _widthScale = InkSettings.WidthScale;
        _pressureInfluence = InkSettings.PressureInfluence;
        InitializeComponent();
        _eraserAreaSize = InkSettings.EraserAreaSize;
        CmbEraserMode.SelectedIndex = Math.Clamp(InkSettings.EraserMode, 0, 1);
        _eraserAreaMode = CmbEraserMode.SelectedIndex == 1;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>
    /// 句柄与 HwndSource 在这里取（不是 Loaded）：WPF 官方建议的时机，保证早于第一次输入。
    /// hook 用来收 WM_INPUT（RawInput）与 WM_POINTER*。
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
        _tracker = new ContactTracker(_layerW, _layerH);

        Log.Write($"[输入] 句柄=0x{_hwnd.ToInt64():X} hook={(_hwndSrc is not null)} "
                + $"虚拟屏=({_vx},{_vy},{_vw},{_vh}) 墨迹层={_layerW}x{_layerH}");

        if (App.StartupInput != InkInputMode.Wpf)
            SwitchInputSource(App.StartupInput);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (App.InputProbe)
        {
            RunInputProbe();
            return;
        }

        _inkWindow = new InkSurfaceWindow();

        DCompInkLayer? dcomp = null;
        if (!InkSettings.DComp)
        {
            Log.Write("设置：DComp 已关闭 → 不创建墨迹层，直接用 WPF 层");
        }
        else if (_inkWindow.Handle != IntPtr.Zero)
        {
            dcomp = new DCompInkLayer(_inkWindow.Handle, _inkWindow.X, _inkWindow.Y,
                _inkWindow.Width, _inkWindow.Height);
            Log.Write("准备初始化 DComp 墨迹层……");
            if (dcomp.Initialize())
            {
                _layer = dcomp;
                Log.Write($"墨迹层后端 = {dcomp.BackendName}");
            }
            else
            {
                Log.Write($"DComp 初始化失败：{dcomp.LastError} → 回退 WPF 层");
            }
        }
        else
        {
            Log.Write("底层墨迹窗口创建失败 → 回退 WPF 层");
        }

        if (_layer is null)
        {
            string reason = dcomp?.LastError
                ?? (InkSettings.DComp ? "底层窗口创建失败" : "设置里关掉了 DComp");
            dcomp?.Dispose();
            _inkWindow.Dispose();
            _inkWindow = null;
            var wpf = new WpfInkLayer(FallbackCanvas) { LastError = reason };
            wpf.Initialize();
            _layer = wpf;
            Log.Write($"墨迹层后端 = {wpf.BackendName}");
        }

        SetAnnotating(true);

        if (App.SelfTest)
            RunSelfTest();
    }

    /// <summary>自检：推一条正弦测试笔画，2.5 秒后自动退出（用于验证 DComp 画没画出来）。</summary>
    private void RunSelfTest()
    {
        if (_layer is null)
            return;

        int id = ++_strokeSeq;
        _layer.Begin(id, new InkSample(300, 300, 9, 26, 111, 235, 255));
        for (int i = 0; i < 60; i++)
        {
            float x = 300 + i * 12f;
            float y = 300 + 80f * MathF.Sin(i / 8f);
            _layer.Extend(id, new InkSample(x, y, 4 + (i % 5), 26, 111, 235, 255));
        }
        _layer.End(id);
        Log.Write("[自检] 已推入测试笔画");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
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
        RawHidTouch.Unregister();
        RawMouseInput.Unregister();
        _layer?.Dispose();
        _inkWindow?.Dispose();
        Log.Write("MainWindow 已关闭");
    }

    // ================= 输入源：RawInput / WM_POINTER =================

    /// <summary>WM_INPUT 与 WM_POINTER* 都在这里收（hook 委托已存字段，不会被 GC）。</summary>
    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_INPUT:
                _rawWmInputCount++;
                if (_annotating && _mode is InkInputMode.RawHid or InkInputMode.Combo)
                {
                    // 鼠标用系统预解析的 RAWMOUSE；不是鼠标再交给触摸 HID 自解析。
                    if (RawMouseInput.TryRead(lParam, out RawMouseInput.Event mouse, out _))
                    {
                        OnRawMouse(mouse);
                    }
                    else
                    {
                        OnRawInput(lParam);
                    }
                }
                break;

            case PointerTouchFrame.WM_POINTERDOWN:
            case PointerTouchFrame.WM_POINTERUPDATE:
            case PointerTouchFrame.WM_POINTERUP:
                if (_annotating && _mode is InkInputMode.WmPointer or InkInputMode.Combo)
                    OnPointerMessage(wParam);
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// RawInput 一帧：一条 WM_INPUT 里可能带**多份子报文**（等于多份历史采样），
    /// 逐份按"一帧"回放，绝不合并取最后一条（Android 端踩过这个坑）。
    /// </summary>
    private void OnRawMouse(RawMouseInput.Event mouse)
    {
        if (!_annotating || _shapeMenu is { IsOpen: true })
            return;
            return;

        // 触摸被系统提升成鼠标时，Raw HID 触摸与 RawMouse 会同时上报同一根手指；
        // 手势进行中或已有触摸手指时，鼠标通道不得再建/续笔画。
        if (_gestureActive || _strokeOfPointer.Keys.Any(k => k != MousePointerId))
            return;

        var screen = new Point(mouse.X, mouse.Y);
        Point local = PointFromScreen(screen);
        if (local.X < 0 || local.Y < 0 || local.X > ActualWidth || local.Y > ActualHeight)
            return;
        var hit = InputHitTest(local) as DependencyObject;
        if (IsOnToolbar(hit))
            return;

        bool down = mouse.Down || (mouse.LeftDown && !_rawMouseDown);
        bool up = mouse.Up || (!mouse.LeftDown && _rawMouseDown);
        if (down)
        {
            _rawMouseDown = true;
            PointerDown(MousePointerId, screen, 1f);
            StartRawMouseWatch();
        }
        else if (up)
        {
            _rawMouseDown = false;
            PointerUp(MousePointerId);
            StopRawMouseWatch();
        }
        else if (mouse.Move && _rawMouseDown)
        {
            PointerMove(MousePointerId, screen, 1f);
        }
    }

    private void StartRawMouseWatch()
    {
        if (_rawMouseWatch is null)
        {
            _rawMouseWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _rawMouseWatch.Tick += (_, _) =>
            {
                if (!_rawMouseDown || RawMouseInput.IsLeftButtonDown)
                    return;
                _rawMouseDown = false;
                PointerUp(MousePointerId);
                StopRawMouseWatch();
            };
        }
        _rawMouseWatch.Start();
    }

    private void StopRawMouseWatch() => _rawMouseWatch?.Stop();

    private void OnRawInput(IntPtr lParam)
    {
        if (!RawHidTouch.TryReadFrames(lParam, out List<RawHidTouch.RawFrame> frames) || frames.Count == 0)
        {
            TryRescanForDevice();
            return;
        }

        _probeFrames++;
        _probeSubReports += frames.Count;

        var ins = new List<ContactTracker.TrackIn>();

        // 一批 WM_INPUT 里可能挤着多个子帧（等于多份历史采样）。它们的真实采样时刻是均匀分布的，
        // 只是"到得晚"。按子帧数把本批的消息间隔均摊回去，让模型看到的时间轴保持真实
        // —— 否则同一批所有子帧共用"处理时刻"，dt≈0 的点会被模型直接跳过（退化成未平滑点）。
        long batchNow = Stopwatch.GetTimestamp();
        long span = _lastRawBatchTicks == 0 ? 0 : batchNow - _lastRawBatchTicks;
        _lastRawBatchTicks = batchNow;
        if (span < 0 || span > Stopwatch.Frequency / 4)
            span = 0;                                  // 停很久/时钟异常：不猜，交给模型自己判断
        int subCount = frames.Count;

        for (int f = 0; f < frames.Count; f++)
        {
            RawHidTouch.RawFrame frame = frames[f];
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
                    Log.Write($"[RawInput明细] 子帧{frame.SubIndex}/{frame.SubCount} 槽={c.Link} CID={c.ContactId} "
                            + $"按下={c.Down} 原始({c.XLogical}/{c.XLogMax}, {c.YLogical}/{c.YLogMax}) "
                            + $"→ px=({t.X:0.#},{t.Y:0.#}) 尺寸={t.W:0.#}x{t.H:0.#} 压感={t.Pressure01:0.###}");
                }
            }

            // 最后一个子帧就是"现在"，更早的按均摊间隔往前推
            _pendingSampleTicks = subCount <= 1
                ? batchNow
                : batchNow - (subCount - 1 - f) * span / subCount;

            _tracker!.Sync(ins, frame.CountZero, _events);
            FeedEvents();
        }
        _pendingSampleTicks = 0;

        _rawActiveCount = _tracker!.ActiveCount;
        if (_probeFrames % 240 == 0)
        {
            _rawInfo = $"HID 0x0D RIDEV_INPUTSINK 消息={_probeFrames} {_tracker.Describe()}";
            UpdateStatus();
        }
    }

    /// <summary>
    /// 报文里的设备不在表里（例如启动后才出现的 user32 合成指针设备）→ 限流重扫把设备补进表。
    /// 不重扫的话这批报文会被静默丢掉，而"启动后就出现的设备"会一直收不到。
    /// </summary>
    private void TryRescanForDevice()
    {
        if (RawHidTouch.LastUnknownDevice == IntPtr.Zero || !RawHidTouch.TryBeginAutoRescan())
            return;
        IntPtr unknown = RawHidTouch.LastUnknownDevice;
        RawHidTouch.LastUnknownDevice = IntPtr.Zero;
        List<RawHidTouch.HidDeviceInfo> devices = RawHidTouch.Scan();
        Log.Write($"[RawInput] 未登记设备 0x{unknown.ToInt64():X} → 重扫，设备数={devices.Count}");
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
        if (!_annotating || _layer is null)
            return;

        foreach (ContactTracker.ContactEvent e in _events)
        {
            var p = new Point(e.X, e.Y);

            // 手势余波：pair 已抬起但还有手指按着时，不画也不重新起手，等全部抬起。
            if (_gestureIgnore.Contains(e.StableId))
            {
                if (e.Kind == ContactTracker.Kind.Up)
                    _gestureIgnore.Remove(e.StableId);
                continue;
            }

            // 手掌：接触面积超过阈值时当成手掌，直接擦除，不建笔画。
            if (_palmEnabled && e.W >= PalmMinSizePx && e.H >= PalmMinSizePx)
            {
                HandlePalm(e, p);
                continue;
            }

            if (_gestureEnabled && !_multiWritingEnabled)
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

                if (e.Kind == ContactTracker.Kind.Down && TryStartGesture(e.StableId, p))
                    continue;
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
                break;
            case ContactTracker.Kind.Move:
                if (_palmPointers.Contains(e.StableId))
                {
                    _lastPointOf[e.StableId] = p;
                    _layer!.Erase((float)p.X, (float)p.Y, radius);
                }
                break;
            case ContactTracker.Kind.Up:
                _palmPointers.Remove(e.StableId);
                _lastPointOf.Remove(e.StableId);
                break;
        }
    }

    /// <summary>第二根非手掌手指落下：取消两指已画的湿墨，进入双指平移/缩放/旋转。</summary>
    private bool TryStartGesture(int id, Point p)
    {
        if (_shapeTool != InkShapeKind.None)
            return false;
        if (_multiWritingEnabled)
            return false;
        int other = 0;
        foreach (int candidate in _strokeOfPointer.Keys)
        {
            // 鼠标通道（MousePointerId=0）不能当手势手指：触摸被提升成鼠标时会混进来。
            if (candidate == id || candidate == MousePointerId
                || _palmPointers.Contains(candidate) || !_lastPointOf.ContainsKey(candidate))
                continue;
            other = candidate;
            break;
        }
        if (other == 0)
            return false;

        Point otherPoint = _lastPointOf[other];
        CancelPointerStroke(other);
        CancelPointerStroke(id);
        // 同时按下时两根手指的 Begin 可能落在不同事件里，按 ID 取消会漏；直接清空所有湿墨与映射。
        _layer?.CancelAllActive();
        // 两指同时按下时第一指可能已经抬手提交，CancelAllActive 只清在途笔画；
        // 把刚刚提交的那一笔也撤掉，避免第一指墨迹留在画布上。
        if (_lastCommittedStrokeId != 0 && Environment.TickCount64 - _lastCommittedTicks < 800)
        {
            _layer?.RemoveStroke(_lastCommittedStrokeId);
            _lastCommittedStrokeId = 0;
        }
        _strokeOfPointer.Clear();
        _lastPointOf.Clear();
        ClearStrokeTracking();
        _palmPointers.Clear();

        _gestureActive = true;
        _gestureA = other;
        _gestureB = id;
        _gestureCurrent.Clear();
        _gestureCurrent[other] = otherPoint;
        _gestureCurrent[id] = p;
        _gestureLast.Clear();
        _gestureLast[other] = otherPoint;
        _gestureLast[id] = p;
        Log.Write($"[手势] 开始 A={other}({otherPoint.X:0.#},{otherPoint.Y:0.#}) B={id}({p.X:0.#},{p.Y:0.#})");
        return true;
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
        _layer!.Transform(new Matrix(m11, m12, m21, m22, ox, oy));

        _gestureLast[_gestureA] = a;
        _gestureLast[_gestureB] = b;
    }

    private void FinishGesture(int lifted)
    {
        int remaining = lifted == _gestureA ? _gestureB : _gestureA;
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
    /// WM_POINTER：用帧 API 一次读全该帧所有触点。历史采样（historyCount&gt;1）按 API 返回顺序逐帧回放；
    /// 处理完整帧后必须 SkipPointerFrameMessages，否则同一帧会被派发 N 次。
    /// </summary>
    private void OnPointerMessage(IntPtr wParam)
    {
        uint pid = PointerTouchFrame.GetPointerId(wParam);
        if (!PointerTouchFrame.TryReadFrame(pid, out List<PointerTouchFrame.PointerContact> contacts,
                out bool isTouch, out int err))
        {
            if (err != 0)
                Log.Write($"[POINTER] 读帧失败 pointerId={pid} Win32={err}"
                        + (err == 5 ? "（hook 挂错窗口）" : err == 232 ? "（帧已被消费）" : ""));
            return;
        }
        if (!isTouch)
            return;

        _probeFrames++;
        _probeContacts += contacts.Count;
        _pointerFrames++;

        if (contacts.Count > 0 && contacts[0].HistoryCount > 1 &&
            PointerTouchFrame.TryReadFrameHistory(pid, out List<List<PointerTouchFrame.PointerContact>> history, out _))
        {
            if (_pointerFrames <= 3)
                Log.Write($"[POINTER] historyCount={contacts[0].HistoryCount} → 历史帧 {history.Count} 条，"
                        + $"各帧首点X=[{string.Join(",", history.ConvertAll(f => f.Count > 0 ? f[0].Xpx.ToString() : "-"))}]"
                        + "（实测新的在前，所以倒序回放）");
            _probeSubReports += history.Count;
            // 实测 GetPointerFrameTouchInfoHistory 返回的是「新的在前」（注入递增 440→800，数组里是 800→440）。
            // 必须倒序回放才是时间正序，否则笔画会被画反、笔尖退回到上一采样。
            for (int i = history.Count - 1; i >= 0; i--)
                ApplyPointerFrame(history[i]);
        }
        else
        {
            ApplyPointerFrame(contacts);
        }

        PointerTouchFrame.SkipFrame(pid);
        _pointerActiveCount = _strokeOfPointer.Keys.Count(k => k >= PointerIdBase);
        _pointerInfo = $"GetPointerFrameTouchInfo 帧 API（PT_TOUCH 帧={_pointerFrames}，末帧 {contacts.Count} 点）";
        if (_pointerFrames % 240 == 0)
            UpdateStatus();
    }

    private void ApplyPointerFrame(List<PointerTouchFrame.PointerContact> frame)
    {
        if (!_annotating || _layer is null)
            return;

        // 同一帧的所有触点是同一时刻采样的：统一用系统给的真实采样时刻（POINTER_INFO.PerformanceCount，
        // 与 Stopwatch 同源）。这样即使这条消息在 UI 线程排了 20ms，模型看到的间隔仍然是真的。
        long saved = _pendingSampleTicks;
        for (int i = 0; i < frame.Count; i++)
        {
            if (frame[i].PerformanceCount == 0)
                continue;
            _pendingSampleTicks = (long)frame[i].PerformanceCount;
            break;
        }

        foreach (PointerTouchFrame.PointerContact c in frame)
        {
            int id = (int)(PointerIdBase + c.PointerId);
            var p = new Point(Math.Clamp(c.Xpx, 0, _layerW - 1), Math.Clamp(c.Ypx, 0, _layerH - 1));
            float w = c.Contact.IsValid ? c.Contact.Width : 0;
            float h = c.Contact.IsValid ? c.Contact.Height : 0;
            float pressure = c.Pressure1024 / 1024f;

            if (c.InContact)
            {
                if (!_strokeOfPointer.ContainsKey(id))
                    PointerDown(id, p, pressure, w, h);
                else
                    PointerMove(id, p, pressure, w, h);
            }
            else
            {
                PointerUp(id);
            }
        }

        _pendingSampleTicks = saved;
    }

    /// <summary>工具栏上的「输入源」按钮：展开/收起 Popup 面板。</summary>
    private void OnInputSourceToggle(object sender, RoutedEventArgs e)
    {
        if (InputSourceMenu.IsOpen)
        {
            // 同一次触摸可能把 Click 送到这里两次（Stylus / Touch 两条通道，或手动派发 + 提升出来的鼠标）。
            // 刚打开就又被要求关闭 = 重复派发，忽略；不然就是"闪一下就没了"。
            if (Stopwatch.GetTimestamp() - _menuOpenedStamp < TapDedupeTicks)
                return;
            CloseInputSourceMenu();
            return;
        }
        InputSourceMenu.IsOpen = true;
        InputSourceButton.IsChecked = true;
        _menuOpenedStamp = Stopwatch.GetTimestamp();
    }

    /// <summary>下拉面板里选一项：收起面板再切源。</summary>
    private void OnInputSourcePicked(object sender, RoutedEventArgs e)
    {
        CloseInputSourceMenu();
        if (sender is not FrameworkElement item || item.Tag is not string tag || !int.TryParse(tag, out int index))
            return;
        var requested = (InkInputMode)Math.Clamp(index, 0, 3);
        if (requested == _mode)
            return;
        Log.Write($"[输入源] 选定 {InkInputModes.Label(requested)}");
        SwitchInputSource(requested);
    }

    /// <summary>收起下拉面板；返回"刚才是否展开着"。</summary>
    private bool CloseInputSourceMenu()
    {
        if (!InputSourceMenu.IsOpen)
            return false;
        InputSourceMenu.IsOpen = false;
        InputSourceButton.IsChecked = false;
        return true;
    }

    /// <summary>
    /// 切源：先把在场笔画全部 End（否则会留下永远不结束的笔画），再拆旧源、启新源；
    /// 新源启用失败则记日志并把下拉框打回 WPF（不静默失败）。
    /// </summary>
    private void SwitchInputSource(InkInputMode mode)
    {
        foreach (int sid in _strokeOfPointer.Values)
        {
            if (sid != 0)
                _layer?.End(sid);
        }
        _strokeOfPointer.Clear();
        _tracker?.Reset();
        _rawActiveCount = 0;
        _pointerActiveCount = 0;
        StopRawMouseWatch();
        _rawMouseDown = false;

        if (_mode is InkInputMode.RawHid or InkInputMode.Combo)
        {
            RawHidTouch.Unregister();
            RawMouseInput.Unregister();
            _rawMouseRegistered = false;
        }
        _rawInfo = "";
        _pointerInfo = "";

        string err = "";
        if (mode is InkInputMode.RawHid or InkInputMode.Combo)
        {
            if (_hwnd == IntPtr.Zero)
            {
                err = "窗口句柄为空";
            }
            else if (RawHidTouch.Register(_hwnd, out int win32Error))
            {
                List<RawHidTouch.HidDeviceInfo> devices = RawHidTouch.Scan();
                _rawInfo = $"HID 0x0D RIDEV_INPUTSINK 设备 {devices.Count}" + (_rawMouseRegistered ? " + 鼠标 RAWMOUSE" : "");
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

                if (RawMouseInput.Register(_hwnd, out int mouseError))
                {
                    _rawMouseRegistered = true;
                    Log.Write("[输入源] 鼠标 RawInput 预解析注册成功（RAWMOUSE）");
                }
                else
                {
                    _rawMouseRegistered = false;
                    Log.Write($"[输入源] 鼠标 RawInput 注册失败 err={mouseError}，鼠标仍走 WPF 事件");
                }
            }
            else
            {
                err = $"RawInput 注册失败 err={win32Error}";
            }
        }

        if (err.Length > 0)
        {
            Log.Write($"[输入源] 启用失败：{err} → 回退 WPF 事件");
            mode = InkInputMode.Wpf;
            _rawInfo = "";
            RawMouseInput.Unregister();
            _rawMouseRegistered = false;
        }

        _mode = mode;
        _wpfChannelActive = mode == InkInputMode.Wpf;
        if (_wpfChannelActive)
            _sawStylus = false;

        InputSourceButton.Content = InkInputModes.Label(mode);

        Log.Write($"[输入源] 切换到 {InkInputModes.Label(mode)}：{InkInputModes.ApiName(mode, _rawInfo, _pointerInfo)}");
        UpdateStatus();
    }

    // ================= 输入探针（--inputprobe） =================

    /// <summary>只测不画：注册 → 打设备清单 → 收 5 秒报文 → 打帧/子报文/触点直方图 → 退出。</summary>
    private void RunInputProbe()
    {
        InkInputMode mode = App.StartupInput == InkInputMode.Wpf ? InkInputMode.RawHid : App.StartupInput;
        Log.Write($"[探针] 输入源={InkInputModes.Label(mode)}，开始收集 10 秒（请在这 10 秒内触摸屏幕）……");
        SetAnnotating(true);            // hook 里的输入处理受这个门控（探针也要收报文）
        SwitchInputSource(mode);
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
        return $"[探针] 结果 输入源={InkInputModes.Label(_mode)} "
             + $"WM_INPUT总数={_rawWmInputCount}（解出消息={_probeFrames} 子报文={_probeSubReports} 触点={_probeContacts}，"
             + $"{_probeFrames / sec:0.#} 消息/秒，{_probeContacts / sec:0.#} 点/秒） "
             + $"门丢弃 Stylus={_gateDroppedStylus} Mouse={_gateDroppedMouse} "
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
        _annotating = on;
        ModeMouse.IsChecked = !on;
        ModeAnnotate.IsChecked = on;
        CloseInputSourceMenu();

        InputSurface.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _inkWindow?.SetVisible(on);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            // 两个窗口都是 topmost，靠 SetWindowPos 明确把 WPF 这层压到墨迹层上面
            Win32.SetWindowPos(hwnd, new IntPtr(HWND_TOPMOST), 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
        }

        Log.Write($"[模式] 批注={on} 落笔区={(on ? "显示" : "收起")} 墨迹窗口={(on ? "显示" : "隐藏")}");
        UpdateStatus();
    }

    // ================= 落笔（鼠标 / 触笔） =================

    /// <summary>
    /// 触摸/触笔刚被我们直接派发过点击时，WPF 还会把同一次接触"提升"成一份鼠标事件；
    /// 若它再落到按钮上就是点两下（下拉框闪一下就消失）。这里把提升出来的那一份吞掉。
    /// 真鼠标的 <c>StylusDevice</c> 为 null，不受影响。
    /// </summary>
    private void OnPreviewPromotedMouse(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice is not null &&
            Stopwatch.GetTimestamp() - _lastToolbarTapStamp < TapDedupeTicks)
            e.Handled = true;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        bool onToolbar = IsOnToolbar(e.OriginalSource);
        Log.Write($"[鼠标] 按下 pos=({e.GetPosition(this).X:0.#},{e.GetPosition(this).Y:0.#}) 按钮={e.ChangedButton} "
                + $"在工具栏={onToolbar} 触笔在用={_stylusActiveCount > 0} 层={_layer?.GetType().Name ?? "无"}");
        if (!_annotating)
            return;
        // 工具栏是 WPF 自己的 UI：不管是真鼠标还是触摸/触笔提升出来的鼠标，都必须放行给按钮，
        // 也不能在它下面落笔。这个判断必须在下面的门控之前 —— 否则非 WPF 输入源模式下
        // 触摸点不动工具栏。
        if (onToolbar)
            return;
        if (CloseInputSourceMenu())
            return;   // 这一下只是关下拉面板，不落笔
        // 鼠标 RawInput 已接管落笔；WPF 只负责工具栏等 UI，避免同一笔双画。
        if (_rawMouseRegistered)
            return;
        // 非 WPF 模式下，触摸/触笔会被提升成鼠标事件：只丢提升事件，真鼠标必须放行。
        if (!_wpfChannelActive && e.StylusDevice is not null)
        {
            _gateDroppedMouse++;
            return;
        }
        if (_stylusActiveCount > 0)
            return;
        PointerDown(MousePointerId, PointToScreen(e.GetPosition(this)), 1f);
        CaptureMouse();
        e.Handled = true;
    }

    /// <summary>工具栏（含输入源下拉面板）上的点击不要当成落笔（事件会从子元素冒泡到 Window）。</summary>
    private bool IsOnToolbar(object? source) =>
        source is DependencyObject d && (ToolbarBorder.IsAncestorOf(d) || InputSourceMenu.IsAncestorOf(d));

    /// <summary>
    /// 触摸/触笔落在工具栏上时，直接把这一次点击派发给命中的控件。
    ///
    /// <para>为什么不交给 WPF 自己处理：工具栏上的 Click 是鼠标语义，触摸/触笔要先被 WPF
    /// 提升成鼠标事件；而本窗口为了落笔把触摸/触笔事件全都 Handle 掉了，画过一笔之后
    /// 第一次点击经常被吞掉（实测要点两下）。这里自己派发，一次就生效。</para>
    /// </summary>
    private bool TryTapToolbar(object? source)
    {
        if (source is not DependencyObject node)
            return false;

        if (FindAncestor<ButtonBase>(node) is not ButtonBase button)
            return false;

        // 同一次接触可能同时走 Stylus 与 Touch 两条通道（WPF 对触摸会两条都发），
        // 那样一个 Tap 会被派发两次（下拉框闪一下就没了、撤销一次退两步）。
        // 同一个控件在去抖窗口内只认第一次；换了控件则不受影响，快速连点不会被吞。
        long now = Stopwatch.GetTimestamp();
        bool repeated = ReferenceEquals(button, _lastToolbarTapTarget) && now - _lastToolbarTapStamp < TapDedupeTicks;
        _lastToolbarTapTarget = button;
        _lastToolbarTapStamp = now;
        if (repeated)
            return true;

        if (button is ToggleButton toggle)
            toggle.IsChecked = !(toggle.IsChecked == true);   // RaiseEvent 不会走 OnClick，得自己翻
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        return true;
    }

    // ---- 工具栏滑块：触摸/触笔自己跟手拖 ----

    /// <summary>
    /// 触摸/触笔按下滑块时开始拖动。WPF 的 Slider 靠 Thumb + 鼠标捕获工作，而工具栏上的
    /// 触摸/触笔事件被本层吞掉了，它收不到 Move，所以只能自己按位置算值并跟着手指更新。
    /// </summary>
    private bool TryBeginSliderDrag(object? source, int channel, int pointerId, Func<IInputElement, Point> positionOf)
    {
        if (source is not DependencyObject node || FindAncestor<Slider>(node) is not Slider slider)
            return false;

        _sliderDragTarget = slider;
        _sliderDragChannel = channel;
        _sliderDragId = pointerId;
        SetSliderFromPoint(slider, positionOf(slider));
        _lastToolbarTapStamp = Stopwatch.GetTimestamp();   // 压住提升出来的鼠标事件，别让 Thumb 同时再拖一遍
        return true;
    }

    /// <summary>拖动中：跟着这个触点更新滑块。返回 true 表示这次 Move 属于滑块。</summary>
    private bool ContinueSliderDrag(int channel, int pointerId, Func<IInputElement, Point> positionOf)
    {
        if (_sliderDragTarget is null || _sliderDragChannel != channel || _sliderDragId != pointerId)
            return false;
        SetSliderFromPoint(_sliderDragTarget, positionOf(_sliderDragTarget));
        _lastToolbarTapStamp = Stopwatch.GetTimestamp();   // 拖动期间继续压住提升出来的鼠标事件
        return true;
    }

    private bool EndSliderDrag(int channel, int pointerId)
    {
        if (_sliderDragTarget is null || _sliderDragChannel != channel || _sliderDragId != pointerId)
            return false;
        _sliderDragTarget = null;
        _sliderDragChannel = 0;
        return true;
    }

    private static void SetSliderFromPoint(Slider slider, Point p)
    {
        if (slider.ActualWidth <= 0)
            return;
        double ratio = Math.Clamp(p.X / slider.ActualWidth, 0, 1);
        slider.Value = slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
                return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_annotating)
            return;
        if (_rawMouseRegistered)
            return;
        if (!_wpfChannelActive && e.StylusDevice is not null)
        {
            _gateDroppedMouse++;
            return;
        }
        if (_stylusActiveCount > 0 || e.LeftButton != MouseButtonState.Pressed)
            return;
        PointerMove(MousePointerId, PointToScreen(e.GetPosition(this)), 1f);
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_rawMouseRegistered)
            return;
        if (_stylusActiveCount > 0)
            return;
        PointerUp(MousePointerId);
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnStylusDown(object sender, StylusDownEventArgs e)
    {
        // 鼠标模式：别接、也别 handle —— 留在 WPF 手里，触笔才能点工具栏（提升成鼠标点击）。
        if (!_annotating)
            return;

        // 落在工具栏上：自己派发点击（见 TryTapToolbar），既不落笔，也不靠 WPF 的提升。
        if (IsOnToolbar(e.OriginalSource))
        {
            e.Handled = true;
            if (TryBeginSliderDrag(e.OriginalSource, 1, e.StylusDevice.Id, element => e.GetPosition(element)))
                return;
            TryTapToolbar(e.OriginalSource);
            return;
        }
        if (CloseInputSourceMenu())
        {
            e.Handled = true;
            return;
        }

        if (!_wpfChannelActive)
        {
            // 非 WPF 模式下触笔由 RawInput 通道负责（真实触笔不会走 WM_POINTER），这里只记丢弃计数
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        _sawStylus = true;
        _stylusActiveCount++;
        int pointerId = e.StylusDevice.Id;

        // 一个 Stylus 事件里可能带回多条采样（输入栈会把积压的移动合并进来）。
        // 只取最后一条 = 中间那些点被吃掉，表现为"跳过几个点直接连线" —— 必须逐条回放。
        StylusPointCollection pts = e.GetStylusPoints(this);
        if (pts.Count == 0)
            return;

        StylusPoint first = pts[0];
        PointerDown(pointerId, PointToScreen(new Point(first.X, first.Y)), first.PressureFactor);
        for (int i = 1; i < pts.Count; i++)
            PointerMove(pointerId, PointToScreen(new Point(pts[i].X, pts[i].Y)), pts[i].PressureFactor);

        CaptureStylus();
        e.Handled = true;
    }

    private void OnStylusMove(object sender, StylusEventArgs e)
    {
        int pointerId = e.StylusDevice.Id;

        if (ContinueSliderDrag(1, pointerId, element => e.GetPosition(element)))
        {
            e.Handled = true;
            return;
        }

        // 不是墨迹层起的笔画（例如落在工具栏上、交给 WPF 提升成鼠标的那一笔）→ 一律不接管。
        if (!_strokeOfPointer.ContainsKey(pointerId))
            return;

        if (!_wpfChannelActive)
        {
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        StylusPointCollection pts = e.GetStylusPoints(this);
        if (pts.Count > 1 && _histLogged < 20)
        {
            _histLogged++;
            Log.Write($"[采样] 单个 Stylus 事件带回 {pts.Count} 条采样（合并），已逐条回放");
        }
        for (int i = 0; i < pts.Count; i++)
        {
            StylusPoint sp = pts[i];
            PointerMove(pointerId, PointToScreen(new Point(sp.X, sp.Y)), sp.PressureFactor);
        }
        e.Handled = true;
    }

    private void OnStylusUp(object sender, StylusEventArgs e)
    {
        int pointerId = e.StylusDevice.Id;

        if (EndSliderDrag(1, pointerId))
        {
            e.Handled = true;
            return;
        }

        if (!_strokeOfPointer.ContainsKey(pointerId))
            return;   // 没在本层起笔（例如点在工具栏）→ 留给 WPF 提升成鼠标点击

        if (!_wpfChannelActive)
        {
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        PointerUp(pointerId);
        if (_stylusActiveCount > 0)
            _stylusActiveCount--;
        if (_stylusActiveCount == 0)
            ReleaseStylusCapture();
        e.Handled = true;
    }

    // ---- 触摸通道：只在"这台机器没有触笔通道"时启用 ----
    // 说明：有触笔通道时，触摸会被 WPF 提升成 Stylus 事件；两条通道都收就会同一根手指画两遍。
    private bool TouchUsable => !_sawStylus;

    private void OnTouchDown(object sender, TouchEventArgs e)
    {
        // 鼠标模式：别接、也别 handle —— 留在 WPF 手里，手指才能点工具栏（提升成鼠标点击）。
        if (!_annotating)
            return;

        // 落在工具栏上：自己派发点击（见 TryTapToolbar），既不落笔，也不靠 WPF 的提升。
        if (IsOnToolbar(e.OriginalSource))
        {
            e.Handled = true;
            if (TryBeginSliderDrag(e.OriginalSource, 2, e.TouchDevice.Id, element => e.GetTouchPoint(element).Position))
                return;
            TryTapToolbar(e.OriginalSource);
            return;
        }
        if (CloseInputSourceMenu())
        {
            e.Handled = true;
            return;
        }

        if (!_wpfChannelActive)
        {
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        if (!TouchUsable)
            return;
        TouchPoint tp = e.GetTouchPoint(this);
        PointerDown(e.TouchDevice.Id, PointToScreen(tp.Position), 1f, (float)tp.Bounds.Width, (float)tp.Bounds.Height);
        e.Handled = true;
    }

    private void OnTouchMove(object sender, TouchEventArgs e)
    {
        if (ContinueSliderDrag(2, e.TouchDevice.Id, element => e.GetTouchPoint(element).Position))
        {
            e.Handled = true;
            return;
        }

        // 不是墨迹层起的触点（例如落在工具栏上、交给 WPF 提升成鼠标的那根手指）→ 一律不接管。
        // 手掌/手势的触点没有笔画，但必须继续收 Move/Up。
        if (!_strokeOfPointer.ContainsKey(e.TouchDevice.Id)
            && !_palmPointers.Contains(e.TouchDevice.Id)
            && !(_gestureActive && (e.TouchDevice.Id == _gestureA || e.TouchDevice.Id == _gestureB)))
            return;

        if (!_annotating)
            return;
        if (!_wpfChannelActive)
        {
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        if (!TouchUsable)
            return;
        TouchPoint tp = e.GetTouchPoint(this);
        PointerMove(e.TouchDevice.Id, PointToScreen(tp.Position), 1f, (float)tp.Bounds.Width, (float)tp.Bounds.Height);
        e.Handled = true;
    }

    private void OnTouchUp(object sender, TouchEventArgs e)
    {
        if (EndSliderDrag(2, e.TouchDevice.Id))
        {
            e.Handled = true;
            return;
        }

        if (!_strokeOfPointer.ContainsKey(e.TouchDevice.Id)
            && !_palmPointers.Contains(e.TouchDevice.Id)
            && !(_gestureActive && (e.TouchDevice.Id == _gestureA || e.TouchDevice.Id == _gestureB))
            && !_gestureIgnore.Contains(e.TouchDevice.Id))
            return;
        if (!_annotating)
            return;
        if (!_wpfChannelActive)
        {
            _gateDroppedStylus++;
            e.Handled = true;
            return;
        }

        if (!TouchUsable)
            return;
        PointerUp(e.TouchDevice.Id);
        e.Handled = true;
    }

    // ================= 笔画生命周期（多指：一根手指一条笔画） =================

    private void PointerDown(int pointerId, Point screenPx, float pressure, float contactWpx = 0, float contactHpx = 0)
    {
        if (_layer is null || _strokeOfPointer.ContainsKey(pointerId))
            return;

        if (_shapeTool != InkShapeKind.None)
        {
            if (_shapeAnchors.ContainsKey(pointerId))
                return;
            _shapeAnchors[pointerId] = SnapPoint(screenPx);
            _strokeOfPointer[pointerId] = 0;
            _lastPointOf[pointerId] = screenPx;
            return;
        }

        if (pointerId != MousePointerId)
        {
            if (_gestureIgnore.Contains(pointerId))
                return;
            if (_gestureActive)
            {
                _gestureIgnore.Add(pointerId);
                return;
            }
            if (_palmEnabled && contactWpx >= PalmMinSizePx && contactHpx >= PalmMinSizePx)
            {
                _palmPointers.Add(pointerId);
                _strokeOfPointer[pointerId] = 0;
                _lastPointOf[pointerId] = screenPx;
                _layer.Erase((float)screenPx.X, (float)screenPx.Y,
                    Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)EraserRadius));
                return;
            }
            if (_gestureEnabled && !_multiWritingEnabled && contactWpx > 0 && TryStartGesture(pointerId, screenPx))
                return;
        }

        if (_tool == InkToolKind.Eraser)
        {
            _strokeOfPointer[pointerId] = 0;   // 0 = 只标记"这根在擦"，不建笔画
            _lastPointOf[pointerId] = screenPx;
            float radius = _eraserAreaMode ? EraserAreaRadius(contactWpx, contactHpx) : (float)EraserRadius;
            _layer.Erase((float)screenPx.X, (float)screenPx.Y, radius);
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
        var firstSample = MakeSample(screenPx, pressure, contactWpx, contactHpx);
        _strokeSamples[pointerId] = new List<InkSample> { firstSample };
        _strokeStart[pointerId] = screenPx;
        _strokeDownTicks[pointerId] = Environment.TickCount64;
        _strokeFirstMoveTicks[pointerId] = 0;
        _layer.Begin(strokeId, firstSample);
        Log.Write($"[落笔] 触点={pointerId} 来源={SourceName(src)} 笔画={strokeId} "
                + $"px=({screenPx.X:0.#},{screenPx.Y:0.#}) 压感={pressure:0.##} 宽度={_width:0.#} "
                + $"接触尺寸={contactWpx:0.#}x{contactHpx:0.#}px 同时在场={_strokeOfPointer.Count}");
    }

    /// <summary>来源代码：0=鼠标，1=RawInput，2=WM_POINTER，3=WPF Stylus/Touch。用于互斥自检与日志。</summary>
    private int SourceOf(int pointerId) =>
        pointerId == MousePointerId ? 0
        : pointerId >= PointerIdBase ? 2
        : _wpfChannelActive ? 3 : 1;

    private static string SourceName(int code) => code switch
    {
        0 => "鼠标",
        2 => "WM_POINTER",
        3 => "WPF",
        _ => "RawInput",
    };

    /// <summary>
    /// 同一位置（&lt;3px）有另一条来源不同的在场笔画 → 记 WARN 并拒绝这一笔。
    /// 比事后翻日志快得多，是"三源互斥"失效的即时信号。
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

        if (_shapeAnchors.ContainsKey(pointerId))
        {
            _lastPointOf[pointerId] = screenPx;
            return;
        }

        if (_palmPointers.Contains(pointerId))
        {
            _lastPointOf[pointerId] = screenPx;
            _layer.Erase((float)screenPx.X, (float)screenPx.Y,
                Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)EraserRadius));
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

        if (_tool == InkToolKind.Eraser || strokeId == 0)
        {
            float radius = _eraserAreaMode ? EraserAreaRadius(contactWpx, contactHpx) : (float)EraserRadius;
            _layer.Erase((float)screenPx.X, (float)screenPx.Y, radius);
            return;
        }
        var moveSample = MakeSample(screenPx, pressure, contactWpx, contactHpx);
        _layer.Extend(strokeId, moveSample);
        TrackStrokeSample(pointerId, moveSample, screenPx);
    }

    private void PointerUp(int pointerId)
    {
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
            DrawShapeDrag(shapeAnchor, SnapPoint(shapeEnd), _shapeTool);
            return;
        }

        _lastPointOf.Remove(pointerId);
        if (_layer is null || !_strokeOfPointer.Remove(pointerId, out int strokeId))
            return;
        if (strokeId != 0)
        {
            _lastCommittedStrokeId = strokeId;
            _lastCommittedTicks = Environment.TickCount64;
            RememberRegularEndpoints(pointerId);
            CleanupStrokeTracking(pointerId);
            _layer.End(strokeId);
        }
        else
        {
            CleanupStrokeTracking(pointerId);
        }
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
        if (_tool != InkToolKind.Pen || _layer is null)
            return false;
        if (!_strokeSamples.TryGetValue(pointerId, out List<InkSample>? list) || list.Count < 4)
            return false;

        long down = _strokeDownTicks.TryGetValue(pointerId, out long d) ? d : 0;
        long firstMove = _strokeFirstMoveTicks.TryGetValue(pointerId, out long f) ? f : 0;
        bool holdLine = down > 0 && firstMove > down && firstMove - down >= 450;

        var points = new List<Point>(list.Count);
        foreach (InkSample sample in list)
            points.Add(new Point(sample.X, sample.Y));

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
            path.Add(SnapPoint(shape.Vertices[0]));
            path.Add(SnapPoint(shape.Vertices[^1]));
        }
        else if (shape.Kind is InkShapeKind.Circle or InkShapeKind.Ellipse)
        {
            path.AddRange(shape.Vertices);
        }
        else
        {
            var verts = new List<Point>(shape.Vertices.Length);
            foreach (Point v in shape.Vertices)
                verts.Add(SnapPoint(v));
            for (int i = 0; i < verts.Count; i++)
                AppendSegment(path, verts[i], verts[(i + 1) % verts.Count], densify: true);
        }

        if (path.Count < 2)
            return;

        int id = ++_strokeSeq;
        var first = prototype with { X = (float)path[0].X, Y = (float)path[0].Y, Ticks = 0 };
        _layer.Begin(id, first);
        for (int i = 1; i < path.Count; i++)
            _layer.Extend(id, first with { X = (float)path[i].X, Y = (float)path[i].Y });
        _layer.End(id);
        _lastCommittedStrokeId = id;
        _lastCommittedTicks = Environment.TickCount64;

        if (shape.Kind == InkShapeKind.Line)
            RememberSnapPoints(new[] { path[0], path[^1] });
        else if (shape.Kind is InkShapeKind.Circle or InkShapeKind.Ellipse)
            RememberSnapPoints(new[] { path[0], path[path.Count / 4], path[path.Count / 2], path[path.Count * 3 / 4] });
        else
            RememberSnapPoints(shape.Vertices);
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

    private double EraserRadius => Math.Max(8.0, _width * 2.5);

    /// <summary>面积擦：优先用接触框尺寸当擦除直径（手掌/手指按多大擦多大），无接触尺寸才退回笔宽。</summary>
    private float EraserAreaRadius(float contactWpx, float contactHpx)
        => Math.Max(Math.Max(contactWpx, contactHpx) * 0.55f, (float)Math.Max(EraserRadius, _eraserAreaSize));

    private InkSample MakeSample(Point screenPx, float pressure, float contactWpx = 0, float contactHpx = 0)
    {
        float t = Math.Clamp(pressure, 0f, 1f);
        double baseWidth = _width;
        if (_widthMode == 1)
            baseWidth = Math.Max(contactWpx, contactHpx);
        else if (_widthMode == 2)
            baseWidth = Math.Max(contactWpx, contactHpx) * _widthScale;
        double pressureFactor = 1.0 - _pressureInfluence + _pressureInfluence * (0.35 + 0.65 * t);
        float w = (float)Math.Clamp(baseWidth * pressureFactor, 0.5, 64.0);
        // 优先用调用方给的**真实采样时刻**（WM_POINTER 的 PerformanceCount / RawInput 子帧回推），
        // 都没有才退化成"处理时刻"。QPC 时间戳：TickCount 只有 15.6ms 粒度，估不准速度。
        long ticks = _pendingSampleTicks != 0 ? _pendingSampleTicks : Stopwatch.GetTimestamp();
        return new InkSample((float)screenPx.X, (float)screenPx.Y, w, _color.R, _color.G, _color.B, _color.A, ticks);
    }

    // ================= 工具栏 =================

    private void OnModeMouse(object sender, RoutedEventArgs e) => SetAnnotating(false);

    private void OnModeAnnotate(object sender, RoutedEventArgs e) => SetAnnotating(true);

    private void OnToolPen(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.IsChecked != true)
            tb.IsChecked = true;   // 不许把两个工具都取消
        _tool = InkToolKind.Pen;
        ToolEraser.IsChecked = false;
    }

    private void OnToolEraser(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.IsChecked != true)
            tb.IsChecked = true;
        _tool = InkToolKind.Eraser;
        ToolPen.IsChecked = false;
    }

    private void OnToolMultiWrite(object sender, RoutedEventArgs e)
    {
        _multiWritingEnabled = ToolMultiWrite.IsChecked == true;
        // 多指书写与双指手势互斥：写模式下手势开关自动关闭。
        if (_multiWritingEnabled)
        {
            _gestureEnabled = false;
            ToolGesture.IsChecked = false;
            if (_gestureActive)
                FinishGesture(_gestureB);
        }
        Log.Write($"[工具栏] 多指书写={_multiWritingEnabled}");
        UpdateStatus();
    }

    private void OnToolPalm(object sender, RoutedEventArgs e)
    {
        _palmEnabled = ToolPalm.IsChecked == true;
        if (!_palmEnabled)
            _palmPointers.Clear();
        Log.Write($"[工具栏] 手掌擦={_palmEnabled}");
        UpdateStatus();
    }

    private void OnToolGesture(object sender, RoutedEventArgs e)
    {
        _gestureEnabled = ToolGesture.IsChecked == true;
        // 双指手势与多指书写互斥：手势模式下手写开关自动关闭。
        if (_gestureEnabled)
        {
            _multiWritingEnabled = false;
            ToolMultiWrite.IsChecked = false;
        }
        if (!_gestureEnabled && _gestureActive)
            FinishGesture(_gestureB);
        Log.Write($"[工具栏] 双指手势={_gestureEnabled}");
        UpdateStatus();
    }

    private void OnSwatch(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex && ColorConverter.ConvertFromString(hex) is Color c)
        {
            _color = c;
            Log.Write($"[工具栏] 颜色 → {hex}");
        }
    }

    private void OnWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _width = e.NewValue;
        InkSettings.Width = _width;
        InkSettings.Save();
        UpdateStatus();
    }

    private void OnShapeMenu(object sender, RoutedEventArgs e)
    {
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
        };
        AddShapeMenuItem(menu, "直线", InkShapeKind.Line);
        AddShapeMenuItem(menu, "矩形", InkShapeKind.Rectangle);
        AddShapeMenuItem(menu, "正方形", InkShapeKind.Square);
        AddShapeMenuItem(menu, "等边三角形", InkShapeKind.TriangleEquilateral);
        AddShapeMenuItem(menu, "等腰三角形", InkShapeKind.TriangleIsosceles);
        AddShapeMenuItem(menu, "直角三角形", InkShapeKind.TriangleRight);
        AddShapeMenuItem(menu, "圆", InkShapeKind.Circle);
        AddShapeMenuItem(menu, "椭圆", InkShapeKind.Ellipse);
        menu.Items.Add(new Separator());
        AddShapeMenuItem(menu, "退出几何", InkShapeKind.None);
        menu.IsOpen = true;
    }

    private void AddShapeMenuItem(ContextMenu menu, string label, InkShapeKind kind)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => SelectShapeTool(kind);
        menu.Items.Add(item);
    }

    private void SelectShapeTool(InkShapeKind kind)
    {
        _shapeMenu?.IsOpen = false;
        _shapeMenu = null;

        // 菜单点击的按下/抬起可能落在弹层窗口上而没走 PointerUp，清掉误开的鼠标笔画。
        if (_strokeOfPointer.Remove(MousePointerId, out int staleStroke) && staleStroke != 0)
            _layer?.Cancel(staleStroke);
        _lastPointOf.Remove(MousePointerId);
        _shapeAnchors.Remove(MousePointerId);
        _rawMouseDown = false;
        RawMouseInput.ResetButtons();

        _shapeTool = kind;
        ShapeButton.Content = kind == InkShapeKind.None ? "几何" : kind switch
        {
            InkShapeKind.Line => "直线",
            InkShapeKind.Rectangle => "矩形",
            InkShapeKind.Square => "正方形",
            InkShapeKind.TriangleEquilateral => "等边三角",
            InkShapeKind.TriangleIsosceles => "等腰三角",
            InkShapeKind.TriangleRight => "直角三角",
            InkShapeKind.Circle => "圆",
            InkShapeKind.Ellipse => "椭圆",
            _ => "几何",
        };
        if (kind == InkShapeKind.None)
            return;
        _tool = InkToolKind.Pen;
        _annotating = true;
        ToolPen.IsChecked = true;
        ToolEraser.IsChecked = false;
        ModeAnnotate.IsChecked = true;
        ModeMouse.IsChecked = false;
        UpdateStatus();
    }

    /// <summary>几何菜单：按住起点拖到终点，松手直接生成对应图形（不做手写识别）。</summary>
    private void DrawShapeDrag(Point a, Point b, InkShapeKind kind)
    {
        if (_layer is null)
            return;
        List<Point> points = BuildShapePoints(kind, a, b);
        if (points.Count < 2)
            return;

        int id = ++_strokeSeq;
        InkSample prototype = MakeSample(points[0], 1f) with { Ticks = 0 };
        _layer.Begin(id, prototype);
        for (int i = 1; i < points.Count; i++)
            _layer.Extend(id, prototype with { X = (float)points[i].X, Y = (float)points[i].Y });
        _layer.End(id);
        _lastCommittedStrokeId = id;
        _lastCommittedTicks = Environment.TickCount64;
        RememberSnapPoints(points);
        Log.Write($"[几何] 菜单绘制 {kind}，点数={points.Count}");
    }

    private static List<Point> BuildShapePoints(InkShapeKind kind, Point a, Point b)
    {
        var pts = new List<Point>();
        double l = Math.Min(a.X, b.X), r = Math.Max(a.X, b.X);
        double t = Math.Min(a.Y, b.Y), bt = Math.Max(a.Y, b.Y);
        double w = r - l, h = bt - t;
        if (w < 2 || h < 2)
            return pts;

        switch (kind)
        {
            case InkShapeKind.Line:
                pts.Add(a);
                pts.Add(b);
                break;
            case InkShapeKind.Rectangle:
                pts.Add(new Point(l, t)); pts.Add(new Point(r, t));
                pts.Add(new Point(r, bt)); pts.Add(new Point(l, bt));
                pts.Add(new Point(l, t));
                break;
            case InkShapeKind.Square:
                {
                    double side = Math.Min(w, h);
                    double x2 = a.X + Math.Sign(b.X - a.X) * side;
                    double y2 = a.Y + Math.Sign(b.Y - a.Y) * side;
                    double sl = Math.Min(a.X, x2), sr = Math.Max(a.X, x2);
                    double st = Math.Min(a.Y, y2), sb = Math.Max(a.Y, y2);
                    pts.Add(new Point(sl, st)); pts.Add(new Point(sr, st));
                    pts.Add(new Point(sr, sb)); pts.Add(new Point(sl, sb));
                    pts.Add(new Point(sl, st));
                    break;
                }
            case InkShapeKind.TriangleEquilateral:
                {
                    double side = w;
                    double height = Math.Sqrt(3) / 2 * side;
                    if (height > h)
                    {
                        height = h;
                        side = 2 * height / Math.Sqrt(3);
                    }
                    double cx = (l + r) / 2;
                    pts.Add(new Point(cx - side / 2, bt));
                    pts.Add(new Point(cx + side / 2, bt));
                    pts.Add(new Point(cx, bt - height));
                    pts.Add(new Point(cx - side / 2, bt));
                    break;
                }
            case InkShapeKind.TriangleIsosceles:
                pts.Add(new Point(l, bt));
                pts.Add(new Point(r, bt));
                pts.Add(new Point((l + r) / 2, t));
                pts.Add(new Point(l, bt));
                break;
            case InkShapeKind.TriangleRight:
                pts.Add(new Point(l, bt));
                pts.Add(new Point(r, bt));
                pts.Add(new Point(l, t));
                pts.Add(new Point(l, bt));
                break;
            case InkShapeKind.Circle:
                {
                    double cx = (l + r) / 2, cy = (t + bt) / 2;
                    double radius = Math.Min(w, h) / 2;
                    for (int i = 0; i <= 72; i++)
                    {
                        double ang = Math.PI * 2 * i / 72;
                        pts.Add(new Point(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
                    }
                    break;
                }
            case InkShapeKind.Ellipse:
                {
                    double cx = (l + r) / 2, cy = (t + bt) / 2;
                    double rx = w / 2, ry = h / 2;
                    for (int i = 0; i <= 72; i++)
                    {
                        double ang = Math.PI * 2 * i / 72;
                        pts.Add(new Point(cx + rx * Math.Cos(ang), cy + ry * Math.Sin(ang)));
                    }
                    break;
                }
        }
        return pts;
    }

    private void OnEraserModeChanged(object sender, SelectionChangedEventArgs e)
    {
        _eraserAreaMode = CmbEraserMode.SelectedIndex == 1;
        InkSettings.EraserMode = CmbEraserMode.SelectedIndex;
        InkSettings.Save();
        Log.Write($"[工具栏] 橡皮模式={(_eraserAreaMode ? "面积擦" : "线擦")}");
    }

    /// <summary>设置窗口改动后重新读入粗细策略；不重建墨迹层。</summary>
    internal void ApplyInkSettings()
    {
        _width = InkSettings.Width;
        _widthMode = InkSettings.WidthMode;
        _widthScale = InkSettings.WidthScale;
        _pressureInfluence = InkSettings.PressureInfluence;
        _eraserAreaSize = InkSettings.EraserAreaSize;
        if (WidthSlider is not null)
            WidthSlider.Value = _width;
        UpdateStatus();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => _layer?.Undo();

    private void OnClear(object sender, RoutedEventArgs e) => _layer?.Clear();

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        // DComp 墨迹窗口是独立置顶窗，会盖住 WPF 对话框；打开设置期间先藏起墨迹层。
        _inkWindow?.SetVisible(false);
        Hide();
        try
        {
            new SettingsWindow(this).ShowDialog();
        }
        finally
        {
            Show();
            Topmost = true;
            _inkWindow?.SetVisible(true);
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    private void UpdateStatus()
    {
        if (StatusText is null)
            return;   // InitializeComponent 期间控件还没赋值
        string backend = _layer?.BackendName ?? "尚未初始化";
        string hint = _annotating ? "批注模式：可落笔" : "鼠标模式：点击穿透到桌面";
        string input = InkInputModes.ApiName(_mode, _rawInfo, _pointerInfo);
        string gestures = $"手掌擦={(_palmEnabled ? "开" : "关")} 多指书写={(_multiWritingEnabled ? "开" : "关")} 双指手势={(_gestureEnabled ? "开" : "关")}";
        StatusText.Text = $"{backend}　|　输入源：{InkInputModes.Label(_mode)}（{input}）　|　{hint}　|　{gestures}　|　Ctrl+滚轮/滑块调粗细";
    }
}
