using System.Collections.Concurrent;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using TouchSuite.RawInput;

namespace TouchSuite.HidDump;

/// <summary>
/// 所有输入 RawInput 专用线程。1000Hz 鼠标 / HID 报文在后台线程完成解析与分类，
/// UI 只按低频批量取走结果，避免 WM_INPUT 洪峰阻塞 WPF 消息泵。
/// </summary>
internal sealed class BackgroundRawInputThread : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int QueueCapacity = 8192;

    public enum InputKind
    {
        Mouse,
        Keyboard,
        Hid,
    }

    public readonly struct Item
    {
        public readonly InputKind Kind;
        public readonly RawMouseInput.Event Mouse;
        public readonly RawKeyboardInput.Event Keyboard;
        public readonly byte[][]? Reports;

        private Item(InputKind kind, RawMouseInput.Event mouse, RawKeyboardInput.Event keyboard,
            byte[][]? reports)
        {
            Kind = kind;
            Mouse = mouse;
            Keyboard = keyboard;
            Reports = reports;
        }

        public static Item FromMouse(RawMouseInput.Event mouse)
            => new(InputKind.Mouse, mouse, default, null);

        public static Item FromKeyboard(RawKeyboardInput.Event keyboard)
            => new(InputKind.Keyboard, default, keyboard, null);

        public static Item FromHid(byte[][] reports)
            => new(InputKind.Hid, default, default, reports);
    }

    private readonly InputKind _kind;
    private readonly IntPtr _expectedDevice;
    private readonly ushort _usagePage;
    private readonly ushort _usage;
    private readonly BlockingCollection<Item> _queue = new(QueueCapacity);
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private Dispatcher? _dispatcher;
    private HwndSource? _source;
    private volatile bool _startOk;
    private string _error = "";
    private int _disposed;

    public BackgroundRawInputThread(InputKind kind, IntPtr expectedDevice,
        ushort usagePage = 0, ushort usage = 0)
    {
        _kind = kind;
        _expectedDevice = expectedDevice;
        _usagePage = usagePage;
        _usage = usage;
    }

    public bool Start(out string error)
    {
        _thread = new Thread(ThreadProc)
        {
            IsBackground = true,
            Name = $"HidDump {_kind} RawInput",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        _ready.Wait(1000);
        error = _error;
        return _startOk;
    }

    public bool TryTake(out Item item) => _queue.TryTake(out item);

    private void ThreadProc()
    {
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            var parameters = new HwndSourceParameters($"TouchSuite.HidDump.{_kind}")
            {
                Width = 1,
                Height = 1,
                WindowStyle = unchecked((int)0x80000000),   // WS_POPUP
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);

            int win32 = 0;
            bool ok = _kind switch
            {
                InputKind.Mouse => RawMouseInput.Register(_source.Handle, out win32),
                InputKind.Keyboard => RawKeyboardInput.Register(_source.Handle, out win32),
                _ => RawHidTouch.RegisterUsage(_source.Handle, _usagePage, _usage),
            };
            if (!ok)
            {
                string label = _kind switch
                {
                    InputKind.Mouse => "RAWMOUSE",
                    InputKind.Keyboard => "RAWKEYBOARD",
                    _ => "HID",
                };
                _error = $"{label} 注册失败，Win32 {win32}";
            }
            _startOk = ok;
            _ready.Set();
            if (!ok)
                return;

            Dispatcher.Run();
        }
        catch (Exception ex)
        {
            _error = $"{_kind} RawInput 线程异常：{ex.Message}";
            _startOk = false;
            _ready.Set();
        }
        finally
        {
            RawMouseInput.Unregister();
            RawKeyboardInput.Unregister();
            if (_kind == InputKind.Hid && _source is not null)
                RawHidTouch.UnregisterUsage(_source.Handle, _usagePage, _usage);
            _source?.Dispose();
            _source = null;
            _queue.CompleteAdding();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_INPUT || _queue.IsAddingCompleted)
            return IntPtr.Zero;

        if (_kind == InputKind.Mouse)
        {
            if (RawMouseInput.TryRead(lParam, out RawMouseInput.Event mouse, out _)
                && Matches(mouse.Device))
                _queue.TryAdd(Item.FromMouse(mouse));
        }
        else if (_kind == InputKind.Keyboard)
        {
            if (RawKeyboardInput.TryRead(lParam, out RawKeyboardInput.Event keyboard, out _)
                && Matches(keyboard.Device))
                _queue.TryAdd(Item.FromKeyboard(keyboard));
        }
        else if (RawHidTouch.TryGetHidData(lParam, out IntPtr device, out byte[][] reports)
                 && Matches(device))
        {
            _queue.TryAdd(Item.FromHid(reports));
        }
        return IntPtr.Zero;
    }

    private bool Matches(IntPtr device)
        => device == IntPtr.Zero || device == _expectedDevice;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Dispatcher? dispatcher = _dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        _thread?.Join(1200);
        _queue.CompleteAdding();
        _source?.Dispose();
        _ready.Dispose();
    }
}
