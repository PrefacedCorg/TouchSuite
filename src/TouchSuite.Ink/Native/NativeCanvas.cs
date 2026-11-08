using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// AOT 画布核心（TouchSuite.Ink.Core.dll）的托管侧入口。
/// 画布窗口、渲染后端、笔迹命令全部走原生导出（C ABI），WPF 只看工具栏。
/// </summary>
internal static class NativeCanvas
{
    private const string DllName = "TouchSuite.Ink.Core.dll";

    private static bool _initialized;
    private static bool _available;
    private static string? _loadedPath;

    /// <summary>原生核心是否加载成功。失败时画布不可用，但工具栏仍可正常显示。</summary>
    public static bool Available
    {
        get
        {
            EnsureLoaded();
            return _available;
        }
    }

    public static string LoadedPath => _loadedPath ?? "";

    private static void EnsureLoaded()
    {
        if (_initialized)
            return;
        _initialized = true;

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeCanvas).Assembly, Resolve);

            // NativeAOT 模块里的 AppContext.BaseDirectory 是 dotnet 安装目录，
            // 这里把宿主 exe 目录传过去，原生核心日志才会和宿主日志落在同一处。
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TSINK_LOG_DIR")))
                Environment.SetEnvironmentVariable("TSINK_LOG_DIR", AppContext.BaseDirectory);

            // 核心里的 InkSettings 也按这个目录找 settings.json，否则它会读 dotnet 目录，
            // 结果永远是默认值 —— 设置页里的平滑/笔锋/预测在 AOT 层就会"改了没反应"。
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TSINK_HOST_DIR")))
                Environment.SetEnvironmentVariable("TSINK_HOST_DIR", AppContext.BaseDirectory);

            int version = tsink_version();
            int logLen = tsink_log_path_len();
            string nativeLog = logLen > 0 ? ReadUtf8(logLen, tsink_log_path_copy) : "";
            int probe = tsink_log_probe();
            _available = true;

            // 核心模块有自己的 InkSettings 静态状态，加载后先按宿主目录同步一次。
            try { tsink_settings_reload(); }
            catch { /* 旧版核心没有这个导出，忽略 */ }

            Log.Write($"[AOT] 画布核心已加载 version={version} log={nativeLog} probe={probe} path={_loadedPath}");
        }
        catch (Exception ex)
        {
            _available = false;
            Log.Write($"[AOT] 画布核心加载失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        string? path = FindDll();
        if (path is null)
            return IntPtr.Zero;

        _loadedPath = path;
        return NativeLibrary.Load(path);
    }

    private static string? FindDll()
    {
        // 调试时可以用环境变量强制指定一份产物
        string? fromEnv = Environment.GetEnvironmentVariable("TSINK_CORE_DLL");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
            return fromEnv;

        string beside = Path.Combine(AppContext.BaseDirectory, DllName);
        return File.Exists(beside) ? beside : null;
    }

    /// <summary>把宿主 settings.json 重新读进 AOT 核心；没有核心时是空操作。</summary>
    public static void ReloadSettings()
    {
        if (!Available)
            return;
        try { tsink_settings_reload(); }
        catch { /* 旧版核心没有这个导出，忽略 */ }
    }

    // ================= 原生导出 =================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_version();

    /// <summary>让核心重新读取 settings.json（平滑/笔锋/预测等开关）。</summary>
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_settings_reload();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tsink_surface_create(int layered);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tsink_surface_hwnd(IntPtr surface);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_surface_show(IntPtr surface, int visible);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_surface_destroy(IntPtr surface);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tsink_layer_create_dcomp(IntPtr hwnd, int x, int y, int width, int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tsink_layer_create_gdi(IntPtr hwnd, int x, int y, int width, int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tsink_layer_create_d2d_ulw(IntPtr hwnd, int x, int y, int width, int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_begin(IntPtr layer, int id, float x, float y, float width,
        int r, int g, int b, int a, long ticks, int predict);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_extend(IntPtr layer, int id, float x, float y, float width,
        int r, int g, int b, int a, long ticks);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_end(IntPtr layer, int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_cancel(IntPtr layer, int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_cancel_all(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_remove(IntPtr layer, int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_erase(IntPtr layer, float x, float y, float radius);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_erase_rect(IntPtr layer, float x, float y, float halfW, float halfH);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_erase_preview(IntPtr layer, float x, float y, float radius);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_erase_commit(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_shape_preview(IntPtr layer, int pointerId,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 3)] float[] xy, int count,
        float width, int r, int g, int b, int a);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_shape_cancel(IntPtr layer, int pointerId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_shape_clear(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_hold_prediction(IntPtr layer, int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_release_prediction(IntPtr layer, int id);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_layer_hardware_gpu(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_transform(IntPtr layer, float m11, float m12, float m21,
        float m22, float offsetX, float offsetY);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_undo(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_redo(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_clear(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_resize(IntPtr layer, int width, int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_export_svg(IntPtr layer, IntPtr path, int length);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tsink_layer_destroy(IntPtr layer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_last_error_len();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_last_error_copy(IntPtr buf, int capacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_log_path_len();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_log_path_copy(IntPtr buf, int capacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_log_probe();

    private static string ReadUtf8(int len, Func<IntPtr, int, int> copy)
    {
        IntPtr buf = Marshal.AllocHGlobal(len);
        try
        {
            int copied = copy(buf, len);
            byte[] bytes = new byte[copied];
            Marshal.Copy(buf, bytes, 0, copied);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    internal static string LastError()
    {
        if (!Available)
            return "";

        int len = tsink_last_error_len();
        return len > 0 ? ReadUtf8(len, tsink_last_error_copy) : "";
    }

    internal static IntPtr SurfaceCreate(bool layered)
        => Available ? tsink_surface_create(layered ? 1 : 0) : IntPtr.Zero;
    internal static IntPtr SurfaceHwnd(IntPtr surface) => tsink_surface_hwnd(surface);
    internal static void SurfaceShow(IntPtr surface, bool visible) => tsink_surface_show(surface, visible ? 1 : 0);
    internal static void SurfaceDestroy(IntPtr surface) => tsink_surface_destroy(surface);

    internal static IntPtr LayerCreateDComp(IntPtr hwnd, int x, int y, int width, int height)
        => Available ? tsink_layer_create_dcomp(hwnd, x, y, width, height) : IntPtr.Zero;

    internal static IntPtr LayerCreateGdi(IntPtr hwnd, int x, int y, int width, int height)
        => Available ? tsink_layer_create_gdi(hwnd, x, y, width, height) : IntPtr.Zero;

    /// <summary>无 DComp 的 GPU 路径（D2D 纹理渲染 + ULW 脏区提交）。</summary>
    internal static IntPtr LayerCreateD2DUlw(IntPtr hwnd, int x, int y, int width, int height)
        => Available ? tsink_layer_create_d2d_ulw(hwnd, x, y, width, height) : IntPtr.Zero;

    internal static void LayerBegin(IntPtr layer, int id, InkSample s, bool predict)
        => tsink_layer_begin(layer, id, s.X, s.Y, s.Width, s.R, s.G, s.B, s.A, s.Ticks, predict ? 1 : 0);

    internal static void LayerExtend(IntPtr layer, int id, InkSample s)
        => tsink_layer_extend(layer, id, s.X, s.Y, s.Width, s.R, s.G, s.B, s.A, s.Ticks);

    internal static void LayerEnd(IntPtr layer, int id) => tsink_layer_end(layer, id);
    internal static void LayerCancel(IntPtr layer, int id) => tsink_layer_cancel(layer, id);
    internal static void LayerCancelAll(IntPtr layer) => tsink_layer_cancel_all(layer);
    internal static void LayerRemove(IntPtr layer, int id) => tsink_layer_remove(layer, id);
    internal static void LayerErase(IntPtr layer, float x, float y, float radius) => tsink_layer_erase(layer, x, y, radius);
    internal static void LayerEraseRect(IntPtr layer, float x, float y, float halfW, float halfH)
        => tsink_layer_erase_rect(layer, x, y, halfW, halfH);
    internal static void LayerErasePreview(IntPtr layer, float x, float y, float radius)
        => tsink_layer_erase_preview(layer, x, y, radius);
    internal static void LayerEraseCommit(IntPtr layer) => tsink_layer_erase_commit(layer);
    internal static void LayerShapePreview(IntPtr layer, int pointerId, float[] xy, int count,
        float width, int r, int g, int b, int a)
        => tsink_layer_shape_preview(layer, pointerId, xy, count, width, r, g, b, a);
    internal static void LayerShapeCancel(IntPtr layer, int pointerId) => tsink_layer_shape_cancel(layer, pointerId);
    internal static void LayerShapeClear(IntPtr layer) => tsink_layer_shape_clear(layer);
    internal static void LayerHoldPrediction(IntPtr layer, int id) => tsink_layer_hold_prediction(layer, id);
    internal static void LayerReleasePrediction(IntPtr layer, int id) => tsink_layer_release_prediction(layer, id);
    internal static bool LayerHardwareGpu(IntPtr layer) => tsink_layer_hardware_gpu(layer) != 0;
    internal static void LayerTransform(IntPtr layer, InkMatrix m)
        => tsink_layer_transform(layer, m.M11, m.M12, m.M21, m.M22, m.OffsetX, m.OffsetY);
    internal static void LayerUndo(IntPtr layer) => tsink_layer_undo(layer);
    internal static void LayerRedo(IntPtr layer) => tsink_layer_redo(layer);
    internal static void LayerClear(IntPtr layer) => tsink_layer_clear(layer);
    internal static void LayerResize(IntPtr layer, int width, int height) => tsink_layer_resize(layer, width, height);

    /// <summary>把路径转成 UTF-8 字节串传给原生层（AOT 边界不能直接传托管字符串）。</summary>
    internal static void LayerExportSvg(IntPtr layer, string path)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(path);
        IntPtr buf = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buf, bytes.Length);
            tsink_layer_export_svg(layer, buf, bytes.Length);
        }
        catch (Exception ex)
        {
            // 旧版核心没有这个导出：记日志，别让一次导出把宿主带崩。
            Log.Write($"[导出] 原生层不可用：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
    internal static void LayerDestroy(IntPtr layer) => tsink_layer_destroy(layer);
}

/// <summary>原生全屏墨迹表面（纯 Win32 窗口，承载 DComp/ULW 输出）。</summary>
internal sealed class NativeSurface : IInkSurface
{
    private IntPtr _surface;
    private SurfaceWndProcSubclass? _inputHook;
    private NativeMouseRouter? _mouseRouter;

    public IntPtr Handle { get; private set; }
    public int X => 0;
    public int Y => 0;
    public int Width { get; }
    public int Height { get; }

    public event Action<IntPtr>? RawInputReceived;

    public void SetMouseHost(IMouseHost host)
    {
        _mouseRouter = new NativeMouseRouter(host);
        Log.Write($"[MouseRouter] attached hwnd=0x{Handle.ToInt64():X}");
    }
    public void SetToolbarHits(IReadOnlyList<ToolbarHit> hits) => _mouseRouter?.SetToolbarHits(hits);

    /// <summary>独立输入线程投递来的鼠标报文：和窗口过程里的 WM_INPUT 走同一套路由。</summary>
    public void MouseEvent(RawMouseInput.Event e) => _mouseRouter?.TryHandle(e);

    public NativeSurface(bool layered = false)
    {
        Width = Math.Max(1, Win32.GetSystemMetrics(0));
        Height = Math.Max(1, Win32.GetSystemMetrics(1));

        _surface = NativeCanvas.SurfaceCreate(layered);
        if (_surface != IntPtr.Zero)
            Handle = NativeCanvas.SurfaceHwnd(_surface);

        // 窗口由 AOT 核心创建，类过程不可直接改；用子类化把 WM_INPUT 转回宿主。
        if (Handle != IntPtr.Zero)
            _inputHook = new SurfaceWndProcSubclass(Handle, lParam =>
            {
                bool mouse = _mouseRouter?.TryHandle(lParam) == true;
                if (!mouse)
                    RawInputReceived?.Invoke(lParam);
            });
    }

    public void SetVisible(bool visible)
    {
        if (_surface != IntPtr.Zero)
            NativeCanvas.SurfaceShow(_surface, visible);
    }

    public void Dispose()
    {
        if (_surface == IntPtr.Zero)
            return;

        // 先摘掉子类化，再让核心销毁窗口，避免窗口过程指向已释放的委托。
        _inputHook?.Dispose();
        _inputHook = null;

        NativeCanvas.SurfaceDestroy(_surface);
        _surface = IntPtr.Zero;
        Handle = IntPtr.Zero;
    }
}

/// <summary>
/// 给非托管/AOT 创建的画布窗口挂一个托管窗口过程，只截 WM_INPUT，其余转给原过程。
/// </summary>
internal sealed class SurfaceWndProcSubclass : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly Win32.WndProc _hook;   // 必须存字段，否则委托被 GC 后回调悬空
    private IntPtr _prevProc;
    private readonly Action<IntPtr> _onRawInput;

    public SurfaceWndProcSubclass(IntPtr hwnd, Action<IntPtr> onRawInput)
    {
        _hwnd = hwnd;
        _onRawInput = onRawInput;
        _hook = Hook;

        IntPtr prev = Win32.SetWindowLongPtr(hwnd, Win32.GWLP_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_hook));
        _prevProc = prev;
        Log.Write($"[Subclass] hwnd=0x{hwnd.ToInt64():X} prev=0x{prev.ToInt64():X} "
                + $"visible={Win32.IsWindowVisible(hwnd)} "
                + $"thread={Win32.GetWindowThreadProcessId(hwnd, IntPtr.Zero)} cur={Environment.CurrentManagedThreadId}");
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Win32.WM_INPUT)
        {
            try
            {
                _onRawInput(lParam);
            }
            catch (Exception ex)
            {
                // 这是从非托管窗口过程进托管代码的边界，异常逃出去会直接终结进程，必须自己吞掉。
                Log.Write($"[Subclass] 输入回调异常：{ex}");
            }
            // 文档要求处理完 WM_INPUT 后仍交给 DefWindowProc 做系统清理。
            return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        return Win32.CallWindowProc(_prevProc, hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_prevProc == IntPtr.Zero)
            return;
        Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_WNDPROC, _prevProc);
        _prevProc = IntPtr.Zero;
    }
}

/// <summary>把笔迹命令转发给 AOT 原生墨迹层，接口与托管版 <see cref="IInkLayer"/> 一致。</summary>
internal sealed class NativeLayer : IInkLayer
{
    private readonly IntPtr _hwnd;
    private readonly int _x, _y, _width, _height;
    private readonly bool _gdi;
    private readonly bool _d2dUlw;
    private IntPtr _layer;

    public string BackendName { get; private set; } = "AOT 画布（未初始化）";
    public string LastError { get; private set; } = "";

    /// <summary>这个层是不是 DComp 后端（false = ULW 回退）。</summary>
    public bool IsDComp => !_gdi && !_d2dUlw;

    /// <summary>无 DComp 时的 GPU 路径（D2D 渲染 + ULW 脏区提交）。</summary>
    public bool IsD2DUlw => _d2dUlw;

    /// <summary>是不是 GPU 层（DComp / D2D+ULW 都算；GDI 回退不算）。</summary>
    public bool IsHardwareGpu { get; private set; }

    public NativeLayer(IntPtr hwnd, int x, int y, int width, int height, bool gdi, bool d2dUlw = false)
    {
        _hwnd = hwnd;
        _x = x;
        _y = y;
        _width = width;
        _height = height;
        _gdi = gdi;
        _d2dUlw = d2dUlw;
    }

    public bool Initialize()
    {
        _layer = _d2dUlw
            ? NativeCanvas.LayerCreateD2DUlw(_hwnd, _x, _y, _width, _height)
            : _gdi
                ? NativeCanvas.LayerCreateGdi(_hwnd, _x, _y, _width, _height)
                : NativeCanvas.LayerCreateDComp(_hwnd, _x, _y, _width, _height);

        if (_layer == IntPtr.Zero)
        {
            string detail = NativeCanvas.LastError();
            string which = _d2dUlw ? "AOT D2D+ULW 层" : _gdi ? "AOT ULW 回退层" : "AOT DComp 层";
            LastError = which + "初始化失败"
                + (string.IsNullOrEmpty(detail) ? "" : $"：{detail}");
            return false;
        }

        BackendName = _d2dUlw ? "AOT · D2D + ULW（无 DComp 的 GPU 路径）"
            : _gdi ? "AOT · ULW + GDI+ 回退层"
            : "AOT · DirectComposition + D2D";
        IsHardwareGpu = !_gdi && NativeCanvas.LayerHardwareGpu(_layer);
        return true;
    }

    public void Begin(int id, InkSample sample, bool predict)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerBegin(_layer, id, sample, predict);
    }

    public void Extend(int id, InkSample sample)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerExtend(_layer, id, sample);
    }

    public void End(int id)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerEnd(_layer, id);
    }

    public void Cancel(int id)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerCancel(_layer, id);
    }

    public void CancelAllActive()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerCancelAll(_layer);
    }

    public void RemoveStroke(int id)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerRemove(_layer, id);
    }

    public void Erase(float x, float y, float radius)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerErase(_layer, x, y, radius);
    }

    public void EraseRect(float x, float y, float halfW, float halfH)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerEraseRect(_layer, x, y, halfW, halfH);
    }

    public void ErasePreview(float x, float y, float radius)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerErasePreview(_layer, x, y, radius);
    }

    public void EraseCommit()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerEraseCommit(_layer);
    }

    public void ShapePreview(int pointerId, IReadOnlyList<InkSample> points)
    {
        if (_layer == IntPtr.Zero)
            return;
        if (points.Count < 2)
        {
            NativeCanvas.LayerShapeCancel(_layer, pointerId);
            return;
        }

        // 原生侧只收交错的 x/y + 统一宽度/颜色（整条预览折线样式一致，与抬笔后的矢量笔迹吻合）。
        var xy = new float[points.Count * 2];
        for (int i = 0; i < points.Count; i++)
        {
            xy[i * 2] = points[i].X;
            xy[i * 2 + 1] = points[i].Y;
        }
        InkSample style = points[0];
        NativeCanvas.LayerShapePreview(_layer, pointerId, xy, points.Count,
            style.Width, style.R, style.G, style.B, style.A);
    }

    public void ShapePreviewCancel(int pointerId)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerShapeCancel(_layer, pointerId);
    }

    public void ShapePreviewClear()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerShapeClear(_layer);
    }

    public void HoldPrediction(int id)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerHoldPrediction(_layer, id);
    }

    public void ReleasePrediction(int id)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerReleasePrediction(_layer, id);
    }

    public void Transform(InkMatrix matrix)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerTransform(_layer, matrix);
    }

    public void Undo()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerUndo(_layer);
    }

    public void Redo()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerRedo(_layer);
    }

    public void Clear()
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerClear(_layer);
    }

    public void Resize(int width, int height)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerResize(_layer, width, height);
    }

    public void ExportSvg(string path)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerExportSvg(_layer, path);
    }

    public void Dispose()
    {
        if (_layer == IntPtr.Zero)
            return;
        NativeCanvas.LayerDestroy(_layer);
        _layer = IntPtr.Zero;
    }
}
