using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>本项目用到的 Win32 最小集合（窗口、样式、虚拟屏幕尺寸、鼠标穿透）。</summary>
internal static class Win32
{
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_LAYERED = 0x00080000;

    public const int GWL_EXSTYLE = -20;

    public const int SW_HIDE = 0;
    public const int SW_SHOWNOACTIVATE = 4;

    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>命中测试：让窗口对鼠标"不存在"，点击落到它下面的窗口。</summary>
    public const int WM_NCHITTEST = 0x0084;
    public static readonly IntPtr HTTRANSPARENT = new(-1);

    /// <summary>RawInput 报文消息：由注册时指定的 hwndTarget 接收。</summary>
    public const int WM_INPUT = 0x00FF;

    /// <summary>系统设置变化广播（换指针方案、换主题等）。</summary>
    public const int WM_SETTINGCHANGE = 0x001A;

    // ---- SetWindowPos ----
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    // ---- 触摸 / 笔 ----
    public const int WM_POINTERENTER = 0x0249;
    public const int WM_POINTERLEAVE = 0x024A;
    public const int WM_TOUCH = 0x0240;
    public const int WM_POINTERUPDATE = 0x0245;
    public const int WM_POINTERDOWN = 0x0246;
    public const int WM_POINTERUP = 0x0247;

    /// <summary>
    /// RegisterTouchWindow：让指定窗口接收 WM_TOUCH（Win7+）。
    /// 是按<b>窗口</b>注册的，所以哪张窗口在最上层、会先拿到触摸，就得注册哪张。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterTouchWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterTouchWindow(IntPtr hwnd);

    // RegisterWindowMessageW 已有声明（见上方 WM_INPUT 附近），这里不重复。

    /// <summary>窗口过程指针的索引（64 位取 GWLP_WNDPROC）。</summary>
    public const int GWLP_WNDPROC = -4;

    public delegate IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    // 注意：必须显式 Unicode —— 结构体里的字符串字段默认按 ANSI 编组，
    // 那样 RegisterClassW 注册进去的是乱码名字，CreateWindowExW 会报 1407（找不到窗口类）。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassW(ref WNDCLASS wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    public static extern IntPtr CallWindowProc(IntPtr prevWndProc, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? moduleName);

    /// <summary>
    /// Win7 兜底：manifest 里的 <c>dpiAware=true/pm</c> 只有 Win8.1+ 认，Win7 会当成未声明，
    /// 进程一旦是"DPI 不感知"，GetSystemMetrics 拿到虚拟化尺寸、RawInput 给物理像素，墨迹层就会错位。
    /// 必须在任何窗口创建之前调用；已经是感知状态时调用无效（不影响 Win10+ 的 PerMonitorV2）。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetProcessDPIAware();

    /// <summary>桌面组合（Aero）是否开启。Win8 起恒为开启；Win7 关掉 Aero 时 WPF 透明窗会变黑底。</summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmIsCompositionEnabled(out int enabled);

    // ---- 独立鼠标输入线程：消息队列 ----

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegisterWindowMessageW(string lpString);
}
