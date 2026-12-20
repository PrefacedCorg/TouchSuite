using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TouchSuite.RawInput;

/// <summary>
/// 输入线程投递的一项：一次 WM_INPUT（触摸的那一份可能带多个子帧）或一条鼠标报文。
/// <para>整个队列按到达顺序排列，触摸与鼠标共用同一个顺序，所以"同一根手指的两份报告"
/// 不会再因为两条线程的时钟不同而错位。</para>
/// </summary>
public readonly struct InputItem
{
    /// <summary>触摸：一条 WM_INPUT 解出的全部子帧（null 表示这是鼠标项）。</summary>
    public readonly IReadOnlyList<RawHidTouch.RawFrame>? Frames;

    /// <summary>鼠标：已解析好的报文。</summary>
    public readonly RawMouseInput.Event Mouse;

    /// <summary>输入线程收到这条 WM_INPUT 的时刻（QPC）。</summary>
    public readonly long Ticks;

    public bool IsMouse => Frames is null;

    public InputItem(IReadOnlyList<RawHidTouch.RawFrame> frames, long ticks)
    {
        Frames = frames;
        Mouse = default;
        Ticks = ticks;
    }

    public InputItem(RawMouseInput.Event mouse, long ticks)
    {
        Frames = null;
        Mouse = mouse;
        Ticks = ticks;
    }
}

/// <summary>
/// 唯一的输入线程：HID 触摸和 RAWMOUSE 一起注册到它自己的窗口，在同一个消息循环里
/// 按系统到达顺序解析，再整批投给 UI 线程。
///
/// <para>为什么要合成一条线程：解析（hid.dll 取能力值、多点报文拆解）很贵，放在 UI 线程会被
/// WPF 渲染挤掉；但两条独立的输入线程各有自己的消息队列，触摸和鼠标的先后关系就丢了，
/// 触摸屏把同一路接触再报一份鼠标时，"谁先到"完全不可预测。合成一条线程后，
/// 顺序即到达顺序，判重只依赖状态，不依赖猜测。</para>
///
/// <para>线程只做解析，不做业务：坐标换算、<see cref="ContactTracker"/>、工具栏命中、
/// 手势判定都留在 UI 线程，保持既有语义不变。</para>
/// </summary>
public static class InputThread
{
    private const string ClassName = "TouchSuiteInput";
    private const int MaxQueue = 512;

    /// <summary>要求输入线程重新注册 raw input 的窗口消息（仅进程内使用）。</summary>
    private const int ReRegisterMessage = 0x8000 + 0x5A3;

    /// <summary>输入线程有新数据时 Post 给 UI 线程的消息。</summary>
    public static readonly int WakeMessage = RegisterWakeMessage();

    private static int RegisterWakeMessage()
    {
        int id = RawInputWin32.RegisterWindowMessageW("TouchSuite.Input.Wake");
        return id != 0 ? id : 0x8000 + 0x5A2;
    }

    private static readonly object Gate = new();
    private static readonly List<InputItem> Queue = new();
    private static bool _wakeQueued;

    /// <summary>
    /// 非空时输入项直接交给外部 sink，不再进入进程内队列，也不向宿主窗口投递唤醒消息。
    /// RawInput helper 用它把报文写入跨进程共享内存。
    /// </summary>
    public static Action<InputItem>? ItemSink { get; set; }

    private static Thread? _thread;
    private static IntPtr _uiHwnd;
    private static IntPtr _hwnd;
    private static uint _threadId;
    private static volatile bool _stopping;
    private static bool _registerMouse = true;
    private static ManualResetEventSlim? _startSignal;
    private static bool _startOk;
    private static string _startDetail = "";
    private static List<RawHidTouch.HidDeviceInfo> _devices = new();
    private static long _lastForwardedHoverTicks;
    private static bool _forwardAllSystemPointerHover;
    private static readonly long MouseHoverForwardIntervalTicks =
        Math.Max(1, Stopwatch.Frequency / 60);

