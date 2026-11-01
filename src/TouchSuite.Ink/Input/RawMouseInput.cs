using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// 鼠标 RawInput（预解析）：不自己解 HID 报告，直接用系统给的 RAWMOUSE。
/// 触摸仍由 <see cref="RawHidTouch"/> 自解析；两者都从 WM_INPUT 进来。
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

    public readonly record struct Event(int X, int Y, bool Down, bool Up, bool Move, ushort ButtonFlags, uint Extra, bool LeftDown);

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
        // usButtonFlags/usButtonData 与 ulButtons 共用偏移 4 的 union。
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

    private static bool _registered;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool _leftDown;

    public static bool IsLeftButtonDown => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    /// <summary>弹层/菜单吞掉鼠标消息后，把按键沿状态重新对齐到物理键。</summary>
    public static void ResetButtons() => _leftDown = IsLeftButtonDown;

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

        IntPtr buf = Marshal.AllocHGlobal((int)size);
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
            var mouse = Marshal.PtrToStructure<RAWMOUSE>(buf + (int)headerData.dwSize);

            // RAWMOUSE 的按钮位在不同驱动/合并报文里偶尔只给 Move；
            // 用按键状态补出按下/抬起沿，避免丢 Down/Up。
            bool keyDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            bool down = keyDown && !_leftDown;
            bool up = !keyDown && _leftDown;
            _leftDown = keyDown;

            // 触摸提升出来的鼠标报文不要，否则 RawInput 触摸 + 提升鼠标会画两遍。
            uint extra = mouse.ulExtraInformation;
            if ((extra & 0xFFFFFF00) == 0xFF515700)
                return false;

            // RAWMOUSE 只有相对位移；位置统一用当前光标（屏幕像素），和 WPF 鼠标路径一致。
            if (!GetCursorPos(out POINT p))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            ev = new Event(p.X, p.Y, down, up, !down && !up, mouse.usButtonFlags, extra, keyDown);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.HResult;
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
