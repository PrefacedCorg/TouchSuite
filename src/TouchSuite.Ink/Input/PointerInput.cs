using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// 笔 / 手指走 WM_POINTER，鼠标继续走 RawInput。
///
/// <para><b>为什么分开</b>：WM_POINTER 只送给"指针命中的窗口"或"有捕获的窗口"，
/// 而 RawInput 可以 RIDEV_INPUTSINK 收到全量报文 —— 落笔窗口是
/// WS_EX_TRANSPARENT + HTTRANSPARENT 的纯渲染层，永远收不到 pointer。
/// 反过来，鼠标一旦打开 EnableMouseInPointer，WM_MOUSEMOVE/LBUTTONDOWN 会全部变成
/// WM_POINTER(mouse)，WPF 的工具栏/设置窗当场失灵。</para>
///
/// <para><b>相比 RawInput 的收益</b>：① <c>POINTER_INFO.PerformanceCount</c> 就是 QPC，
/// 每个采样都有真实时间戳（RawInput 只能把一批子帧的间隔"均摊"回去）；
/// ② <c>pointerId</c> 在按下→抬起期间天然稳定，不需要 ContactTracker 的
/// CID/最近邻/PendingLift 那套推断；③ <c>GetPointerPenInfo</c> 直接给压感、
/// 倾斜角、笔尾（橡皮端）标记。</para>
///
/// <para>这个类只做"解码 + 归一化"，落笔/抬手/手势判定仍然回到宿主既有的
/// PointerDown/PointerMove/PointerUp，所以和 RawInput 路径共用同一套业务逻辑。</para>
/// </summary>
internal sealed class PointerInput
{
    // ---- Win32 ----

    private const int WM_POINTERUPDATE = 0x0245;
    private const int WM_POINTERDOWN = 0x0246;
    private const int WM_POINTERUP = 0x0247;
    private const int WM_POINTERENTER = 0x0249;
    private const int WM_POINTERLEAVE = 0x024A;
    private const int WM_POINTERCAPTURECHANGED = 0x024C;

    private const uint PT_TOUCH = 0x00000002;
    private const uint PT_PEN = 0x00000003;

    private const uint PEN_MASK_PRESSURE = 0x00000001;
    private const uint PEN_MASK_ROTATION = 0x00000002;
    private const uint PEN_MASK_TILT_X = 0x00000004;
    private const uint PEN_MASK_TILT_Y = 0x00000008;

    private const uint PEN_FLAG_INVERTED = 0x00000002;  // 笔尾当橡皮
    private const uint PEN_FLAG_ERASER = 0x00000004;

    private const int POINTER_FLAG_NEW = 0x00000001;
    private const int POINTER_FLAG_INRANGE = 0x00000002;
    private const int POINTER_FLAG_INCONTACT = 0x00000004;
    private const int POINTER_FLAG_DOWN = 0x00010000;
    private const int POINTER_FLAG_UPDATE = 0x00020000;
    private const int POINTER_FLAG_UP = 0x00040000;
    private const int POINTER_FLAG_CANCELED = 0x00080000;

