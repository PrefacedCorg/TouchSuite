using System.Runtime.InteropServices;

namespace TouchSuite.RawInput;

/// <summary>
/// 键盘 RawInput（预解析）：注册通用桌面 Keyboard usage，直接读取系统给出的 RAWKEYBOARD。
/// </summary>
public static class RawKeyboardInput
{
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIND_TYPE_KEYBOARD = 1;
    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;

    private const ushort RI_KEY_BREAK = 0x01;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    /// <summary>一条已解析的键盘报文。VKey / MakeCode 均保持系统原值。</summary>
    public readonly record struct Event(
        IntPtr Device, ushort MakeCode, ushort Flags, ushort VKey,
        uint Message, uint ExtraInformation)
    {
        public bool IsKeyUp => (Flags & RI_KEY_BREAK) != 0;
        public bool IsExtended => (Flags & 0x02) != 0;
        public bool IsE1 => (Flags & 0x04) != 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    private static readonly object Gate = new();
    private static IntPtr _buffer;
    private static int _bufferSize;
    private static bool _registered;

    public static bool Register(IntPtr hwnd, out int error)
    {
        var device = new RAWINPUTDEVICE
        {
            usUsagePage = HID_USAGE_PAGE_GENERIC,
            usUsage = HID_USAGE_GENERIC_KEYBOARD,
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
            usUsage = HID_USAGE_GENERIC_KEYBOARD,
            dwFlags = RIDEV_REMOVE,
            hwndTarget = IntPtr.Zero,
        };
        RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        _registered = false;
    }

    /// <summary>只处理键盘报文；返回 false 表示不是 RAWKEYBOARD。</summary>
    public static bool TryRead(IntPtr lParam, out Event ev, out int error)
    {
        ev = default;
        error = 0;

        uint size = 0;
        uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, header);
        if (size == 0)
            return false;

        lock (Gate)
        {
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

                if (Marshal.ReadInt32(buf, 0) != RIND_TYPE_KEYBOARD)
                    return false;

                var headerData = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
                var keyboard = Marshal.PtrToStructure<RAWKEYBOARD>(buf + (int)header);
                ev = new Event(headerData.hDevice, keyboard.MakeCode, keyboard.Flags,
                    keyboard.VKey, keyboard.Message, keyboard.ExtraInformation);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.HResult;
                return false;
            }
        }
    }
}
