using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TouchSuite.InputSizeProbe;

/// <summary>
/// 把「已知像素矩形接触尺寸」的触摸帧注入成系统合成触摸指针（user32）。
/// <para>
/// 注入路径与 TouchSuite.HidTouchBridge 的 <c>SyntheticPointerInjector</c> 完全一致：
/// <c>CreateSyntheticPointerDevice</c> + <c>InjectSyntheticPointerInput</c>；
/// 每帧显式给出 <c>rcContact</c>（像素矩形）与 DOWN/UPDATE/UP，pointerId 固定 1。
/// </para>
/// </summary>
internal sealed class ProbeTouchInjector : IDisposable
{
    private const uint PT_TOUCH = 2;

    private const uint POINTER_FLAG_NEW = 0x00000001;
    private const uint POINTER_FLAG_INRANGE = 0x00000002;
    private const uint POINTER_FLAG_INCONTACT = 0x00000004;
    private const uint POINTER_FLAG_PRIMARY = 0x00002000;
    private const uint POINTER_FLAG_CONFIDENCE = 0x00004000;
    private const uint POINTER_FLAG_DOWN = 0x00010000;
    private const uint POINTER_FLAG_UPDATE = 0x00020000;
    private const uint POINTER_FLAG_UP = 0x00040000;

    private const uint TOUCH_MASK_CONTACTAREA = 0x00000001;

    /// <summary>对齐 POINTER_FEEDBACK_DEFAULT：遵循系统「笔和触控」设置。</summary>
    private const uint POINTER_FEEDBACK_DEFAULT = 1;

    /// <summary>ERROR_NOT_READY：默认时间戳的两帧间隔不足 0.1ms，文档要求重试同一帧。</summary>
    private const int ErrorNotReady = 21;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    /// <summary>POINTER_TYPE_INFO：type + 联合体(touchInfo/penInfo)，x64 下总长 152。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct POINTER_TYPE_INFO
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public POINTER_TOUCH_INFO touchInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(IntPtr device, [In] POINTER_TYPE_INFO[] pointerInfo, uint count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void DestroySyntheticPointerDevice(IntPtr device);

    private IntPtr _device;
    private uint _frameId;
    private bool _disposed;

    public string LastErrorText { get; private set; } = "";
    public bool IsInitialized => _device != IntPtr.Zero;
    public long InjectedFrames { get; private set; }
    public long FailedFrames { get; private set; }

    public string ApiName => "SyntheticPointer（CreateSyntheticPointerDevice + InjectSyntheticPointerInput）";

    public bool Initialize()
    {
        if (_device != IntPtr.Zero)
            return true;

        try
        {
            _device = CreateSyntheticPointerDevice(PT_TOUCH, 1, POINTER_FEEDBACK_DEFAULT);
        }
        catch (EntryPointNotFoundException)
        {
            LastErrorText = "本机 user32 无 CreateSyntheticPointerDevice（需 Windows 10 1809+）。";
            return false;
        }
        catch (DllNotFoundException ex)
        {
            LastErrorText = "加载 user32 失败：" + ex.Message;
            return false;
        }

        if (_device == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            LastErrorText = $"CreateSyntheticPointerDevice 失败：{new Win32Exception(err).Message}（Win32 {err}）";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 注入一帧。rcContact 以 (x,y) 为中心、宽高即 w×h 像素矩形；
    /// down=true 为按下帧，up=true 为抬起帧，否则为移动帧。
    /// </summary>
    public bool Frame(int x, int y, int w, int h, bool down, bool up)
    {
        if (_disposed)
        {
            LastErrorText = "注入器已释放。";
            return false;
        }
        if (_device == IntPtr.Zero)
        {
            LastErrorText = "注入器尚未初始化。";
            return false;
        }

        _frameId++;

        uint flags = down
            ? POINTER_FLAG_NEW | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT
              | POINTER_FLAG_PRIMARY | POINTER_FLAG_CONFIDENCE | POINTER_FLAG_DOWN
            : up
                ? POINTER_FLAG_INRANGE | POINTER_FLAG_PRIMARY | POINTER_FLAG_CONFIDENCE | POINTER_FLAG_UP
                : POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT
                  | POINTER_FLAG_PRIMARY | POINTER_FLAG_CONFIDENCE | POINTER_FLAG_UPDATE;

        int pw = Math.Max(1, w);
        int ph = Math.Max(1, h);
        int left = x - pw / 2;
        int top = y - ph / 2;
        var rect = new RECT { Left = left, Top = top, Right = left + pw, Bottom = top + ph };

        var info = new POINTER_TYPE_INFO
        {
            type = PT_TOUCH,
            touchInfo = new POINTER_TOUCH_INFO
            {
                pointerInfo = new POINTER_INFO
                {
                    pointerType = PT_TOUCH,
                    pointerId = 1,
                    frameId = _frameId,
                    pointerFlags = flags,
                    ptPixelLocation = new POINT { X = x, Y = y },
                    historyCount = 1,
                },
                touchFlags = 0,
                touchMask = TOUCH_MASK_CONTACTAREA,
                rcContact = rect,
                rcContactRaw = rect,
                orientation = 0,
                pressure = 0,
            },
        };

        if (TryInject(info))
        {
            InjectedFrames++;
            LastErrorText = "";
            return true;
        }

        int error = Marshal.GetLastWin32Error();

        // 两帧默认时间戳窗口太近会返回 ERROR_NOT_READY，必须重试同一帧。
        if (error == ErrorNotReady)
        {
            Thread.Sleep(1);
            if (TryInject(info))
            {
                InjectedFrames++;
                LastErrorText = "";
                return true;
            }
            error = Marshal.GetLastWin32Error();
        }

        FailedFrames++;
        LastErrorText = $"InjectSyntheticPointerInput 失败：{new Win32Exception(error).Message}（Win32 {error}）";
        return false;
    }

    private bool TryInject(POINTER_TYPE_INFO info)
    {
        try
        {
            return InjectSyntheticPointerInput(_device, new[] { info }, 1);
        }
        catch (EntryPointNotFoundException)
        {
            LastErrorText = "本机 user32 无 InjectSyntheticPointerInput（需 Windows 10 1809+）。";
            return false;
        }
        catch (Exception ex)
        {
            LastErrorText = "InjectSyntheticPointerInput 异常：" + ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_device != IntPtr.Zero)
        {
            try { DestroySyntheticPointerDevice(_device); } catch { /* 退出阶段忽略 */ }
        }
        _device = IntPtr.Zero;
    }
}