    /// <summary>
    /// 启动输入线程并等它完成注册（触摸 + RAWMOUSE）。
    /// <paramref name="devices"/> 是它在自己线程上枚举出来的 HID 设备（放在同一条线程里扫，
    /// 避免和报文解析并发改设备表）。
    /// </summary>
    public static bool Start(IntPtr uiHwnd, out string detail, out List<RawHidTouch.HidDeviceInfo> devices)
        => Start(uiHwnd, registerMouse: true, out detail, out devices);

    /// <summary>
    /// 启动输入线程并等它完成注册。
    /// <para><paramref name="registerMouse"/>=false 时只注册 0x0D 数字化器系列，不碰 RAWMOUSE。
    /// 宿主若自己已有完整的鼠标/触摸提升处理（如 WPF 宿主），注册 RAWMOUSE 只会造成两边争抢，
    /// 这时传 false，触摸解析链路完全不受影响。</para>
    /// <paramref name="devices"/> 是它在自己线程上枚举出来的 HID 设备（放在同一条线程里扫，
    /// 避免和报文解析并发改设备表）。
    /// </summary>
    public static bool Start(IntPtr uiHwnd, bool registerMouse, out string detail,
        out List<RawHidTouch.HidDeviceInfo> devices)
    {
        using var signal = new ManualResetEventSlim(false);
        lock (Gate)
        {
            if (_thread is { IsAlive: true })
            {
                detail = _startDetail;
                devices = new List<RawHidTouch.HidDeviceInfo>(_devices);
                return _startOk;
            }
            _registerMouse = registerMouse;
            _uiHwnd = uiHwnd;
            _stopping = false;
            _startOk = false;
            _startDetail = "";
            _devices = new List<RawHidTouch.HidDeviceInfo>();
            _startSignal = signal;
            _thread = new Thread(ThreadProc) { IsBackground = true, Name = "TouchSuite Input" };
            _thread.Start();
        }

        bool signalled = signal.Wait(1000);
        lock (Gate)
        {
            _startSignal = null;
            if (!signalled)
                _startDetail = "输入线程启动超时";
            detail = _startDetail;
            devices = new List<RawHidTouch.HidDeviceInfo>(_devices);
        }
        return signalled && _startOk;
    }