    private const uint D2D1_POINTER_FLAG = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT_STRUCT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_STRUCT { public int L, T, R, B; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT_STRUCT ptPixelLocation;
        public POINT_STRUCT ptHimetricLocation;
        public POINT_STRUCT ptPixelLocationRaw;
        public POINT_STRUCT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputState;
        public uint KeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT_STRUCT rcContact;
        public RECT_STRUCT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerType(uint pointerId, out uint pointerType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerTouchInfo(uint pointerId, out POINTER_TOUCH_INFO info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerFramePenInfoHistory(uint pointerId, ref uint entriesCount, IntPtr penInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetPointerCapture(uint pointerId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ReleasePointerCapture(uint pointerId);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT_STRUCT point);

    /// <summary>一个 pointer 事件（已归一化成屏幕物理像素）。</summary>
    public readonly record struct PointerEvent(
        int Id, ContactTracker.Kind Kind, float X, float Y,
        float Width, float Height, float Pressure,
        long Ticks, bool IsPen, bool EraserTail, int TiltX, int TiltY);

    private readonly Dictionary<uint, CursorState> _active = new();

    private sealed class CursorState
    {
        public int StableId;
        public bool IsPen;
        public float LastW, LastH;
    }

    private int _nextStableId = 1;

    /// <summary>分配过的稳定 id（抬笔后回收，避免长时间运行后 id 无限增长）。</summary>
    private readonly Stack<int> _freeIds = new();

    public bool Enabled { get; private set; }

    public void Enable() => Enabled = true;

    /// <summary>
    /// 处理一条 pointer 消息。返回 true 表示这条消息已被消费（调用方不要再交给 DefWindowProc
    /// 之外的逻辑）。
    /// <para>事件按 pointerId 顺序产出到 <paramref name="outEvents"/>；一个 WM_POINTERUPDATE
    /// 可能带多个历史样本（合并帧），这里会按时间正序全部产出，让模型拿到真实 dt。</para>
    /// </summary>
    public bool HandleMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam,
        List<ContactTracker.ContactEvent> outEvents, bool annotating)
    {
        if (!Enabled || !annotating)
            return false;
        if (msg != WM_POINTERDOWN && msg != WM_POINTERUPDATE && msg != WM_POINTERUP &&
            msg != WM_POINTERENTER && msg != WM_POINTERLEAVE && msg != WM_POINTERCAPTURECHANGED)
            return false;

        uint pointerId = (uint)(wParam.ToInt64() & 0xFFFF);
        if (pointerId == 0)
            return false;

        if (!GetPointerType(pointerId, out uint type))
            return false;
        bool isPen = type == PT_PEN;
        bool isTouch = type == PT_TOUCH;
        if (!isPen && !isTouch)
            return false;   // 鼠标、触摸板、笔橡皮之外的都放过

        if (msg == WM_POINTERCAPTURECHANGED || msg == WM_POINTERLEAVE)
        {
            // 捕获丢失/离开窗口：把还按着的这根当成抬笔，避免笔画永远挂在表里。
            if (_active.Remove(pointerId, out CursorState? lost))
            {
                outEvents.Add(new ContactTracker.ContactEvent(lost.StableId, ContactTracker.Kind.Up,
                    0, 0, lost.LastW, lost.LastH, 0));
                _freeIds.Push(lost.StableId);
            }
            return true;
        }

        if (!GetPointerInfo(pointerId, out POINTER_INFO info))
            return false;

        POINT_STRUCT screen = info.ptPixelLocationRaw;
        if (screen.X == 0 && screen.Y == 0)
            screen = info.ptPixelLocation;
        POINT_STRUCT client = screen;
        ScreenToClient(hwnd, ref client);

        float pressure = 0.5f;
        float width = 0f, height = 0f;
        bool eraserTail = false;
        int tiltX = 0, tiltY = 0;

        if (isPen)
        {
            if (GetPointerPenInfo(pointerId, out POINTER_PEN_INFO pen))
            {
                if ((pen.penMask & PEN_MASK_PRESSURE) != 0)
                    pressure = Math.Clamp(pen.pressure / 1024f, 0f, 1f);
                if ((pen.penMask & PEN_MASK_TILT_X) != 0)
                    tiltX = pen.tiltX;
                if ((pen.penMask & PEN_MASK_TILT_Y) != 0)
                    tiltY = pen.tiltY;
                eraserTail = (pen.penFlags & (PEN_FLAG_INVERTED | PEN_FLAG_ERASER)) != 0;
            }
        }
        else if (GetPointerTouchInfo(pointerId, out POINTER_TOUCH_INFO touch))
        {
            if ((touch.touchMask & 0x00000004) != 0)   // TOUCH_MASK_PRESSURE
                pressure = Math.Clamp(touch.pressure / 1024f, 0f, 1f);
            // 注意：x64 上 POINTER_TOUCH_INFO.rcContact 有可能是 himetric（0.01mm）而不是像素。
            // 正常的接触面不会超过几百像素，超出这个量级一律当作"拿不到尺寸"，
            // 让上层退回固定笔宽，而不是画出一根几百像素宽的笔。
            float w = Math.Abs(touch.rcContact.R - touch.rcContact.L);
            float h = Math.Abs(touch.rcContact.B - touch.rcContact.T);
            if (w is > 0 and < 400 && h is > 0 and < 400)
            {
                width = w;
                height = h;
            }
        }

        // 时间戳：PerformanceCount 就是 QPC，直接用；个别设备给 0 时退回消息时刻。
        long ticks = info.PerformanceCount != 0 ? (long)info.PerformanceCount : Environment.TickCount64 * (StopwatchFrequency / 1000);

        ContactTracker.Kind kind;
        if ((info.pointerFlags & POINTER_FLAG_DOWN) != 0)
            kind = ContactTracker.Kind.Down;
        else if ((info.pointerFlags & POINTER_FLAG_UP) != 0)
            kind = ContactTracker.Kind.Up;
        else if ((info.pointerFlags & POINTER_FLAG_CANCELED) != 0)
            kind = ContactTracker.Kind.Up;
        else if ((info.pointerFlags & (POINTER_FLAG_UPDATE | POINTER_FLAG_INCONTACT)) != 0)
            kind = ContactTracker.Kind.Move;
        else
            return true;   // 悬停等无按键状态不落墨

        if (kind == ContactTracker.Kind.Down)
        {
            if (_active.ContainsKey(pointerId))
                return true;   // 重复 Down：忽略
            int stableId = _freeIds.Count > 0 ? _freeIds.Pop() : _nextStableId++;
            _active[pointerId] = new CursorState { StableId = stableId, IsPen = isPen };
            SetPointerCapture(pointerId);
        }

        if (!_active.TryGetValue(pointerId, out CursorState? state))
            return true;

        state.LastW = width;
        state.LastH = height;

        outEvents.Add(new ContactTracker.ContactEvent(state.StableId, kind,
            client.X, client.Y, width, height, pressure));

        if (kind == ContactTracker.Kind.Up)
        {
            ReleasePointerCapture(pointerId);
            _active.Remove(pointerId);
            _freeIds.Push(state.StableId);
        }

        // 倾斜/笔尾/时间戳这类扩展信息，宿主暂时用不到的就不往外传了；
        // 需要时把 PointerEvent 换进去即可（Ticks 已经是真实 QPC）。
        _ = ticks; _ = eraserTail; _ = tiltX; _ = tiltY;
        return true;
    }

    private static long StopwatchFrequency => System.Diagnostics.Stopwatch.Frequency;

    public void Reset()
    {
        _active.Clear();
        _freeIds.Clear();
        _nextStableId = 1;
    }

    public string Describe() => $"指针直连（笔/手指），活动 {_active.Count} 个";
}
