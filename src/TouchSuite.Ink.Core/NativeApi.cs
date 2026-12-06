using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using TouchSuite.RawInput;

namespace TouchSuite.Ink;

/// <summary>
/// 画布核心的原生导出面（NativeAOT <c>-p:NativeLib=Shared</c>）。
///
/// <para><b>这里只是导出壳，不是整个画布</b>。真正的画布实现由 csproj 链接进来的源文件共同编译：
/// <see cref="InkSurfaceWindow"/>（纯 Win32 全屏窗口）、<see cref="DCompInkLayer"/>（DComp + D2D，
/// 兼 D2D+ULW 的脏区读回提交）、<see cref="InkLayerBase"/> / <see cref="StrokeModeler"/>
/// （笔迹模型与脏矩形渲染）。本文件只负责把托管对象包成 GC 句柄，再用 C ABI 暴露给 WPF 宿主。</para>
/// </summary>
internal static class NativeApi
{
    /// <summary>核心版本号（1 = 首个可 AOT 的画布核心）。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_version")]
    public static int Version() => 1;

    /// <summary>重新读取宿主目录下的 settings.json（平滑/笔锋/预测等开关）。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_settings_reload")]
    public static void SettingsReload() => InkSettings.Load();

    // ================= 画布表面（纯 Win32 窗口） =================

    /// <summary>创建一个全屏墨迹表面，返回不透明句柄（0 表示失败）。layered=1 供 ULW 回退用。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_surface_create")]
    public static IntPtr SurfaceCreate(int layered)
    {
        var surface = new InkSurfaceWindow(layered != 0);
        return Alloc(surface);
    }

    [UnmanagedCallersOnly(EntryPoint = "tsink_surface_hwnd")]
    public static IntPtr SurfaceHwnd(IntPtr surface)
        => surface == IntPtr.Zero ? IntPtr.Zero : Get<InkSurfaceWindow>(surface).Handle;

    [UnmanagedCallersOnly(EntryPoint = "tsink_surface_show")]
    public static void SurfaceShow(IntPtr surface, int visible)
        => Get<InkSurfaceWindow>(surface).SetVisible(visible != 0);

    [UnmanagedCallersOnly(EntryPoint = "tsink_surface_destroy")]
    public static void SurfaceDestroy(IntPtr surface)
    {
        if (surface == IntPtr.Zero)
            return;
        Get<InkSurfaceWindow>(surface).Dispose();
        GCHandle.FromIntPtr(surface).Free();
    }