    public static void Stop()
    {
        Thread? thread;
        lock (Gate)
        {
            thread = _thread;
            if (thread is null)
                return;
            _stopping = true;
        }

        _ = RawInputWin32.PostThreadMessageW(_threadId, RawInputWin32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(500);

        lock (Gate)
        {
            _thread = null;
            _threadId = 0;
            _hwnd = IntPtr.Zero;
            Queue.Clear();
            _wakeQueued = false;
        }
    }

    /// <summary>
    /// 请求输入线程重新注册 0x0D 数字化器（不停止线程、不清空触点表）。
    /// 同进程的其它窗口创建/激活时可能把同一设备类的 raw input 注册抢过去
    /// （Windows 每个设备类在进程内只允许注册一个窗口），重新注册即可抢回。
    /// 返回 false 表示输入线程未运行或消息投递失败。
    /// </summary>
    public static bool RequestReRegister()
    {
        IntPtr hwnd;
        lock (Gate)
        {
            if (_thread is not { IsAlive: true } || _hwnd == IntPtr.Zero)
                return false;
            hwnd = _hwnd;
        }
        return RawInputWin32.PostMessageW(hwnd, (uint)ReRegisterMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 在输入线程上只重新注册 0x0D 数字化器，不重建窗口/线程，也不重绑 RAWMOUSE。
    /// RAWMOUSE 在同进程辅助窗口激活时不会被抢走，焦点切换时重绑反而会打断正在使用的鼠标流。
    /// </summary>
    private static void ReRegisterCore()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        bool hid = RawHidTouch.Register(_hwnd, out int hidError);
        string detail = hid ? "" : $"触摸注册失败 err={hidError}";
        RawInputDiagnostics.Write($"[输入线程] 重新注册 0x0D 触摸={hid} 鼠标=跳过 {detail}");
    }

    /// <summary>UI 线程取走当前积压（保持到达顺序）。</summary>
    public static bool Drain(List<InputItem> output)
    {
        lock (Gate)
        {
            if (Queue.Count == 0)
            {
                _wakeQueued = false;
                return false;
            }
            output.AddRange(Queue);
            Queue.Clear();
            _wakeQueued = false;
            return true;
        }
    }

    private static void Enqueue(InputItem item)
    {
        Action<InputItem>? sink = ItemSink;
        if (sink != null)
        {
            sink(item);
            return;
        }

        bool wake;
        lock (Gate)
        {
            // 极端情况下 UI 线程长时间被占满：丢最旧的触摸帧没有意义（会断笔），
            // 所以只在上限之上丢最旧的，正常绝不会触发。
            if (Queue.Count >= MaxQueue)
                Queue.RemoveAt(0);
            Queue.Add(item);
            wake = !_wakeQueued;
            _wakeQueued = true;
        }
        if (wake && _uiHwnd != IntPtr.Zero)
            _ = RawInputWin32.PostMessageW(_uiHwnd, (uint)WakeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    private static void ThreadProc()
    {
        _threadId = RawInputWin32.GetCurrentThreadId();
        IntPtr instance = RawInputWin32.GetModuleHandleW(null);
        string detail;
        bool ok;

        var wc = new RawInputWin32.WNDCLASS
        {
            lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = instance,
            lpszClassName = ClassName,
        };
        if (RawInputWin32.RegisterClassW(ref wc) == 0)
        {
            // 类名冲突不致命：重复启动时窗口仍能创建。
            RawInputDiagnostics.Write($"[输入线程] RegisterClass err={Marshal.GetLastWin32Error()}（继续尝试建窗口）");
        }

        // 普通隐藏窗口：RawInput 的 WM_INPUT 需要一个真实顶层窗口，
        // message-only 窗口在部分系统上收不到报文。
        _hwnd = RawInputWin32.CreateWindowExW(0, ClassName, "TouchSuite Input", RawInputWin32.WS_POPUP,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            detail = $"输入窗口创建失败 err={Marshal.GetLastWin32Error()}";
            ok = false;
        }
        else
        {
            bool hid = RawHidTouch.Register(_hwnd, out int hidError);
            bool mouse = true;
            int mouseError = 0;
            if (_registerMouse)
                mouse = RawMouseInput.Register(_hwnd, out mouseError);
            detail = hid
                ? (mouse ? "" : $"鼠标注册失败 err={mouseError}")
                : $"触摸注册失败 err={hidError}";
            ok = hid && mouse;
            // 设备表必须在输入线程上扫描：解析报文时也在用它，跨线程改就是数据竞争。
            List<RawHidTouch.HidDeviceInfo> devices = hid ? RawHidTouch.Scan() : new();
            lock (Gate)
                _devices = devices;
            RawInputDiagnostics.Write($"[输入线程] 窗口=0x{_hwnd.ToInt64():X} 触摸={hid} "
                + $"鼠标={(_registerMouse ? mouse.ToString() : "跳过")} {detail}");
        }

        lock (Gate)
        {
            _startOk = ok;
            _startDetail = detail;
        }
        _startSignal?.Set();

        if (!ok)
        {
            RawMouseInput.Unregister();
            RawHidTouch.Unregister();
            if (_hwnd != IntPtr.Zero)
            {
                _ = RawInputWin32.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            return;
        }

        while (!_stopping)
        {
            int ret = RawInputWin32.GetMessageW(out RawInputWin32.MSG msg, IntPtr.Zero, 0, 0);
            if (ret <= 0)
                break;
            if (msg.message == RawInputWin32.WM_INPUT)
                HandleRawInput(msg.lParam);
            else if (msg.message == ReRegisterMessage)
                ReRegisterCore();
            else
            {
                _ = RawInputWin32.TranslateMessage(ref msg);
                _ = RawInputWin32.DispatchMessageW(ref msg);
            }
        }

        RawMouseInput.Unregister();
        RawHidTouch.Unregister();
        if (_hwnd != IntPtr.Zero)
        {
            _ = RawInputWin32.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static void HandleRawInput(IntPtr lParam)
    {
        long ticks = Stopwatch.GetTimestamp();
        try
        {
            // 先按鼠标解：RAWMOUSE 与 HID 报文在同一个 WM_INPUT 通路上，靠 dwType 区分。
            if (RawMouseInput.TryRead(lParam, out RawMouseInput.Event mouse, out _))
            {
                if (ShouldForwardMouse(mouse, ticks))
                    Enqueue(new InputItem(mouse, ticks));
                return;
            }

            if (RawHidTouch.TryReadFrames(lParam, out List<RawHidTouch.RawFrame> frames) && frames.Count > 0)
            {
                // 触摸屏随后会把同一路接触再报一份绝对鼠标，先把坐标记下来供判重。
                RawMouseInput.NoteTouchContacts(frames);
                Enqueue(new InputItem(frames, ticks));
                return;
            }

            RescanForDevice();
        }
        catch (Exception ex)
        {
            // 非托管窗口过程的边界：异常不能逃出去。
            RawInputDiagnostics.Write($"[输入线程] WM_INPUT 解析异常：{ex}");
        }
    }

    /// <summary>
    /// 单鼠标/系统指针模式只需要在按下、按住和抬起期间拿到完整高频轨迹；悬停移动
    /// 最多以 60Hz 送一份用于设备活跃判定。否则 800~1000Hz 鼠标会把共享内存、
    /// 唤醒事件和宿主 UI 队列全部刷满，切焦点时尤其明显。多鼠标软件光标模式仍全量转发。
    /// </summary>
    private static bool ShouldForwardMouse(RawMouseInput.Event mouse, long ticks)
    {
        if (!mouse.Move || mouse.LeftDown || mouse.ButtonFlags != 0)
            return true;
        if (mouse.Promoted)
            return false;

        bool useSystemPointer = RawMouseInput.UseSystemPointerPositionProvider?.Invoke()
            ?? RawMouseInput.UseSystemPointerPosition;
        if (!useSystemPointer)
            return true;

        if (_lastForwardedHoverTicks != 0
            && ticks - _lastForwardedHoverTicks < MouseHoverForwardIntervalTicks)
            return _forwardAllSystemPointerHover;

        _lastForwardedHoverTicks = ticks;
        _forwardAllSystemPointerHover = RawMouseInput.ConcurrentActiveCount(1.5) >= 2;
        return true;
    }

    /// <summary>报文里的设备不在表里（例如启动后才出现的合成指针设备）→ 限流重扫补进表。</summary>
    private static void RescanForDevice()
    {
        if (RawHidTouch.LastUnknownDevice == IntPtr.Zero || !RawHidTouch.TryBeginAutoRescan())
            return;
        IntPtr unknown = RawHidTouch.LastUnknownDevice;
        RawHidTouch.LastUnknownDevice = IntPtr.Zero;
        List<RawHidTouch.HidDeviceInfo> devices = RawHidTouch.Scan();
        RawInputDiagnostics.Write($"[输入线程] 未登记设备 0x{unknown.ToInt64():X} → 重扫，设备数={devices.Count}");
    }

    private static readonly RawInputWin32.WndProc StaticWndProc = WindowProc;

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        // 消息循环自己处理 WM_INPUT，这里不会被用到；其余交回系统。
        return RawInputWin32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}
