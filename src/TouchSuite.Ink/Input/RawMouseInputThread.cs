using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace TouchSuite.Ink;

/// <summary>
/// 独立鼠标输入线程：自己的 message-only 窗口收 WM_INPUT，解析后只把
/// 「按键变化 + 每只鼠标的最新位置」投给 UI 线程。
///
/// <para>高回报率鼠标（800~1000Hz）每秒上千条报文，放在 UI 线程上逐条解析会和 WPF 的消息泵抢时间；
/// 更糟的是消息一旦排队，时间戳会被压扁，弹簧模型看起来就会"慢放"，松手后补画剩下的路径。
/// 这里让输入线程消化报文，UI 线程每次只取<b>最新状态</b>，天然不会积压。</para>
/// </summary>
internal static class RawMouseInputThread
{
    private const string ClassName = "TouchSuiteRawMouseInput";
    private const int WM_INPUT = 0x00FF;
    private const int WM_QUIT = 0x0012;

    /// <summary>注册的唤醒消息：输入线程有新状态时 Post 给 UI 线程。</summary>
    public static readonly int WakeMessage = RegisterWakeMessage();

    private static int RegisterWakeMessage()
    {
        int id = Win32.RegisterWindowMessageW("TouchSuite.RawMouse.Wake");
        // 极端情况下注册失败：退回一个私用 WM_APP 值，至少还能工作。
        return id != 0 ? id : 0x8000 + 0x5A1;
    }

    private static readonly object Gate = new();

    /// <summary>每只鼠标一批待投递事件：按键事件全保留，纯移动最多留 <see cref="MaxMovesPerPointer"/> 条。</summary>
    private static readonly Dictionary<int, List<RawMouseInput.Event>> Batches = new();

    /// <summary>
    /// 一只鼠标最多攒几条"还没处理掉的移动"。1000Hz 下 4 条 ≈ 4ms 的延迟，
    /// 既能保住轨迹形状，又保证 UI 忙一下时不会把几百条报文堆起来慢慢补画。
    /// </summary>
    private const int MaxMovesPerPointer = 4;

    private static bool _wakeQueued;

    private static Thread? _thread;
    private static IntPtr _uiHwnd;
    private static IntPtr _hwnd;
    private static uint _threadId;
    private static volatile bool _stopping;
    private static ManualResetEventSlim? _startSignal;
    private static bool _startOk;

    /// <summary>启动输入线程并等注册结果。重复调用是安全的（已在跑就直接返回 true）。</summary>
    public static bool Start(IntPtr uiHwnd)
    {
        ManualResetEventSlim signal;
        lock (Gate)
        {
            if (_thread is { IsAlive: true })
                return true;
            _uiHwnd = uiHwnd;
            _stopping = false;
            _startOk = false;
            signal = new ManualResetEventSlim(false);
            _startSignal = signal;
            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "TouchSuite RawMouse",
            };
            _thread.Start();
        }

        bool signalled = signal.Wait(500);
        lock (Gate)
            _startSignal = null;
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

        // 线程可能还没跑到设置 _threadId 就退出，这时直接 Join 也不会卡。
        _ = Win32.PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(500);

        lock (Gate)
        {
            _thread = null;
            _threadId = 0;
            _hwnd = IntPtr.Zero;
            Batches.Clear();
            _wakeQueued = false;
        }
    }

    /// <summary>UI 线程取走当前积压（每只鼠标的事件按到达顺序，移动有上限）。</summary>
    public static bool Drain(List<RawMouseInput.Event> output)
    {
        lock (Gate)
        {
            if (Batches.Count == 0)
            {
                _wakeQueued = false;
                return false;
            }
            foreach (List<RawMouseInput.Event> batch in Batches.Values)
                output.AddRange(batch);
            Batches.Clear();
            _wakeQueued = false;
            return true;
        }
    }

    private static void ThreadProc()
    {
        _threadId = Win32.GetCurrentThreadId();
        IntPtr instance = Win32.GetModuleHandleW(null);
        IntPtr hwnd = IntPtr.Zero;
        bool ok = false;

        var wc = new Win32.WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = instance,
            lpszClassName = ClassName,
        };
        if (Win32.RegisterClassW(ref wc) == 0)
        {
            int err = Marshal.GetLastWin32Error();
            // 类名冲突不致命：可能是重复启动，窗口仍能创建；只有句柄拿不到才算失败。
            Log.Write($"[输入线程] RegisterClass err={err}（继续尝试建窗口）");
        }

        // 普通隐藏窗口（不 ShowWindow 就一直不可见）。RawInput 的 WM_INPUT 需要真正投递到
        // 一个顶层窗口，message-only 窗口在部分系统上收不到报文，这里按常规做法用 WS_POPUP。
        hwnd = Win32.CreateWindowExW(0, ClassName, "TouchSuite RawMouse Input",
            Win32.WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            Log.Write($"[输入线程] 创建消息窗口失败 err={Marshal.GetLastWin32Error()}");
        }
        else if (!RawMouseInput.Register(hwnd, out int err))
        {
            Log.Write($"[输入线程] 鼠标 RawInput 注册失败 err={err}");
        }
        else
        {
            _hwnd = hwnd;
            ok = true;
            Log.Write("[输入线程] 已启动，RAWMOUSE 注册成功");
        }

        lock (Gate)
        {
            _startOk = ok;
            _startSignal?.Set();
        }

        if (ok)
        {
            while (!_stopping)
            {
                if (Win32.GetMessageW(out Win32.MSG msg, IntPtr.Zero, 0, 0) <= 0)
                    break;
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }

            RawMouseInput.Unregister();
            Log.Write("[输入线程] 已停止，RAWMOUSE 已注销");
        }

        if (hwnd != IntPtr.Zero)
            Win32.DestroyWindow(hwnd);
    }

    private static readonly Win32.WndProc StaticWndProc = StaticWindowProc;

    private static IntPtr StaticWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_INPUT && RawMouseInput.TryRead(lParam, out RawMouseInput.Event e, out _))
            Publish(e);
        // WM_INPUT 必须回默认过程，RawInput 的缓冲区才会被释放。
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void Publish(RawMouseInput.Event e)
    {
        bool needPost = false;
        lock (Gate)
        {
            if (!Batches.TryGetValue(e.PointerId, out List<RawMouseInput.Event>? batch))
            {
                batch = new List<RawMouseInput.Event>(8);
                Batches[e.PointerId] = batch;
            }

            if (e.Move && !e.Down && !e.Up)
            {
                int moves = 0, firstMove = -1;
                for (int i = 0; i < batch.Count; i++)
                {
                    RawMouseInput.Event o = batch[i];
                    if (!o.Move || o.Down || o.Up)
                        continue;
                    moves++;
                    if (firstMove < 0)
                        firstMove = i;
                }
                // 攒到上限就丢最旧的一条：笔画顺序不变，延迟有界。
                if (moves >= MaxMovesPerPointer && firstMove >= 0)
                    batch.RemoveAt(firstMove);
            }

            batch.Add(e);

            if (!_wakeQueued)
            {
                _wakeQueued = true;
                needPost = true;
            }
        }

        if (needPost && _uiHwnd != IntPtr.Zero)
            _ = Win32.PostMessageW(_uiHwnd, (uint)WakeMessage, IntPtr.Zero, IntPtr.Zero);
    }
}