    // ================= 墨迹层（DComp / ULW 两个后端） =================

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_create_dcomp")]
    public static IntPtr LayerCreateDComp(IntPtr hwnd, int x, int y, int width, int height)
    {
        try
        {
            _lastError = "";
            var layer = new DCompInkLayer(hwnd, x, y, width, height);
            if (!layer.Initialize())
            {
                _lastError = layer.LastError;
                layer.Dispose();
                return IntPtr.Zero;
            }
            return Alloc(layer);
        }
        catch (Exception ex)
        {
            _lastError = $"DComp 层异常：{ex.GetType().Name}: {ex.Message}";
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 没有 DComp 时的 GPU 路径（Win7 等）：仍是 D2D 画到纹理，只是提交改成按脏区读回 + ULW。
    /// 和 DComp 后端共用同一套绘制代码，平滑/笔锋/预测表现完全一致。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_create_d2d_ulw")]
    public static IntPtr LayerCreateD2DUlw(IntPtr hwnd, int x, int y, int width, int height)
    {
        try
        {
            _lastError = "";
            var layer = new DCompInkLayer(hwnd, x, y, width, height, ulwMode: true);
            if (!layer.Initialize())
            {
                _lastError = layer.LastError;
                layer.Dispose();
                return IntPtr.Zero;
            }
            return Alloc(layer);
        }
        catch (Exception ex)
        {
            _lastError = $"D2D+ULW 层异常：{ex.GetType().Name}: {ex.Message}";
            return IntPtr.Zero;
        }
    }

    private static volatile string _lastError = "";

    /// <summary>最近一次创建失败的错误描述（UTF-8 字节数）。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_last_error_len")]
    public static int LastErrorLen() => Encoding.UTF8.GetByteCount(_lastError);

    /// <summary>把最近一次错误描述按 UTF-8 拷到 buf（不写结尾 0），返回实际字节数。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_last_error_copy")]
    public static int LastErrorCopy(IntPtr buf, int capacity)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(_lastError);
        int count = Math.Min(capacity, bytes.Length);
        Marshal.Copy(bytes, 0, buf, count);
        return count;
    }

    /// <summary>原生模块算出的日志文件完整路径（UTF-8 字节数），供宿主排障。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_log_path_len")]
    public static int LogPathLen() => Encoding.UTF8.GetByteCount(Log.FilePath);

    [UnmanagedCallersOnly(EntryPoint = "tsink_log_path_copy")]
    public static int LogPathCopy(IntPtr buf, int capacity)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Log.FilePath);
        int count = Math.Min(capacity, bytes.Length);
        Marshal.Copy(bytes, 0, buf, count);
        return count;
    }

    /// <summary>写一行探针日志：返回 1 表示已尝试写入，0 表示写路径阶段就失败了。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_log_probe")]
    public static int LogProbe()
    {
        try
        {
            Log.Write("[AOT] 日志探针");
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_begin")]
    public static void LayerBegin(IntPtr layer, int id, float x, float y, float width,
        int r, int g, int b, int a, long ticks, int predict)
        => Layer(layer).Begin(id, Sample(x, y, width, r, g, b, a, ticks), predict != 0);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_extend")]
    public static void LayerExtend(IntPtr layer, int id, float x, float y, float width,
        int r, int g, int b, int a, long ticks)
        => Layer(layer).Extend(id, Sample(x, y, width, r, g, b, a, ticks));

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_end")]
    public static void LayerEnd(IntPtr layer, int id) => Layer(layer).End(id);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_cancel")]
    public static void LayerCancel(IntPtr layer, int id) => Layer(layer).Cancel(id);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_cancel_all")]
    public static void LayerCancelAll(IntPtr layer) => Layer(layer).CancelAllActive();

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_remove")]
    public static void LayerRemove(IntPtr layer, int id) => Layer(layer).RemoveStroke(id);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_erase")]
    public static void LayerErase(IntPtr layer, float x, float y, float radius)
        => Layer(layer).Erase(x, y, radius);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_erase_rect")]
    public static void LayerEraseRect(IntPtr layer, float x, float y, float halfW, float halfH)
        => Layer(layer).EraseRect(x, y, halfW, halfH);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_erase_preview")]
    public static void LayerErasePreview(IntPtr layer, float x, float y, float radius)
        => Layer(layer).ErasePreview(x, y, radius);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_erase_commit")]
    public static void LayerEraseCommit(IntPtr layer) => Layer(layer).EraseCommit();

    /// <summary>
    /// 几何拖动预览：<paramref name="xy"/> 是交错的 x,y（屏幕物理像素），<paramref name="count"/> 为点数。
    /// 宽度/颜色对整条折线统一（和抬笔后生成的矢量笔迹一致）；点数 &lt; 2 视为取消预览。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_shape_preview")]
    public static unsafe void LayerShapePreview(IntPtr layer, int pointerId, float* xy, int count,
        float width, int r, int g, int b, int a)
    {
        if (xy == null || count < 2)
        {
            Layer(layer).ShapePreviewCancel(pointerId);
            return;
        }

        var pts = new InkSample[count];
        for (int i = 0; i < count; i++)
            pts[i] = new InkSample(xy[i * 2], xy[i * 2 + 1], width,
                (byte)r, (byte)g, (byte)b, (byte)a, 0);
        Layer(layer).ShapePreview(pointerId, pts);
    }

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_shape_cancel")]
    public static void LayerShapeCancel(IntPtr layer, int pointerId) => Layer(layer).ShapePreviewCancel(pointerId);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_shape_clear")]
    public static void LayerShapeClear(IntPtr layer) => Layer(layer).ShapePreviewClear();

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_hold_prediction")]
    public static void LayerHoldPrediction(IntPtr layer, int id) => Layer(layer).HoldPrediction(id);

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_release_prediction")]
    public static void LayerReleasePrediction(IntPtr layer, int id) => Layer(layer).ReleasePrediction(id);

    /// <summary>DComp 层是否跑在硬件 GPU 上：1=是，0=WARP/非 DComp 层。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_hardware_gpu")]
    public static int LayerHardwareGpu(IntPtr layer)
        => layer != IntPtr.Zero && Layer(layer) is DCompInkLayer d && d.IsHardwareGpu ? 1 : 0;

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_transform")]
    public static void LayerTransform(IntPtr layer, float m11, float m12, float m21, float m22,
        float offsetX, float offsetY)
        => Layer(layer).Transform(new InkMatrix(m11, m12, m21, m22, offsetX, offsetY));

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_undo")]
    public static void LayerUndo(IntPtr layer) => Layer(layer).Undo();

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_redo")]
    public static void LayerRedo(IntPtr layer) => Layer(layer).Redo();

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_clear")]
    public static void LayerClear(IntPtr layer) => Layer(layer).Clear();

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_resize")]
    public static void LayerResize(IntPtr layer, int width, int height)
        => Layer(layer).Resize(width, height);

    /// <summary>
    /// 取渲染线程的帧统计：累计上屏帧数、累计呈现耗时、最近一帧耗时（都是 Stopwatch ticks）。
    /// 供宿主调试浮层算 FPS / 帧时间；宿主与 AOT 的静态变量不共享，所以只能从这里取。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_stats")]
    public static unsafe void LayerStats(IntPtr layer, long* frames, long* busyTicks, long* lastTicks)
    {
        long f = 0, b = 0, l = 0;
        if (layer != IntPtr.Zero)
            Layer(layer).GetFrameStats(out f, out b, out l);
        if (frames != null) *frames = f;
        if (busyTicks != null) *busyTicks = b;
        if (lastTicks != null) *lastTicks = l;
    }

    /// <summary>
    /// 取最近一次统计窗口内"采样 → 墨水提交"的 P50/P95/最大值（Stopwatch ticks），调试浮层用。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_latency")]
    public static unsafe void LayerLatency(IntPtr layer, long* p50, long* p95, long* max)
    {
        long a = 0, b = 0, c = 0;
        if (layer != IntPtr.Zero)
            Layer(layer).GetLatencyStats(out a, out b, out c);
        if (p50 != null) *p50 = a;
        if (p95 != null) *p95 = b;
        if (max != null) *max = c;
    }

    /// <summary>导出最近一段"等上一帧被 DWM 合成"的 P50/P95（Stopwatch ticks），调试浮层用。</summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_sync")]
    public static unsafe void LayerSync(IntPtr layer, long* p50, long* p95)
    {
        long a = 0, b = 0;
        if (layer != IntPtr.Zero)
            Layer(layer).GetSyncStats(out a, out b);
        if (p50 != null) *p50 = a;
        if (p95 != null) *p95 = b;
    }

    /// <summary>
    /// 导出当前墨迹为 SVG。AOT 边界上不能传托管字符串，path 是 UTF-8 字节串（不要求结尾 0）。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_export_svg")]
    public static unsafe void LayerExportSvg(IntPtr layer, byte* path, int length)
    {
        if (layer == IntPtr.Zero || path == null || length <= 0)
            return;
        try
        {
            Layer(layer).ExportSvg(Encoding.UTF8.GetString(path, length));
        }
        catch (Exception ex)
        {
            Log.Write($"[导出] SVG 失败：{ex}");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "tsink_layer_destroy")]
    public static void LayerDestroy(IntPtr layer)
    {
        if (layer == IntPtr.Zero)
            return;
        Layer(layer).Dispose();
        GCHandle.FromIntPtr(layer).Free();
    }

    private static InkSample Sample(float x, float y, float width, int r, int g, int b, int a, long ticks)
        => new(x, y, width, (byte)r, (byte)g, (byte)b, (byte)a, ticks);

    private static InkLayerBase Layer(IntPtr handle) => Get<InkLayerBase>(handle);

    private static IntPtr Alloc(object target) => GCHandle.ToIntPtr(GCHandle.Alloc(target));

    private static T Get<T>(IntPtr handle) => (T)GCHandle.FromIntPtr(handle).Target!;

    /// <summary>
    /// 开一块画布并跑一遍笔迹模型 + 渲染后端的 AOT 自检。
    /// 返回处理出的墨迹点数量（&gt;0 表示成功），负数为异常。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tsink_selfcheck")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DCompInkLayer))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(InkSurfaceWindow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RawHidTouch))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(RawMouseInput))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ContactTracker))]
    public static int SelfCheck()
    {
        try
        {
            long freq = Stopwatch.Frequency;
            long t0 = (long)(freq * 0.01);
            long step = (long)(freq * 0.01);

            var model = new StrokeModeler();
            var first = new InkSample(0f, 0f, 4f, 0, 0, 0, 255, t0);
            model.Reset(first);

            var output = new List<InkSample> { first };
            for (int i = 1; i <= 40; i++)
            {
                float x = i * 5f;
                float y = MathF.Sin(i * 0.15f) * 20f;
                model.Update(new InkSample(x, y, 4f, 0, 0, 0, 255, t0 + i * step), output);
            }

            model.Finish(output[^1], output);
            return output.Count;
        }
        catch (Exception ex)
        {
            return -ex.GetType().Name.Length;
        }
    }
}
