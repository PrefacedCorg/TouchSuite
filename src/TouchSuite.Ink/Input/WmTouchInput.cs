using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// 笔/手指的输入源。三条路各有明确的适用区间，由 <see cref="InkInputSource"/> 选择，
/// Auto 按系统版本自动落到最合适的一条，也可以在设置里手动固定（用于排查/回归）：
///
/// <list type="table">
/// <item><term>RawInput</term><description>XP/Vista 唯一可用；靠 RIDEV_INPUTSINK 收全量 HID 报文，
/// 不受窗口 z 序/命中测试影响，是最后的兜底。</description></item>
/// <item><term>WmTouch</term><description>Win7 的正路。RegisterTouchWindow + WM_TOUCH，
/// 是 Win8 之前系统提供的多点触摸接口。</description></item>
/// <item><term>Pointer</term><description>Win8+ 的正路。WM_POINTER，时间戳是真实 QPC、
/// pointerId 天然稳定、能拿到笔的倾斜与笔尾。</description></item>
/// </list>
/// </summary>
internal enum InkInputSource
{
    /// <summary>按系统版本自动选（Win8+ → Pointer，Win7 → WmTouch，更早 → RawInput）。</summary>
    Auto = 0,
    /// <summary>强制 WM_POINTER（Win8+）。</summary>
    Pointer = 1,
    /// <summary>强制 WM_TOUCH（Win7）。</summary>
    WmTouch = 2,
    /// <summary>强制 RawInput HID 自解析（XP/Vista，或任何版本上的兜底）。</summary>
    RawInput = 3,
}

/// <summary>
/// WM_TOUCH 解码（Win7 的触摸接口）。
///
/// <para><b>为什么不复用 <see cref="PointerInput"/></b>：WM_TOUCH 给的是 TOUCHINPUT 数组，
/// 身份是 dwID（按下期间稳定）、坐标是"相对窗口客户区的百分之一毫米"，
/// 必须在窗口内用 GetTouchInputInfo 取，语义和 POINTER_INFO 完全不同。</para>
///
/// <para><b>为什么它比 Pointer 可靠</b>：WM_TOUCH 只要求窗口调用过 RegisterTouchWindow，
/// 不参与 pointer 的"命中窗口"路由，所以不会被盖在上面的墨迹窗口拦掉。</para>
/// </summary>
internal sealed class WmTouchInput
{
    private const int WM_TOUCH = 0x0240;

    private const uint TOUCHEVENTF_MOVE = 0x0001;
    private const uint TOUCHEVENTF_DOWN = 0x0002;
    private const uint TOUCHEVENTF_UP = 0x0004;
    private const uint TOUCHEVENTF_INRANGE = 0x0008;
    private const uint TOUCHEVENTF_PRIMARY = 0x0010;
    private const uint TOUCHEVENTF_PALM = 0x0080;

