using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TouchSuite.RawInput;

/// <summary>
/// 鼠标 RawInput（预解析）：不自己解 HID 报告，直接用系统给的 RAWMOUSE。
/// 按 hDevice 区分物理鼠标，每只鼠标独立累计虚拟光标位置和按键状态。
/// <para>
/// 与 HID 触摸注册在<b>同一个画布窗口</b>、同一个消息队列里，按系统到达顺序处理。
/// 触摸被系统提升出来的鼠标副本在这里按“HID 接触坐标影子”识别并吞掉，
/// 物理鼠标（相对位移）不受影响。
/// </para>
/// </summary>
public static class RawMouseInput
{
    private const int WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_MOUSE = 0x02;
    private const uint RIM_TYPEMOUSE = 0;

    private const ushort RI_MOUSE_LEFT_BUTTON_DOWN = 0x0001;
    private const ushort RI_MOUSE_LEFT_BUTTON_UP = 0x0002;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
    private const ushort MOUSE_VIRTUAL_DESKTOP = 0x0002;

    /// <summary>软件合成点击的标记：带这个 ulExtraInformation 的报文不再当成物理输入。</summary>
    public const uint InjectedMarker = 0x54534D31;

    /// <summary>触摸提升鼠标报文的判定依据，用于统计到底是哪一条判据在起作用。</summary>
    public enum PromotedFilter
    {
        /// <summary>报文自带 ulExtraInformation = 0xFF515700。</summary>
        ExtraInfo = 0,
        /// <summary>GetMessageExtraInfo() 带 0xFF515700。</summary>
        MessageExtraInfo = 1,
        /// <summary>设备路径与触摸数字化器同 VID/PID。</summary>
        DevicePath = 2,
        /// <summary>usFlags 多出 0x10（驱动经验标记）。</summary>
        DriverMark = 3,
        /// <summary>绝对坐标落在 48px 触点影子内。</summary>
        TouchShadow = 4,
        /// <summary>零句柄流定型：hDevice=0 的绝对坐标报文，来源确认后一律拦截，不再逐条判。</summary>
        ZeroHandleLatch = 5
    }

    private static readonly long[] _promotedCounts = new long[6];

    private static long _zeroHandleReports;

    /// <summary>
    /// 句柄为 0 的鼠标报文累计数。触摸提升出来的副本经常就是这样，
    /// 此时无法按设备识别，只能退化到驱动标记/坐标影子判定。
    /// </summary>
    public static long ZeroHandleMouseReports => Interlocked.Read(ref _zeroHandleReports);

    // 零句柄提升流定型：本机触摸提升副本 hDevice=0，拿不到设备路径，没有可拉黑的设备句柄。
    // 前几条由五判据确认后，整条流定型为触摸提升；此后 hDevice=0 的绝对坐标报文不再逐条判、
    // 一律拦截——识别一次，之后一直屏蔽。物理鼠标只发相对位移，进不了这条规则。
    private const int ZeroHandlePromotedConfirmThreshold = 4;
    private static int _zeroHandlePromotedHits;
    private static bool _zeroHandlePromotedConfirmed;
    private static int _latchDropLogged;

    /// <summary>一条 hDevice=0 的报文被判为提升：累计确认次数，够阈值后整条流定型屏蔽。</summary>
    private static void ConfirmZeroHandleStream(IntPtr hDevice, bool absolute)
    {
        if (hDevice != IntPtr.Zero || !absolute || _zeroHandlePromotedConfirmed) return;
        if (++_zeroHandlePromotedHits < ZeroHandlePromotedConfirmThreshold) return;
        _zeroHandlePromotedConfirmed = true;
        RawInputDiagnostics.Write(
            "[鼠标分类] 零句柄提升流已定型：hDevice=0 的绝对坐标鼠标报文此后一律按提升丢弃");
    }

    private static void CountPromoted(PromotedFilter filter)
        => Interlocked.Increment(ref _promotedCounts[(int)filter]);

    /// <summary>
    /// 取得各判据累计拦下的报文数，索引与 <see cref="PromotedFilter"/> 一致。
    /// 供宿主 HUD 显示“实际是哪条判据在工作”。
    /// </summary>
    public static void GetPromotedCounts(long[] destination)
    {
        if (destination == null || destination.Length < _promotedCounts.Length) return;
        for (int i = 0; i < _promotedCounts.Length; i++)
            destination[i] = Interlocked.Read(ref _promotedCounts[i]);
    }

