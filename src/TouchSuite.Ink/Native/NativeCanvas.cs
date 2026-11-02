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

            int version = tsink_version();
            int logLen = tsink_log_path_len();
            string nativeLog = logLen > 0 ? ReadUtf8(logLen, tsink_log_path_copy) : "";
            int probe = tsink_log_probe();
            _available = true;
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
        if (File.Exists(beside))
            return beside;

        string? root = FindRepositoryRoot();
        if (root is not null)
        {
            foreach (string config in new[] { "Release", "Debug" })
            {
                string candidate = Path.Combine(root, "src", "TouchSuite.Ink.Core", "bin", config,
                    "net10.0-windows", "win-x64", "publish", DllName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? FindRepositoryRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "TouchSuite.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    // ================= 原生导出 =================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int tsink_version();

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
    private static extern void tsink_layer_begin(IntPtr layer, int id, float x, float y, float width,
        int r, int g, int b, int a, long ticks);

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

    internal static void LayerBegin(IntPtr layer, int id, InkSample s)
        => tsink_layer_begin(layer, id, s.X, s.Y, s.Width, s.R, s.G, s.B, s.A, s.Ticks);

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
    internal static bool LayerHardwareGpu(IntPtr layer) => tsink_layer_hardware_gpu(layer) != 0;
    internal static void LayerTransform(IntPtr layer, InkMatrix m)
        => tsink_layer_transform(layer, m.M11, m.M12, m.M21, m.M22, m.OffsetX, m.OffsetY);
    internal static void LayerUndo(IntPtr layer) => tsink_layer_undo(layer);
    internal static void LayerRedo(IntPtr layer) => tsink_layer_redo(layer);
    internal static void LayerClear(IntPtr layer) => tsink_layer_clear(layer);
    internal static void LayerResize(IntPtr layer, int width, int height) => tsink_layer_resize(layer, width, height);
    internal static void LayerDestroy(IntPtr layer) => tsink_layer_destroy(layer);
}

/// <summary>原生全屏墨迹表面（纯 Win32 窗口，承载 DComp/ULW 输出）。</summary>
internal sealed class NativeSurface : IDisposable
{
    private IntPtr _surface;

    public IntPtr Handle { get; private set; }
    public int X => 0;
    public int Y => 0;
    public int Width { get; }
    public int Height { get; }

    public NativeSurface(bool layered = false)
    {
        Width = Math.Max(1, Win32.GetSystemMetrics(0));
        Height = Math.Max(1, Win32.GetSystemMetrics(1));

        _surface = NativeCanvas.SurfaceCreate(layered);
        if (_surface != IntPtr.Zero)
            Handle = NativeCanvas.SurfaceHwnd(_surface);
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
        NativeCanvas.SurfaceDestroy(_surface);
        _surface = IntPtr.Zero;
        Handle = IntPtr.Zero;
    }
}

/// <summary>把笔迹命令转发给 AOT 原生墨迹层，接口与托管版 <see cref="IInkLayer"/> 一致。</summary>
internal sealed class NativeLayer : IInkLayer
{
    private readonly IntPtr _hwnd;
    private readonly int _x, _y, _width, _height;
    private readonly bool _gdi;
    private IntPtr _layer;

    public string BackendName { get; private set; } = "AOT 画布（未初始化）";
    public string LastError { get; private set; } = "";

    /// <summary>这个层是不是 DComp 后端（false = ULW/GDI 回退）。</summary>
    public bool IsDComp => !_gdi;

    /// <summary>DComp 层是否跑在硬件 D3D11 上（false = WARP 软件光栅或 GDI 回退）。</summary>
    public bool IsHardwareGpu { get; private set; }

    public NativeLayer(IntPtr hwnd, int x, int y, int width, int height, bool gdi)
    {
        _hwnd = hwnd;
        _x = x;
        _y = y;
        _width = width;
        _height = height;
        _gdi = gdi;
    }

    public bool Initialize()
    {
        _layer = _gdi
            ? NativeCanvas.LayerCreateGdi(_hwnd, _x, _y, _width, _height)
            : NativeCanvas.LayerCreateDComp(_hwnd, _x, _y, _width, _height);

        if (_layer == IntPtr.Zero)
        {
            string detail = NativeCanvas.LastError();
            LastError = (_gdi ? "AOT ULW 回退层初始化失败" : "AOT DComp 层初始化失败")
                + (string.IsNullOrEmpty(detail) ? "" : $"：{detail}");
            return false;
        }

        BackendName = _gdi ? "AOT · ULW + GDI+ 回退层" : "AOT · DirectComposition + D2D";
        IsHardwareGpu = !_gdi && NativeCanvas.LayerHardwareGpu(_layer);
        return true;
    }

    public void Begin(int id, InkSample sample)
    {
        if (_layer != IntPtr.Zero) NativeCanvas.LayerBegin(_layer, id, sample);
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

    public void Dispose()
    {
        if (_layer == IntPtr.Zero)
            return;
        NativeCanvas.LayerDestroy(_layer);
        _layer = IntPtr.Zero;
    }
}
