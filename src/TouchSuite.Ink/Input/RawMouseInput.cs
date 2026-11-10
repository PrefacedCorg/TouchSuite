using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// 鼠标 RawInput（预解析）：不自己解 HID 报告，直接用系统给的 RAWMOUSE。
/// 按 hDevice 区分物理鼠标，每只鼠标独立累计虚拟光标位置和按键状态。
/// </summary>
internal static class RawMouseInput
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

    /// <summary>
    /// 一条已解析的鼠标报文。<c>Ticks</c> 是解析时刻的 QPC：独立输入线程一收到就记，
    /// UI 线程批量处理时用它还原真实采样间隔，否则一批事件会拿到同一个时刻、建模整个失效。
    /// </summary>
    public readonly record struct Event(IntPtr Device, int PointerId,
        int X, int Y, bool Down, bool Up, bool Move,
        ushort ButtonFlags, uint Extra, bool LeftDown,
        ushort Flags = 0, int RawX = 0, int RawY = 0, bool Injected = false, long Ticks = 0);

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
    }

    private static readonly Dictionary<IntPtr, DeviceState> _devices = new();

    /// <summary>_devices 跨线程访问（输入线程解析 / UI 线程查询），所有访问都走这把锁。</summary>
    private static readonly object DeviceGate = new();
    private static int _nextPointerId;
    private static bool _registered;

    /// <summary>
    /// GetRawInputData 的复用缓冲：高回报率鼠标（800~1000Hz）每秒上千条报文，
    /// 每条都 AllocHGlobal/FreeHGlobal 会把线程拖慢，这里只增不减。
    /// <para>鼠标在独立输入线程解析、触摸在 UI 线程解析，两边的窗口过程都会调 TryRead，
    /// 所以缓冲必须是<b>每线程</b>一份，否则两个线程会写同一块内存。</para>
    /// </summary>
    [ThreadStatic] private static IntPtr _buffer;
    [ThreadStatic] private static int _bufferSize;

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
            long ticks = Stopwatch.GetTimestamp();
            if (extra == InjectedMarker)
            {
                // 软件合成点击：标记出来交给路由丢弃；不能返回 false，否则会被当成触摸报文。
                ev = new Event(headerData.hDevice, 0, 0, 0, false, false, false,
                    mouse.usButtonFlags, extra, false, mouse.usFlags, mouse.lLastX, mouse.lLastY, true, ticks);
                return true;
            }
            // 触摸提升出来的鼠标报文不要，否则 RawInput 触摸 + 提升鼠标会画两遍。
            if ((extra & 0xFFFFFF00) == 0xFF515700)
                return false;

            // 还有一类提升鼠标不带 0xFF515700 标记（部分触摸屏驱动直接合成绝对坐标鼠标）：
            // hDevice 为空（系统合成，没有设备句柄）+ 绝对坐标模式（真实鼠标永远报相对位移）。
            // 它和 HID 触摸是同一根手指的两份报告，而且搬到独立输入线程后是攒批投递的，
            // 落笔时取到的指针位置可能已经晚了十几毫秒 —— 多出来的这一笔会从上一笔的尾部
            // 斜穿到当前落笔点，看起来就是"两笔被一条直线连起来"。
            if (headerData.hDevice == IntPtr.Zero && (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0)
                return false;

            DeviceState st = GetDevice(headerData.hDevice);
            UpdatePosition(st, mouse);

            // 系统指针模式：墨迹必须跟着真实光标，不能用裸计数累计（系统加速会导致两者漂移）。
            if (UseSystemPointerPosition && GetCursorPos(out POINT systemPoint))
            {
                st.X = systemPoint.X;
                st.Y = systemPoint.Y;
            }

            bool down = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0;
            bool up = (mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_UP) != 0;
            if (down) st.LeftDown = true;
            else if (up) st.LeftDown = false;

            ev = new Event(headerData.hDevice, st.PointerId, st.X, st.Y,
                down, up, !down && !up, mouse.usButtonFlags, extra, st.LeftDown,
                mouse.usFlags, mouse.lLastX, mouse.lLastY, false, ticks);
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

    private static void UpdatePosition(DeviceState st, RAWMOUSE mouse)
    {
        bool absolute = (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;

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
            st.X = Math.Clamp(st.X, left, left + width - 1);
            st.Y = Math.Clamp(st.Y, top, top + height - 1);
        }
    }
}