    /// <summary>
    /// 一条已解析的鼠标报文。
    /// <para><see cref="Promoted"/> 表示这是触摸被系统提升出来的鼠标副本：报文本身合法，
    /// 但画布已经通过 HID 收到了同一路接触，必须由路由吞掉，不能落墨。</para>
    /// </summary>
    public readonly record struct Event(IntPtr Device, int PointerId,
        int X, int Y, bool Down, bool Up, bool Move,
        ushort ButtonFlags, uint Extra, bool LeftDown,
        ushort Flags = 0, int RawX = 0, int RawY = 0, bool Injected = false, bool Promoted = false);

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    private const uint RIDI_DEVICENAME = 0x20000007;

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", SetLastError = true)]
    private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint command, IntPtr data, ref uint size);

    /// <summary>
    /// 当前线程最近一条消息附带的信息。触摸/笔提升出来的鼠标消息会带
    /// 0xFF515700，与 RAWMOUSE.ulExtraInformation 同源，作为第二判据。
    /// 这里只当"是提升副本"的正向证据用，返回值不可靠时不产生反向结论。
    /// </summary>
    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private sealed class DeviceState
    {
        public int PointerId;
        public int X;
        public int Y;
        public bool LeftDown;
        public bool Seeded;

        /// <summary>是否真的上报过移动/按键。只有这种设备才算"一只鼠标"。</summary>
        public bool Moved;

        /// <summary>最后一次真正上报移动/按键的 QPC 时刻，用来判断"有没有同时在动"。</summary>
        public long LastActivityTicks;
    }

    private static readonly Dictionary<IntPtr, DeviceState> _devices = new();

    /// <summary>_devices 由画布窗口在 UI 线程访问；锁保留给探针/关闭路径的并发调用。</summary>
    private static readonly object DeviceGate = new();
    private static int _nextPointerId;
    private static bool _registered;

    /// <summary>
    /// GetRawInputData 的复用缓冲：高回报率鼠标（800~1000Hz）每秒上千条报文，
    /// 每条都 AllocHGlobal/FreeHGlobal 会把线程拖慢，这里只增不减。
    /// <para>鼠标与触摸现在都由画布窗口在 UI 线程解析，只有一份缓冲。</para>
    /// </summary>
    private static IntPtr _buffer;
    private static int _bufferSize;

    public static bool IsLeftButtonDown => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    /// <summary>弹层/菜单吞掉鼠标消息后，把按键沿状态重新对齐到物理键。</summary>
    public static void ResetButtons()
    {
        bool down = IsLeftButtonDown;
        lock (DeviceGate)
        {
            foreach (DeviceState st in _devices.Values)
                st.LeftDown = down;
        }
    }

    public static void ForgetDevice(IntPtr device)
    {
        lock (DeviceGate)
            _devices.Remove(device);
    }

    /// <summary>
    /// 系统指针模式：坐标直接取 GetCursorPos（真实指针位置，含系统加速），
    /// 这样单鼠标时墨迹跟随可见的系统光标，而不是裸计数累计出来的虚拟位置。
    /// <para>输入线程每个报文都会读它，UI 线程改设置，声明成 volatile 避免读到旧值。</para>
    /// </summary>
    private static volatile bool _useSystemPointerPosition = true;
    /// <summary>
    /// helper 进程可通过该回调从共享内存实时读取宿主的坐标模式设置。
    /// </summary>
    public static Func<bool>? UseSystemPointerPositionProvider { get; set; }

    public static bool UseSystemPointerPosition
    {
        get => _useSystemPointerPosition;
        set => _useSystemPointerPosition = value;
    }

    /// <summary>本次运行里见过的物理鼠标数量（首次上报后才计入，只增不减）。</summary>
    public static int DeviceCount
    {
        get
        {
            lock (DeviceGate)
                return _devices.Count;
        }
    }

    /// <summary>
    /// 最近 <paramref name="windowSeconds"/> 秒内真的有移动/按键的鼠标数量。
    /// <para>多鼠标模式要的是"两只手同时在用"：只见过两个设备不算（远程桌面/虚拟鼠标会注册
    /// 一堆只发空报文的设备），两只要在同一段时间里都动过才算。</para>
    /// </summary>
    public static int ConcurrentActiveCount(double windowSeconds)
    {
        long now = Stopwatch.GetTimestamp();
        long window = (long)(Math.Max(0.0, windowSeconds) * Stopwatch.Frequency);
        lock (DeviceGate)
        {
            int n = 0;
            foreach (DeviceState st in _devices.Values)
                if (st.Moved && now - st.LastActivityTicks <= window)
                    n++;
            return n;
        }
    }

    /// <summary>所有已见鼠标的虚拟位置快照（切换多鼠标时用来立刻摆出软件光标）。</summary>
    public static List<(int Id, int X, int Y)> SnapshotPositions()
    {
        var result = new List<(int, int, int)>(DeviceCount);
        lock (DeviceGate)
        {
            foreach (DeviceState st in _devices.Values)
                result.Add((st.PointerId, st.X, st.Y));
        }
        return result;
    }

    /// <summary>
    /// 从"系统指针"切到"多鼠标软件光标"时重设各设备起点：第一只用真实指针位置，
    /// 其余按序号错开，避免之前的虚拟累计位置突然跳变。
    /// </summary>
    public static void ReseedPositionsFromSystem()
    {
        if (!GetCursorPos(out POINT p))
            return;
        lock (DeviceGate)
        {
            int index = 0;
            foreach (DeviceState st in _devices.Values)
            {
                st.X = p.X + index * 48;
                st.Y = p.Y + index * 48;
                st.Seeded = true;
                index++;
            }
        }
    }

    /// <summary>某个 pointerId 当前的虚拟光标位置（交还系统光标后用它把软件光标摆回原处）。</summary>
    public static bool TryGetPosition(int pointerId, out int x, out int y)
    {
        lock (DeviceGate)
        {
            foreach (DeviceState st in _devices.Values)
            {
                if (st.PointerId != pointerId)
                    continue;
                x = st.X;
                y = st.Y;
                return true;
            }
        }
        x = 0;
        y = 0;
        return false;
    }

    public static bool Register(IntPtr hwnd, out int error)
    {
        var device = new RAWINPUTDEVICE
        {
            usUsagePage = HID_USAGE_PAGE_GENERIC,
            usUsage = HID_USAGE_GENERIC_MOUSE,
            dwFlags = RIDEV_INPUTSINK,
            hwndTarget = hwnd,
        };
        if (RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            _registered = true;
            // 重新注册后设备句柄可能被复用，清空分类缓存重新判一次。
            ResetDeviceKinds();
            error = 0;
            return true;
        }
        error = Marshal.GetLastWin32Error();
        return false;
    }

    public static void Unregister()
    {
        if (!_registered)
            return;
        var device = new RAWINPUTDEVICE
        {
            usUsagePage = HID_USAGE_PAGE_GENERIC,
            usUsage = HID_USAGE_GENERIC_MOUSE,
            dwFlags = RIDEV_REMOVE,
            hwndTarget = IntPtr.Zero,
        };
        RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        _registered = false;
    }

    // ---- 触摸提升副本识别 ----
    // 触摸屏会把主触点再报一份 RAWMOUSE：hDevice=0、绝对坐标、ulExtraInformation 不带
    // 0xFF515700，原始坐标与 HID 接触是同一个屏幕点。本机物理鼠标同样可能是 hDevice=0，
    // 因此不能按句柄判；唯一稳定的依据是"这份绝对坐标来自刚见过的某个 HID 接触"。
    //
    // 两边单位完全不同：HID 接触是设备的逻辑量纲（0..XLogMax，可能是 32767，也可能是像素），
    // 鼠标绝对坐标固定 0..65535。**必须都归一到 0..1 再比**——直接拿原始值相减会在大范围内
    // 误判成提升副本，表现就是"某些区域怎么画都不出墨"。
    private static readonly List<(double NX, double NY)> _touchShadow = new();
    private const int TouchShadowSize = 24;

    /// <summary>
    /// 提升鼠标与 HID 接触的允许偏差（屏幕像素）。提升报文取的是系统最新触点位置，
    /// HID 驱动可能晚一两帧才报上来（实测差 38px），所以不能要求完全重合。
    /// </summary>
    private const int TouchShadowRadiusPx = 48;
    private static bool _promotedDown;

    /// <summary>
    /// 设备分类缓存：一旦确定某句柄是「触摸屏挂出来的鼠标集合」或「真实鼠标」，后续报文直接命中缓存，
    /// 不再逐条做标记位/坐标判定。
    /// <para>触摸屏普遍把触摸和鼠标挂在同一个 VID/PID 下（例如 VID_3632&amp;PID_0203&amp;MI_01），
    /// 因此同一厂商型号的鼠标集合可以确定是触摸提升的来源，比按坐标猜更可靠。</para>
    /// <para>仅当 hDevice 非 0 时可用；报文 hDevice=0 时拿不到设备路径，必须回退到后续判据。</para>
    /// </summary>
    private const byte DeviceKindUnknown = 0;
    private const byte DeviceKindTouchMirror = 1;
    private const byte DeviceKindRealMouse = 2;

    private static readonly Dictionary<IntPtr, byte> _deviceKinds = new();

    private static byte GetDeviceKind(IntPtr hDevice)
    {
        if (hDevice == IntPtr.Zero) return DeviceKindUnknown;

        lock (_deviceKinds)
        {
            if (_deviceKinds.TryGetValue(hDevice, out byte cached))
                return cached;
        }

        byte kind = DeviceKindUnknown;
        string? name = GetDevicePath(hDevice);
        if (!string.IsNullOrEmpty(name) && RawHidTouch.ShareVendorWithTouchDevice(name!))
            kind = DeviceKindTouchMirror;

        lock (_deviceKinds)
            _deviceKinds[hDevice] = kind;

        // 只在新设备首次出现时记一条，便于确认设备判据到底匹配到了什么。
        RawInputDiagnostics.Write($"[鼠标分类] hwnd=0x{hDevice.ToInt64():X} "
            + $"path={name ?? "<null>"} → {(kind == DeviceKindTouchMirror ? "触摸屏鼠标集合" : "未知")}");
        return kind;
    }

    /// <summary>确认是真实鼠标（收到过相对位移），后续不再走提升判定。</summary>
    private static void MarkRealMouse(IntPtr hDevice)
    {
        if (hDevice == IntPtr.Zero) return;
        lock (_deviceKinds)
            _deviceKinds[hDevice] = DeviceKindRealMouse;
    }

    /// <summary>重新注册输入设备时清空分类缓存，避免句柄复用导致误判。</summary>
    private static void ResetDeviceKinds()
    {
        lock (_deviceKinds)
            _deviceKinds.Clear();
        _zeroHandlePromotedHits = 0;
        _zeroHandlePromotedConfirmed = false;
    }

    private static string? GetDevicePath(IntPtr hDevice)
    {
        if (hDevice == IntPtr.Zero) return null;

        uint size = 0;
        GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0) return null;

        // Unicode 版本：pcbSize 以字符为单位。
        IntPtr buffer = Marshal.AllocHGlobal((int)size * 2 + 2);
        try
        {
            if (GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, buffer, ref size) == uint.MaxValue)
                return null;
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // 触摸提升时系统指针会被挪到触点上。记下这个位置：指针还停在那里时，
    // GetCursorPos 反映的是手指而不是鼠标，不能拿来落笔。
    private static int _promotedCursorX, _promotedCursorY;
    private static bool _promotedCursorKnown;

    /// <summary>已经按下、但位置还不可信（等鼠标先动一下）的落笔。</summary>
    private static bool _downPending;

    private static void NotePromotedCursor()
    {
        if (GetCursorPos(out POINT p))
        {
            _promotedCursorX = p.X;
            _promotedCursorY = p.Y;
            _promotedCursorKnown = true;
        }
    }

    /// <summary>HID 帧到达时登记接触位置（归一化），供随后的提升鼠标比对。</summary>
    public static void NoteTouchContacts(IReadOnlyList<RawHidTouch.RawFrame> frames)
    {
        foreach (RawHidTouch.RawFrame frame in frames)
        {
            // CountZero = 设备明确报了"接触数 0"且本帧没有按下的触点 = 整屏抬手。
            // 这一轮的提升报文随之结束，影子必须清掉，否则之后用真正的绝对坐标鼠标
            //（如远程桌面的虚拟鼠标）会被残留影子误吞，表现为"某些区域怎么画都不出墨"。
            if (frame.CountZero)
            {
                _touchShadow.Clear();
                _promotedDown = false;
                continue;
            }
            foreach (RawHidTouch.RawContact c in frame.Contacts)
                NoteTouchPosition(c);
        }
    }

    private static void NoteTouchPosition(RawHidTouch.RawContact c)
    {
        if (c.XLogMax <= 0 || c.YLogMax <= 0)
            return;
        double nx = (double)c.XLogical / c.XLogMax;
        double ny = (double)c.YLogical / c.YLogMax;
        if (nx < 0 || nx > 1 || ny < 0 || ny > 1)
            return;
        if (_touchShadow.Count > 0)
        {
            (double px, double py) = _touchShadow[_touchShadow.Count - 1];
            if (Math.Abs(px - nx) <= 0.0005 && Math.Abs(py - ny) <= 0.0005)
                return;
        }
        _touchShadow.Add((nx, ny));
        if (_touchShadow.Count > TouchShadowSize)
            _touchShadow.RemoveAt(0);
    }

    /// <summary>重置设备/重注册输入源时清掉旧坐标，避免把历史接触当成当前提升。</summary>
    public static void ResetTouchShadow()
    {
        _touchShadow.Clear();
        _promotedDown = false;
        _promotedCursorKnown = false;
        _downPending = false;
    }

    /// <summary>
    /// 这份绝对鼠标坐标是否落在最近的 HID 接触附近（两边都换算到同一个屏幕比例再比）。
    /// </summary>
    private static bool IsTouchShadow(int rawX, int rawY)
    {
        if (_touchShadow.Count == 0)
            return false;
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w <= 0 || h <= 0)
            return false;

        double mx = rawX / 65535.0;
        double my = rawY / 65535.0;
        double rx = (double)TouchShadowRadiusPx / w;
        double ry = (double)TouchShadowRadiusPx / h;
        if (rx <= 0 || ry <= 0)
            return false;

        foreach ((double nx, double ny) in _touchShadow)
        {
            // 按屏幕宽高分别归一，椭圆内即"同一块屏幕像素范围"。
            double dx = (nx - mx) / rx;
            double dy = (ny - my) / ry;
            if (dx * dx + dy * dy <= 1.0)
                return true;
        }
        return false;
    }

    private static Event PromotedEvent(IntPtr device, RAWMOUSE mouse)
    {
        int id = 0, x = 0, y = 0;
        lock (DeviceGate)
        {
            if (_devices.TryGetValue(device, out DeviceState? st))
            {
                id = st.PointerId;
                x = st.X;
                y = st.Y;
            }
        }
        return new Event(device, id, x, y, false, false, false,
            mouse.usButtonFlags, mouse.ulExtraInformation, false,
            mouse.usFlags, mouse.lLastX, mouse.lLastY, false, true);
    }

    /// <summary>只处理鼠标报文；返回 false 表示不是鼠标（交给触摸 HID 解析）。</summary>
    public static bool TryRead(IntPtr lParam, out Event ev, out int error)
    {
        ev = default;
        error = 0;

        uint size = 0;
        uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, header);
        if (size == 0)
            return false;

        if (size > _bufferSize)
        {
            if (_buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(_buffer);
            _buffer = Marshal.AllocHGlobal((int)size);
            _bufferSize = (int)size;
        }
        IntPtr buf = _buffer;
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, header) != size)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            if (Marshal.ReadInt32(buf, 0) != RIM_TYPEMOUSE)
                return false;

            var headerData = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            // RAWINPUTHEADER.dwSize 是整个报文的大小（鼠标报文含头和体共 48 字节），
            // 不是头部大小；数据区起点必须用结构体实际大小 header，否则会越界读到垃圾按钮位。
            var mouse = Marshal.PtrToStructure<RAWMOUSE>(buf + (int)header);

            uint extra = mouse.ulExtraInformation;

            if (headerData.hDevice == IntPtr.Zero)
            {
                if (Interlocked.Increment(ref _zeroHandleReports) == 1)
                {
                    RawInputDiagnostics.Write(
                        "[鼠标分类] 检测到 hDevice=0 的鼠标报文：设备判据不可用，回退驱动标记/坐标影子");
                }
            }

            if (extra == InjectedMarker)
            {
                // 软件合成点击：标记出来交给路由丢弃；不能返回 false，否则会被当成触摸报文。
                ev = new Event(headerData.hDevice, 0, 0, 0, false, false, false,
                    mouse.usButtonFlags, extra, false, mouse.usFlags, mouse.lLastX, mouse.lLastY, true);
                return true;
            }

            // 触摸提升出来的鼠标报文不要，否则 RawInput 触摸 + 提升鼠标会画两遍。
            // 判定按可靠性从高到低：
            //   1) 报文自带 ulExtraInformation = 0xFF515700（标准触摸注入标记）；
            //   2) GetMessageExtraInfo() 带同标记（部分驱动只在这里写）；
            //   3) 设备路径与已登记的触摸数字化器同 VID/PID（触摸屏把鼠标集合挂在同一个复合设备下）；
            //   4) 本机驱动特有标记 usFlags 多出 0x10；
            //   5) 绝对坐标 + 落在 48px 触点影子内（hDevice=0、拿不到设备路径时唯一可用的兜底）。
            // 注意必须返回 true：返回 false 会被画布当成 HID 触摸报文去解析、触发设备重扫。
            bool promotedDown = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0;
            bool promotedUp = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_UP) != 0;
            bool absolute = (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;

            bool promotedByExtra = (extra & 0xFFFFFF00) == 0xFF515700;
            if (promotedByExtra)
            {
                CountPromoted(PromotedFilter.ExtraInfo);
                ConfirmZeroHandleStream(headerData.hDevice, absolute);
                NotePromotedCursor();
                ev = PromotedEvent(headerData.hDevice, mouse);
                return true;
            }

            // 零句柄流定型后的长期屏蔽：确认过来源（阈值见 ConfirmZeroHandleStream）之后，
            // 带 0x10 驱动标记的 hDevice=0 绝对报文直接按提升丢弃，不再逐条跑判据。
            // 必须带 0x10——这是本机触摸提升的指纹（usFlags=0x13）；UU 远程/软件注入的绝对报文
            // 是 0x01/0x03 + 0..65535 归一坐标，不带 0x10，必须放行给真实鼠标路径，否则远程工具全哑。
            if (_zeroHandlePromotedConfirmed && headerData.hDevice == IntPtr.Zero
                && absolute && (mouse.usFlags & 0x10) != 0)
            {
                CountPromoted(PromotedFilter.ZeroHandleLatch);
                if (++_latchDropLogged <= 30)
                    RawInputDiagnostics.Write(
                        $"[Raw鼠标] 定型拦截 flags=0x{mouse.usFlags:X} coord=({mouse.lLastX},{mouse.lLastY}) buttons=0x{mouse.usButtonFlags:X}");
                if (promotedDown) _promotedDown = true;
                else if (promotedUp) _promotedDown = false;
                NotePromotedCursor();
                ev = PromotedEvent(headerData.hDevice, mouse);
                return true;
            }

            // 设备一旦定型就长期生效：命中缓存的触摸屏鼠标集合直接当提升副本丢掉，
            // 已确认的真实鼠标则跳过后面所有提升判据，避免每条报文重复计算。
            byte deviceKind = GetDeviceKind(headerData.hDevice);
            bool promotedByDevice = deviceKind == DeviceKindTouchMirror;

            bool promotedByMessage = false;
            bool promotedMark = false;
            bool promotedByShadow = false;
            if (deviceKind != DeviceKindRealMouse)
            {
                promotedByMessage =
                    ((uint)(GetMessageExtraInfo().ToInt64() & 0xFFFFFF00)) == 0xFF515700;

                // 本机的触摸提升副本有一个稳定标记：usFlags 多出 0x10（实测 0x13 = 绝对 + 虚拟桌面 + 0x10），
                // 而且 lLastX/lLastY 填的是**屏幕像素**。真正的绝对鼠标是 0x3 + 0..65535 归一值，
                // 两者的原始坐标量纲差了 17 倍 —— 之前直接比原始坐标，就把鼠标在左上角那一小块
                // （数值正好落在某个触点的像素坐标附近）误判成提升副本，表现就是"那里画不出墨"。
                promotedMark = absolute && (mouse.usFlags & 0x10) != 0;
                promotedByShadow = absolute
                    && (_promotedDown || IsTouchShadow(mouse.lLastX, mouse.lLastY));
            }

            if (promotedByDevice || promotedByMessage || promotedMark || promotedByShadow)
            {
                // 统计哪一条判据真正拦下的，供 HUD 显示。
                if (promotedByDevice) CountPromoted(PromotedFilter.DevicePath);
                else if (promotedByMessage) CountPromoted(PromotedFilter.MessageExtraInfo);
                else if (promotedMark) CountPromoted(PromotedFilter.DriverMark);
                else CountPromoted(PromotedFilter.TouchShadow);

                if (promotedDown)
                    _promotedDown = true;
                else if (promotedUp)
                    _promotedDown = false;
                ConfirmZeroHandleStream(headerData.hDevice, absolute);
                NotePromotedCursor();
                ev = PromotedEvent(headerData.hDevice, mouse);
                return true;
            }
            // 提升的抬起偶尔是相对报文：清掉锁，但事件本身按真实鼠标继续走（抬起本身无害）。
            if (_promotedDown && promotedUp)
                _promotedDown = false;

            // 相对位移只能由真实鼠标产生（触摸提升永远是绝对坐标）：
            // 一次确认后长期缓存，后续报文直接跳过所有提升判据。
            if (!absolute && (mouse.lLastX != 0 || mouse.lLastY != 0))
                MarkRealMouse(headerData.hDevice);

            DeviceState st = GetDevice(headerData.hDevice);

            // 触摸提升时 Windows 会把系统指针挪到触点上。指针还停在那儿时，
            // GetCursorPos 给的是"手指最后一次的位置"，不是鼠标的位置：
            // 用它落笔就会把新笔画的起点拽到上一笔触摸的尾部（用户看到的就是"两笔首尾相连"）。
            bool staleCursor = false;
            if (GetCursorPos(out POINT cursorNow))
                staleCursor = _promotedCursorKnown
                    && cursorNow.X == _promotedCursorX && cursorNow.Y == _promotedCursorY;

            // 鼠标自己真的动过 = 指针位置已经由鼠标产生，不再是触摸留下的。
            bool moved = mouse.lLastX != 0 || mouse.lLastY != 0;
            bool posValid = moved || !staleCursor;

            UpdatePosition(st, mouse, staleCursor);

            // 系统指针模式：墨迹必须跟着真实光标，不能用裸计数累计（系统加速会导致两者漂移）。
            // 只有"指针可信"时才采用它：停在触点上的那个坐标属于触摸，不属于鼠标。
            bool useSystemPointer = UseSystemPointerPositionProvider?.Invoke()
                ?? UseSystemPointerPosition;
            if (useSystemPointer && !staleCursor && GetCursorPos(out POINT systemPoint))
            {
                st.X = systemPoint.X;
                st.Y = systemPoint.Y;
            }

            bool down = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0;
            bool up = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_UP) != 0;
            if (down) st.LeftDown = true;
            else if (up) st.LeftDown = false;

            // 按下了但位置不可信（鼠标压在触摸留下的指针位置上、自己还没动过）：
            // 先记账不落笔，等第一个可信位置再补这次落笔 —— 宁可晚一帧，也不能从上一笔的尾部起笔。
            if (_downPending)
            {
                if (posValid && !up)
                {
                    _downPending = false;
                    down = true;
                }
                else
                {
                    if (up || !st.LeftDown)
                        _downPending = false;
                    ev = new Event(headerData.hDevice, st.PointerId, st.X, st.Y, false, false, false,
                        mouse.usButtonFlags, extra, st.LeftDown,
                        mouse.usFlags, mouse.lLastX, mouse.lLastY, false);
                    return true;
                }
            }
            else if (down && !posValid)
            {
                _downPending = true;
                ev = new Event(headerData.hDevice, st.PointerId, st.X, st.Y, false, false, false,
                    mouse.usButtonFlags, extra, st.LeftDown,
                    mouse.usFlags, mouse.lLastX, mouse.lLastY, false);
                return true;
            }

            ev = new Event(headerData.hDevice, st.PointerId, st.X, st.Y,
                down, up, !down && !up, mouse.usButtonFlags, extra, st.LeftDown,
                mouse.usFlags, mouse.lLastX, mouse.lLastY, false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.HResult;
            return false;
        }
    }

    private static DeviceState GetDevice(IntPtr device)
    {
        lock (DeviceGate)
        {
            if (_devices.TryGetValue(device, out DeviceState? state))
                return state;

            state = new DeviceState
            {
                PointerId = _nextPointerId == 0 ? 0 : -_nextPointerId,
                X = GetSystemMetrics(0) / 2,
                Y = GetSystemMetrics(1) / 2,
            };
            _nextPointerId++;
            _devices[device] = state;
            return state;
        }
    }

    private static void UpdatePosition(DeviceState st, RAWMOUSE mouse, bool staleCursor)
    {
        bool absolute = (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;
        bool carried = mouse.lLastX != 0 || mouse.lLastY != 0 || mouse.usButtonFlags != 0;
        if (carried)
        {
            st.Moved = true;
            st.LastActivityTicks = Stopwatch.GetTimestamp();
        }

        // 相对设备先定起点再叠加本次增量，否则第一帧的位移会被起点覆盖掉。
        if (!st.Seeded)
        {
            st.Seeded = true;
            // 绝对设备报的就是屏幕坐标，不需要起点。
            if (!absolute)
            {
                // 第一只鼠标从系统光标位置起步；后续鼠标按设备序号错开（没有独立系统光标）。
                if (_devices.Count == 1 && GetCursorPos(out POINT p))
                {
                    st.X = p.X;
                    st.Y = p.Y;
                }
                else
                {
                    st.X += (_devices.Count - 1) * 48;
                    st.Y += (_devices.Count - 1) * 48;
                }
            }
        }

        if (absolute)
        {
            if (mouse.lLastX == 0 && mouse.lLastY == 0)
            {
                // 绝对设备的 (0,0) 是"本次没有有效坐标"的空报文（UU 远程等虚拟鼠标就只发这个），
                // 不能当成真的左上角：否则位置被钉在原点，只能在屏幕左上角那一小块里落墨。
                // 指针刚被触摸挪到触点上时同样不能用它 —— 那属于手指，不属于鼠标。
                if (!staleCursor && GetCursorPos(out POINT real))
                {
                    st.X = real.X;
                    st.Y = real.Y;
                }
                return;
            }

            int ox = 0, oy = 0, w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            if ((mouse.usFlags & MOUSE_VIRTUAL_DESKTOP) != 0)
            {
                ox = GetSystemMetrics(76);
                oy = GetSystemMetrics(77);
                w = GetSystemMetrics(78);
                h = GetSystemMetrics(79);
            }
            st.X = ox + (int)((long)mouse.lLastX * w / 65535);
            st.Y = oy + (int)((long)mouse.lLastY * h / 65535);
        }
        else
        {
            st.X += mouse.lLastX;
            st.Y += mouse.lLastY;
        }

        int left = GetSystemMetrics(76);
        int top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78);
        int height = GetSystemMetrics(79);
        if (width > 0 && height > 0)
        {
            st.X = RawInputMath.Clamp(st.X, left, left + width - 1);
            st.Y = RawInputMath.Clamp(st.Y, top, top + height - 1);
        }
    }

    /// <summary>
    /// 共享内存模式下，helper 已完成分类和坐标计算；宿主用事件中的最终值同步本地设备表，
    /// 让 DeviceCount / 并发鼠标数 / 软件光标位置等现有逻辑保持可用。
    /// </summary>
    public static void ObserveExternalEvent(Event ev, long ticks = 0)
    {
        lock (DeviceGate)
        {
            if (!_devices.TryGetValue(ev.Device, out DeviceState? state))
            {
                state = new DeviceState { PointerId = ev.PointerId };
                _devices[ev.Device] = state;
            }

            state.PointerId = ev.PointerId;
            state.X = ev.X;
            state.Y = ev.Y;
            state.LeftDown = ev.LeftDown;
            state.Seeded = true;
            if (ev.Down || ev.Up || ev.Move || ev.RawX != 0 || ev.RawY != 0
                || ev.ButtonFlags != 0)
            {
                state.Moved = true;
                state.LastActivityTicks = ticks > 0 ? ticks : Stopwatch.GetTimestamp();
            }
        }
    }
}