    private const uint TOUCHINPUTMASKF_CONTACTAREA = 0x0004;
    private const uint TOUCHINPUTMASKF_PRESSURE = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    private struct TOUCHINPUT
    {
        public int X, Y;
        public IntPtr hSource;
        public uint dwID;
        public uint dwFlags;
        public uint dwMask;
        public int dwTime;
        public IntPtr dwExtraInfo;
        public uint cxContact;
        public uint cyContact;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterTouchWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterTouchWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetTouchInputInfo(IntPtr hTouchInput, uint count,
        [Out] TOUCHINPUT[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseTouchInputHandle(IntPtr hTouchInput);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    // TOUCH_DEFAULT = 0（不是 TWF_WANTPALM=2：那个是给手掌抑制用的，
    // 我们自己做掌擦，交给系统会把"手掌按住"当成一直不抬手）。
    private const uint TOUCH_DEFAULT = 0;

    private readonly Dictionary<uint, int> _stable = new();
    private readonly Stack<int> _free = new();
    private int _next = 1;
    private IntPtr _hwnd;

    public bool Enabled { get; private set; }

    /// <summary>窗口句柄（客户区坐标换算要用）。</summary>
    public void Enable(IntPtr hwnd)
    {
        _hwnd = hwnd;
        if (hwnd != IntPtr.Zero && RegisterTouchWindow(hwnd, TOUCH_DEFAULT))
        {
            Enabled = true;
            Log.Write($"[WM_TOUCH] RegisterTouchWindow(hwnd=0x{hwnd.ToInt64():X}) 成功");
        }
        else
        {
            Enabled = false;
            Log.Write($"[WM_TOUCH] RegisterTouchWindow 失败 win32={Marshal.GetLastWin32Error()}");
        }
    }

    public void Disable()
    {
        if (_hwnd != IntPtr.Zero && Enabled)
            UnregisterTouchWindow(_hwnd);
        Enabled = false;
        _hwnd = IntPtr.Zero;
    }

    public void Reset()
    {
        _stable.Clear();
        _free.Clear();
        _next = 1;
    }

    /// <summary>
    /// 处理 WM_TOUCH。返回 true 表示这条消息已被消费（必须调 DefWindowProc 之外不再处理，
    /// 否则系统会一直保留这块触摸缓冲）。
    /// </summary>
    public bool HandleMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam,
        List<ContactTracker.ContactEvent> outEvents)
    {
        if (!Enabled || msg != WM_TOUCH)
            return false;

        uint count = (uint)(wParam.ToInt64() & 0xFFFF);
        if (count == 0)
            return true;

        var inputs = new TOUCHINPUT[count];
        if (!GetTouchInputInfo(lParam, count, inputs, Marshal.SizeOf<TOUCHINPUT>()))
        {
            Log.Write($"[WM_TOUCH] GetTouchInputInfo 失败 win32={Marshal.GetLastWin32Error()}");
            return true;
        }

        try
        {
            int screenW = Math.Max(1, GetSystemMetrics(0));
            int screenH = Math.Max(1, GetSystemMetrics(1));

            foreach (TOUCHINPUT t in inputs)
            {
                // 坐标单位是"百分之一毫米"，必须先换算成像素。
                float px = t.X / 100f / 25.4f * 96f;
                float py = t.Y / 100f / 25.4f * 96f;

                float w = 0f, h = 0f;
                if ((t.dwMask & TOUCHINPUTMASKF_CONTACTAREA) != 0)
                {
                    w = t.cxContact / 100f / 25.4f * 96f;
                    h = t.cyContact / 100f / 25.4f * 96f;
                }
                // 没有压感字段可用（TOUCHINPUT 的 dwMask 里 PRESSURE 极少数驱动才给），
                // 按全压感处理，让笔宽走固定宽度那一档。
                float pressure = 1f;

                ContactTracker.Kind kind;
                if ((t.dwFlags & TOUCHEVENTF_DOWN) != 0)
                    kind = ContactTracker.Kind.Down;
                else if ((t.dwFlags & TOUCHEVENTF_UP) != 0)
                    kind = ContactTracker.Kind.Up;
                else if ((t.dwFlags & TOUCHEVENTF_MOVE) != 0)
                    kind = ContactTracker.Kind.Move;
                else
                    continue;

                if (kind == ContactTracker.Kind.Down)
                {
                    int sid = _free.Count > 0 ? _free.Pop() : _next++;
                    _stable[t.dwID] = sid;
                }

                if (!_stable.TryGetValue(t.dwID, out int stableId))
                    continue;

                outEvents.Add(new ContactTracker.ContactEvent(stableId, kind, px, py, w, h, pressure));

                if (kind == ContactTracker.Kind.Up)
                {
                    _stable.Remove(t.dwID);
                    _free.Push(stableId);
                }
            }
        }
        finally
        {
            CloseTouchInputHandle(lParam);
        }
        return true;
    }

    /// <summary>
    /// 自动模式按系统版本选输入源：
    /// <list type="bullet">
    /// <item>XP / Vista → <see cref="InkInputSource.RawInput"/>（这两代没有 WM_TOUCH）</item>
    /// <item>Win7 → <see cref="InkInputSource.WmTouch"/>（WM_TOUCH 正是 Win7 的多点触摸接口）</item>
    /// <item>Win8+ → <see cref="InkInputSource.Pointer"/>（WM_POINTER 是 Win8 起的正式接口）</item>
    /// </list>
    ///
    /// <para><b>注意（尚未实测）</b>：本项目的墨迹层是一个 <c>WS_EX_TOPMOST</c> 覆盖全屏的
    /// 独立窗口，跑在渲染线程上；<c>HTTRANSPARENT</c> 只在<b>同一线程</b>的窗口之间往下传，
    /// 因此 Pointer / WM_TOUCH 这类"由系统按命中测试投递"的输入源，
    /// <b>有可能被这层窗口挡掉</b>。用 <c>InitializeTouchInjection</c> 注入触摸
    /// 没法验证这一点（注入合成的是 pointer 事件，不产生 HID 报文，
    /// 连 RawInput 那条路都收不到），必须在真实触摸屏上试。</para>
    ///
    /// <para>万一某台机器上 Pointer / WM_TOUCH 画不出来，用
    /// <c>--rawinput</c> 或设置里的 InputSource=3 立刻切回可用路径。</para>
    /// </summary>
    public static InkInputSource ResolveAuto()
    {
        // ⚠ Auto 一律落到 RawInput。
        //
        // 原因不是"保守"，是另外两条路在本项目的窗口结构下<b>目前收不到报文</b>：
        // 墨迹层是 WS_EX_TOPMOST 的全屏窗口，WPF 主窗又是 AllowsTransparency 的分层窗口，
        // Pointer / WM_TOUCH 由系统按命中测试投递，会被这套窗口栈挡掉。
        // 用 InitializeTouchInjection 注入也测不出来（注入只合成 pointer 事件、不产生 HID 报文），
        // 所以没法在这里替你验证 —— 只能让你在真机上用设置页逐个试。
        //
        // 版本映射仍然保留（见下），只是不再作为默认值：用户在设置页明确选了才走。
        //   Win7  → WmTouch
        //   Win8+ → Pointer
        return InkInputSource.RawInput;
    }

    /// <summary>按系统版本推荐的输入源（仅用于设置页提示，不作为默认行为）。</summary>
    public static InkInputSource RecommendByVersion()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return InkInputSource.Pointer;     // Win8+
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
            return InkInputSource.WmTouch;     // Win7
        return InkInputSource.RawInput;        // XP / Vista
    }
}
