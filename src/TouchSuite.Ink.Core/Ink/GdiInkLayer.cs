using System.Diagnostics;
using System.Runtime.InteropServices;
using static TouchSuite.Ink.Gdi;

namespace TouchSuite.Ink;

/// <summary>
/// 无 DComp 的回退后端（参考 Inkeys 的 presenter 回退链）：DComp 不可用时改用
/// <b>UpdateLayeredWindow（ULW）+ GDI+</b> 把同一份笔画画到一个分层窗口上。
///
/// <para>为什么是 ULW：Win7 没有 DComp，但 ULW 从 XP 就有；它吃一张 32bpp 预乘 ARGB 的 DIB，
/// 由 DWM（Win7 起）/ 系统自己合成。这样墨迹层依然是一个独立的纯 Win32 窗口，
/// 不占 WPF 的 Canvas —— WPF 窗口只负责工具栏。</para>
///
/// <para>代价：GDI+ 是 CPU 光栅化，而且每帧（有脏区时）要把整幅重画+预乘，刷新率靠 8ms 节流。
/// 它只是"还能用"的降级路径，主设计仍然是 <see cref="DCompInkLayer"/>。</para>
/// </summary>
internal sealed class GdiInkLayer : InkLayerBase
{
    private const int PresentIntervalMs = 8;

    private readonly IntPtr _hwnd;
    private readonly int _originX, _originY;
    private int _width, _height;

    private readonly ManualResetEventSlim _initDone = new(false);
    private Thread? _thread;
    private volatile bool _ready;
    private volatile string _error = "";
    private bool _shutdown;

    // ---- 以下字段只在渲染线程上访问 ----
    private IntPtr _screenDc, _memDc, _dib, _oldDib, _bits;
    private IntPtr _gdiplusToken, _bitmap, _graphics;

    /// <summary>待删除笔画的临时合成层（同尺寸 ARGB 位图 + 全局 alpha 的 ImageAttributes）。</summary>
    private IntPtr _pendingBitmap, _pendingGraphics, _pendingAttrs;
    private const float PendingEraseAlpha = 0.35f;

    private readonly List<GdiStroke> _strokes = new();
    private readonly Dictionary<int, GdiStroke> _active = new();

    /// <summary>几何拖动预览（按触点分开），不参与撤销、不进 _strokes。</summary>
    private readonly Dictionary<int, GdiStroke> _previews = new();
    private readonly Stack<(IReadOnlyList<GdiStroke> Added, IReadOnlyList<GdiStroke> Removed)> _undo = new();
    private readonly Stack<(IReadOnlyList<GdiStroke> Added, IReadOnlyList<GdiStroke> Removed)> _redo = new();
    private readonly Dictionary<(uint Argb, int WidthTenth), IntPtr> _pens = new();
    private readonly Dictionary<uint, IntPtr> _brushes = new();

    /// <summary>位置模型输出缓冲（只在渲染线程用，复用以免每帧分配）。</summary>
    private readonly List<InkSample> _modeled = new();

    /// <summary>实时收锋的时间窗，必须与 DCompInkLayer.LiveTailSeconds 保持一致。</summary>
    private const double LiveTailSeconds = 0.055;

    private bool _dirty = true;
    private long _lastPresentStamp;

    public GdiInkLayer(IntPtr hwnd, int originX, int originY, int width, int height)
    {
        _hwnd = hwnd;
        _originX = originX;
        _originY = originY;
        _width = width;
        _height = height;
    }

    public override string BackendName => "ULW + GDI+ 回退层（无 DComp 时使用）";
    public override string LastError => _error;

    public override bool Initialize()
    {
        Log.Write($"GdiInkLayer: hwnd=0x{_hwnd.ToInt64():X} 原点=({_originX},{_originY}) 尺寸={_width}x{_height}");
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "GdiInk-Render" };
        _thread.Start();

        if (!_initDone.Wait(TimeSpan.FromSeconds(8)))
        {
            _error = "回退渲染线程初始化超时（8 秒）";
            Log.Write("GdiInkLayer: " + _error);
            return false;
        }
        return _ready;
    }

    // ================= 渲染线程 =================

    private void RenderLoop()
    {
        try
        {
            if (CreateResources())
                _ready = true;
            _initDone.Set();
            if (!_ready)
                return;

            while (true)
            {
                Process(Queue.Take());
                while (Queue.TryTake(out InkCommand? more))
                    Process(more);
                if (_shutdown)
                    break;

                // 呈现节流：等够一帧，把这段时间新到的样本一并吃掉，再只呈现最新状态。
                long due = _lastPresentStamp + Stopwatch.Frequency * PresentIntervalMs / 1000;
                while (true)
                {
                    long remain = due - Stopwatch.GetTimestamp();
                    if (remain <= 0)
                        break;
                    int ms = (int)Math.Ceiling(remain * 1000.0 / Stopwatch.Frequency);
                    if (!Queue.TryTake(out InkCommand? newer, ms))
                        break;
                    Process(newer);
                }
                if (_shutdown)
                    break;

                _lastPresentStamp = Stopwatch.GetTimestamp();
                Present();
            }
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding 之后 Take 会抛，属正常退出路径
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Write($"GdiInkLayer 渲染线程异常：{ex}");
            _initDone.Set();
        }
        finally
        {
            ReleaseAll();
            Log.Write("GdiInkLayer: 渲染线程退出");
        }
    }

    private bool CreateResources()
    {
        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        int status = GdiplusStartup(out _gdiplusToken, ref startup, IntPtr.Zero);
        Log.Write($"GdiplusStartup hr={status}");
        if (status != 0)
        {
            _error = $"GdiplusStartup 失败 ({status})";
            return false;
        }

        if (!CreateSurface())
            return false;

        // 先空呈现一次：ULW 失败就说明这台机器连回退路径都走不了，别让上层以为已经可用。
        _dirty = true;
        if (!Present())
        {
            _error = "UpdateLayeredWindow 失败";
            return false;
        }
        return true;
    }

    private bool CreateSurface()
    {
        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
        {
            _error = "GetDC(桌面) 失败";
            return false;
        }

        _memDc = CreateCompatibleDC(_screenDc);
        if (_memDc == IntPtr.Zero)
        {
            _error = "CreateCompatibleDC 失败";
            return false;
        }

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _width,
                biHeight = -_height,        // 负高度 = 自上而下的像素行，和 GDI+ 的 stride 方向一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,          // BI_RGB
            },
        };

        _dib = CreateDIBSection(_screenDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            _error = "CreateDIBSection 失败";
            return false;
        }
        _oldDib = SelectObject(_memDc, _dib);

        // 实测：GDI+ 的 stride 必须是正数（传负 stride 会在 GdipDrawLine 里直接 AV）。
        // DIB 已经是自上而下（biHeight 为负），配正 stride 时 GDI+ 的 (0,0) 正好是顶行，方向一致。
        int hr = GdipCreateBitmapFromScan0(_width, _height, _width * 4, PixelFormat32bppArgb, _bits, out _bitmap);
        if (hr != 0 || _bitmap == IntPtr.Zero)
        {
            _error = $"GdipCreateBitmapFromScan0 失败 ({hr})";
            return false;
        }

        hr = GdipGetImageGraphicsContext(_bitmap, out _graphics);
        if (hr != 0 || _graphics == IntPtr.Zero)
        {
            _error = $"GdipGetImageGraphicsContext 失败 ({hr})";
            return false;
        }

        GdipSetSmoothingMode(_graphics, SmoothingModeAntiAlias);
        Log.Write($"GdiInkLayer: DIB {_width}x{_height} 就绪");
        return true;
    }

    /// <summary>有脏区时：清空 DIB → 重画所有笔画 → 预乘 → ULW 提交。</summary>
    private bool Present()
    {
        if (!_dirty || _graphics == IntPtr.Zero)
            return _bits != IntPtr.Zero;

        ClearSurface();
        DrawAll();
        Premultiply();
        _dirty = false;

        var dst = new POINT(_originX, _originY);
        var src = new POINT(0, 0);
        var size = new SIZE(_width, _height);
        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = AC_SRC_ALPHA,
        };
        bool ok = UpdateLayeredWindow(_hwnd, _screenDc, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
        if (!ok)
            Log.Write($"UpdateLayeredWindow 失败，Win32 错误 {Marshal.GetLastWin32Error()}");
        return ok;
    }

    private unsafe void ClearSurface()
    {
        int bytes = _width * _height * 4;
        new Span<byte>((void*)_bits, bytes).Clear();
    }

    private void DrawAll()
    {
        // 半透明笔画（半透明笔色 / 线擦待删除）不能逐段压 alpha：相邻线段的圆头会在接缝处
        // 反复合成，重叠的地方越叠越深 —— 一段深一段浅，并不是墨没干。
        // 做法：把连续的、同一透明度的半透明笔画凑成一批，先按不透明画进临时位图，
        // 再整张按该 alpha 合成一次。遇到不透明笔画就先合成，保证层次顺序不乱。
        var batch = new List<GdiStroke>();
        int batchAlpha = -1;

        void FlushBatch()
        {
            if (batch.Count == 0)
                return;
            DrawBlendedStrokes(batch, batchAlpha);
            batch.Clear();
            batchAlpha = -1;
        }

        foreach (GdiStroke st in _strokes)
        {
            if (st.Points.Count == 0)
                continue;
            int alpha = EffectiveAlpha(st);
            if (alpha >= 255)
            {
                FlushBatch();
                DrawGdiStroke(_graphics, st, -1);
                continue;
            }
            if (batchAlpha != alpha)
            {
                FlushBatch();
                batchAlpha = alpha;
            }
            batch.Add(st);
        }
        FlushBatch();

        // 几何拖动预览画在正式墨迹之上；抬手后由正式笔画接替，样式一致所以看不出切换。
        foreach (GdiStroke st in _previews.Values)
            DrawGdiStroke(_graphics, st, -1);
    }

    /// <summary>一支笔画最终合成时用的 alpha（笔色 alpha × 线擦预览系数）。</summary>
    private static int EffectiveAlpha(GdiStroke st)
    {
        double alpha = st.Points[0].A / 255.0;
        if (st.PendingErase)
            alpha *= PendingEraseAlpha;
        return (int)Math.Round(alpha * 255);
    }

    /// <summary>一组同透明度的笔画：先按原色（不透明）画进临时位图，再整张按 alpha 合成一次。</summary>
    private void DrawBlendedStrokes(List<GdiStroke> strokes, int alpha)
    {
        if (!EnsurePendingLayer())
        {
            // 临时位图建不出来时退回逐段压 alpha（接缝仍会偏深，但至少能看出笔画是半透明的）。
            foreach (GdiStroke st in strokes)
                DrawGdiStroke(_graphics, st, alpha);
            return;
        }

        GdipGraphicsClear(_pendingGraphics, 0);
        foreach (GdiStroke st in strokes)
            DrawGdiStroke(_pendingGraphics, st, 255);

        var matrix = ColorMatrix.AlphaScale(alpha / 255f);
        GdipSetImageAttributesColorMatrix(_pendingAttrs, ColorAdjustTypeDefault, 1, ref matrix, IntPtr.Zero, 0);
        GdipDrawImageRectRect(_graphics, _pendingBitmap, 0f, 0f, _width, _height,
            0f, 0f, _width, _height, UnitPixel, _pendingAttrs, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>按需创建半透明合成用的临时位图 + ImageAttributes（alpha 每次合成前再设）。</summary>
    private bool EnsurePendingLayer()
    {
        if (_pendingBitmap != IntPtr.Zero)
            return true;

        int hr = GdipCreateBitmapFromScan0(_width, _height, 0, PixelFormat32bppArgb, IntPtr.Zero,
            out IntPtr bitmap);
        if (hr != 0 || bitmap == IntPtr.Zero)
        {
            Log.Write($"GdiInkLayer: 半透明合成层 CreateBitmap 失败 ({hr})");
            return false;
        }

        hr = GdipCreateImageAttributes(out IntPtr attrs);
        if (hr != 0 || attrs == IntPtr.Zero)
        {
            GdipDisposeImage(bitmap);
            Log.Write($"GdiInkLayer: 半透明合成层 CreateImageAttributes 失败 ({hr})");
            return false;
        }

        hr = GdipGetImageGraphicsContext(bitmap, out IntPtr graphics);
        if (hr != 0 || graphics == IntPtr.Zero)
        {
            GdipDisposeImageAttributes(attrs);
            GdipDisposeImage(bitmap);
            Log.Write($"GdiInkLayer: 半透明合成层 Graphics 失败 ({hr})");
            return false;
        }

        GdipSetSmoothingMode(graphics, SmoothingModeAntiAlias);
        _pendingBitmap = bitmap;
        _pendingGraphics = graphics;
        _pendingAttrs = attrs;
        return true;
    }

    /// <summary>
    /// 画一支笔画。
    /// <paramref name="forceAlpha"/> = -1 时用采样点自己的颜色/透明度；
    /// 0~255 时用这个 alpha 覆盖（255 = 画进合成层时用的不透明原色）。
    /// </summary>
    private void DrawGdiStroke(IntPtr graphics, GdiStroke st, int forceAlpha)
    {
        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n == 0)
            return;

        if (n == 1)
        {
            // 单点 = 还没真正写出去的点按（宿主会 Cancel），不落墨，避免按下时闪一个圆点。
            return;
        }

        float[]? live = st.LiveWidths;
        int liveFrom = st.LiveFrom;

        for (int i = 0; i + 1 < n; i++)
        {
            InkSample a = pts[i], b = pts[i + 1];
            float wa = WidthAt(pts, live, liveFrom, i);
            float wb = WidthAt(pts, live, liveFrom, i + 1);
            // 宽度 0 是断笔标记：几何图形由多条互不相连的子路径组成，用零宽点分隔。
            if (wa <= 0.01f || wb <= 0.01f)
                continue;
            float w = MathF.Max(0.5f, (wa + wb) * 0.5f);
            uint argb = Argb(a);
            if (forceAlpha >= 0)
                argb = (argb & 0x00FFFFFF) | ((uint)forceAlpha << 24);
            IntPtr pen = GetPen(argb, w);
            if (pen == IntPtr.Zero)
                continue;
            GdipDrawLine(graphics, pen, a.X, a.Y, b.X, b.Y);
        }
    }

    /// <summary>第 i 个采样实际使用的笔宽（实时收锋值优先，否则用点上固化的宽度）。</summary>
    private static float WidthAt(List<InkSample> pts, float[]? live, int from, int i)
    {
        if (live is not null && from >= 0 && i >= from && i - from < live.Length)
            return live[i - from];
        return pts[i].Width;
    }

    // ================= 收锋（与 DCompInkLayer 同一套算法，只是光栅化换成 GDI+） =================

    /// <summary>
    /// 每来一个采样就按"最后 <see cref="LiveTailSeconds"/> 秒"重算尾部有效笔宽。
    /// 窗口按时间取，所以快写尾巴长、慢写尾巴短；GDI 每帧整面重画，直接读这份宽度即可。
    /// </summary>
    private void UpdateLiveTaper(GdiStroke st)
    {
        st.LiveWidths = null;
        st.LiveFrom = -1;

        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n < 2 || pts[0].Ticks == 0 || !InkSettings.Taper)
            return;

        double endT = Seconds(pts[n - 1].Ticks);
        double startT = endT - LiveTailSeconds;
        int first = n - 1;
        while (first > 0 && Seconds(pts[first - 1].Ticks) >= startT)
            first--;

        float windowLength = 0f;
        float refRadius = pts[first].Width * 0.5f;
        for (int i = first + 1; i < n; i++)
        {
            windowLength += Dist(pts[i - 1], pts[i]);
            refRadius = MathF.Max(refRadius, pts[i].Width * 0.5f);
        }
        if (windowLength <= 0.5f || refRadius <= 0.1f)
            return;

        double age = SecondsSince(pts[n - 1].Ticks);
        float effective = windowLength * (1f - SmoothStep01((float)(age / LiveTailSeconds)));

        // 同一个输入间期内收锋长度只能缩短不能变长，否则笔尖每帧"呼吸"。
        long lastTicks = pts[n - 1].Ticks;
        if (st.LiveInputTicks == lastTicks && st.LiveEffective > 0f && effective > st.LiveEffective)
            effective = st.LiveEffective;
        st.LiveInputTicks = lastTicks;
        st.LiveEffective = effective;

        if (effective <= 0.5f)
            return;

        float tipScale = 1f - 0.7f * SmoothStep01(effective / (4f * refRadius));
        float taperStart = windowLength - effective;
        int count = n - first;
        float[] widths = new float[count];
        float arc = 0f;
        for (int i = first + 1; i < n; i++)
        {
            arc += Dist(pts[i - 1], pts[i]);
            widths[i - first] = pts[i].Width * TaperFactor(arc, taperStart, effective, tipScale);
        }
        widths[0] = pts[first].Width;
        st.LiveWidths = widths;
        st.LiveFrom = first;
    }

    /// <summary>抬笔固化：把最后一帧屏幕上的有效笔宽写回点数据，形状零跳变。</summary>
    private static bool SolidifyLiveTaper(GdiStroke st)
    {
        if (st.LiveWidths is not { Length: > 0 } live || st.LiveFrom < 0)
            return false;

        for (int i = st.LiveFrom; i < st.Points.Count; i++)
        {
            float w = i - st.LiveFrom < live.Length ? live[i - st.LiveFrom] : live[^1];
            st.Points[i] = st.Points[i] with { Width = w };
        }

        st.LiveWidths = null;
        st.LiveFrom = -1;
        st.LiveEffective = 0f;
        st.LiveInputTicks = 0;
        return true;
    }

    /// <summary>抬笔一次性收锋：停笔越久尾巴越短，超过时间窗就不出尾巴（与 DCompInkLayer.ApplyTaper 一致）。</summary>
    private static void ApplyFinalTaper(GdiStroke st, double ageSeconds)
    {
        if (st.Points.Count == 0 || st.Points[0].Ticks == 0 || !InkSettings.Taper)
            return;

        List<InkSample> pts = st.Points;
        int n = pts.Count;
        if (n < 2)
            return;

        double endT = Seconds(pts[n - 1].Ticks);
        double startT = endT - LiveTailSeconds;
        int first = n - 1;
        while (first > 0 && Seconds(pts[first - 1].Ticks) >= startT)
            first--;

        float windowLength = 0f;
        float refRadius = pts[first].Width * 0.5f;
        bool hasTime = false;
        for (int i = first + 1; i < n; i++)
        {
            windowLength += Dist(pts[i - 1], pts[i]);
            refRadius = MathF.Max(refRadius, pts[i].Width * 0.5f);
            hasTime |= pts[i].Ticks != pts[i - 1].Ticks;
        }
        if (!hasTime)
            windowLength = MathF.Max(pts[n - 1].Width * 4f, 14f);
        if (windowLength <= 0.5f || refRadius <= 0.1f)
            return;

        double age = Math.Clamp(ageSeconds, 0.0, LiveTailSeconds);
        float effective = windowLength * (1f - SmoothStep01((float)(age / LiveTailSeconds)));
        if (effective <= 0.5f)
            return;

        float tipScale = 1f - 0.7f * SmoothStep01(effective / (4f * refRadius));
        float taperStart = windowLength - effective;
        float arc = 0f;
        for (int i = first + 1; i < n; i++)
        {
            arc += Dist(pts[i - 1], pts[i]);
            if (arc <= taperStart)
                continue;
            pts[i] = pts[i] with { Width = pts[i].Width * TaperFactor(arc, taperStart, effective, tipScale) };
        }
    }

    private static float TaperFactor(float arc, float taperStart, float effective, float tipScale)
    {
        if (arc <= taperStart)
            return 1f;
        float progress = Math.Clamp((arc - taperStart) / effective, 0f, 1f);
        return 1f + (tipScale - 1f) * SmoothStep01(progress);
    }

    private static float SmoothStep01(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static double Seconds(long ticks) =>
        ticks <= 0 ? 0 : ticks / (double)Stopwatch.Frequency;

    private static double SecondsSince(long ticks)
    {
        if (ticks <= 0)
            return 0;
        long now = Stopwatch.GetTimestamp();
        return now <= ticks ? 0 : (now - ticks) / (double)Stopwatch.Frequency;
    }

    private static float Dist(InkSample a, InkSample b)
    {
        float dx = a.X - b.X, dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private void PushUndo((IReadOnlyList<GdiStroke> Added, IReadOnlyList<GdiStroke> Removed) entry)
    {
        _redo.Clear();          // 新编辑作废重做栈
        _undo.Push(entry);
    }

    /// <summary>被取消的笔画不应留在撤销栈里（否则撤销会变成空操作）。</summary>
    private void DropUndoForStroke(GdiStroke st)
    {
        if (_undo.Count == 0)
            return;
        (IReadOnlyList<GdiStroke> added, IReadOnlyList<GdiStroke> removed) = _undo.Peek();
        if (removed.Count == 0 && added.Count == 1 && ReferenceEquals(added[0], st))
            _undo.Pop();
    }

    private static uint Argb(InkSample s) => ((uint)s.A << 24) | ((uint)s.R << 16) | ((uint)s.G << 8) | s.B;

    private IntPtr GetPen(uint argb, float width)
    {
        int key = Math.Max(1, (int)MathF.Round(width * 10));
        if (_pens.TryGetValue((argb, key), out IntPtr cached))
            return cached;

        int hr = GdipCreatePen1(argb, key / 10f, UnitPixel, out IntPtr pen);
        if (hr != 0 || pen == IntPtr.Zero)
        {
            _pens[(argb, key)] = IntPtr.Zero;
            return IntPtr.Zero;
        }
        GdipSetPenLineJoin(pen, LineJoinRound);
        GdipSetPenStartCap(pen, LineCapRound);
        GdipSetPenEndCap(pen, LineCapRound);
        _pens[(argb, key)] = pen;
        return pen;
    }

    private IntPtr GetBrush(uint argb)
    {
        if (_brushes.TryGetValue(argb, out IntPtr cached))
            return cached;

        int hr = GdipCreateSolidFill(argb, out IntPtr brush);
        IntPtr result = hr == 0 ? brush : IntPtr.Zero;
        _brushes[argb] = result;
        return result;
    }

    /// <summary>
    /// ULW 要的是<b>预乘</b> ARGB；GDI+ 画出来是普通 ARGB（颜色保持原值，只有 alpha 变）。
    /// 这里逐像素把 RGB 乘以 alpha，否则半透明边缘会发白。
    /// </summary>
    private unsafe void Premultiply()
    {
        uint* p = (uint*)_bits;
        int count = _width * _height;
        for (int i = 0; i < count; i++)
        {
            uint v = p[i];
            uint a = v >> 24;
            if (a == 0)
            {
                p[i] = 0;
                continue;
            }
            if (a == 255)
                continue;

            uint r = (v >> 16) & 0xFF;
            uint g = (v >> 8) & 0xFF;
            uint b = v & 0xFF;
            p[i] = (a << 24)
                 | (((r * a / 255) & 0xFF) << 16)
                 | (((g * a / 255) & 0xFF) << 8)
                 | ((b * a / 255) & 0xFF);
        }
    }

    // ================= 命令处理（语义与 WPF 回退层一致） =================

    private void Process(InkCommand cmd)
    {
        switch (cmd)
        {
            case CmdBegin b:
                {
                    // 与 DCompInkLayer 同一套：有平滑开关 + 有时间戳才建模，否则直接用原始点。
                    StrokeModeler? modeler = null;
                    if (InkSettings.Smoothing && b.S.Ticks != 0)
                    {
                        modeler = new StrokeModeler();
                        modeler.Reset(b.S);
                    }

                    var created = new GdiStroke(b.Id, new List<InkSample> { b.S }) { Modeler = modeler };
                    _strokes.Add(created);
                    _active[b.Id] = created;
                    PushUndo((new[] { created }, Array.Empty<GdiStroke>()));
                    _dirty = true;
                    break;
                }
            case CmdExtend e:
                if (_active.TryGetValue(e.Id, out GdiStroke? stroke))
                {
                    if (stroke.Modeler is { } modeler)
                    {
                        _modeled.Clear();
                        if (modeler.Update(e.S, _modeled) == 0)
                            stroke.Points.Add(e.S);          // 时间戳异常等：退回原始点，保证笔画不断
                        else
                            stroke.Points.AddRange(_modeled);
                    }
                    else
                    {
                        stroke.Points.Add(e.S);
                    }

                    UpdateLiveTaper(stroke);
                    _dirty = true;
                }
                break;
            case CmdEnd end:
                {
                    if (_active.Remove(end.Id, out GdiStroke? done))
                    {
                        // 抬笔时距最后一次输入的时间：停住再抬，尾巴就短。
                        double liftAge = SecondsSince(done.Last.Ticks);

                        if (done.Modeler is { } modeler)
                        {
                            _modeled.Clear();
                            if (modeler.Finish(done.Last, _modeled) > 0)
                                done.Points.AddRange(_modeled);
                        }

                        // 优先把最后一帧屏幕上的收锋宽度固化下来；没有缓存才按抬笔时刻重算。
                        if (!SolidifyLiveTaper(done))
                            ApplyFinalTaper(done, liftAge);
                        _dirty = true;
                    }
                    break;
                }
            case CmdCancel cn:
                if (_active.Remove(cn.Id, out GdiStroke? cancelled))
                {
                    _strokes.Remove(cancelled);
                    DropUndoForStroke(cancelled);
                    _dirty = true;
                }
                break;
            case CmdCancelAllActive:
                if (_active.Count > 0)
                {
                    foreach (GdiStroke st in _active.Values)
                    {
                        _strokes.Remove(st);
                        DropUndoForStroke(st);
                    }
                    _active.Clear();
                    _dirty = true;
                }
                break;
            case CmdRemoveStroke rs:
                for (int i = _strokes.Count - 1; i >= 0; i--)
                {
                    if (_strokes[i].Id != rs.Id)
                        continue;
                    _active.Remove(rs.Id);
                    _strokes.RemoveAt(i);
                    _dirty = true;
                    break;
                }
                break;
            case CmdErase er:
                {
                    EraseCircle(er.X, er.Y, er.Radius);
                    break;
                }
            case CmdEraseRect er:
                {
                    RemoveStrokesInRect(er.X, er.Y, er.HalfW, er.HalfH);
                    break;
                }
            case CmdErasePreview ep:
                {
                    PreviewEraseCircle(ep.X, ep.Y, ep.Radius);
                    break;
                }
            case CmdEraseCommit:
                {
                    CommitPendingErase();
                    break;
                }
            case CmdShapePreview sp:
                {
                    if (sp.Points.Length < 2)
                        _previews.Remove(sp.PointerId);
                    else
                        _previews[sp.PointerId] = new GdiStroke(sp.PointerId, new List<InkSample>(sp.Points));
                    _dirty = true;
                    break;
                }
            case CmdShapePreviewCancel cp:
                {
                    if (_previews.Remove(cp.PointerId))
                        _dirty = true;
                    break;
                }
            case CmdShapePreviewClear:
                {
                    if (_previews.Count > 0)
                    {
                        _previews.Clear();
                        _dirty = true;
                    }
                    break;
                }
            case CmdTransform tr:
                {
                    var m = tr.Matrix;
                    float scale = MathF.Sqrt(MathF.Abs(m.M11 * m.M22 - m.M12 * m.M21));
                    scale = Math.Clamp(scale, 0.05f, 20f);
                    foreach (GdiStroke st in _strokes)
                    {
                        for (int i = 0; i < st.Points.Count; i++)
                        {
                            InkSample p = st.Points[i];
                            st.Points[i] = p with
                            {
                                X = p.X * m.M11 + p.Y * m.M21 + m.OffsetX,
                                Y = p.X * m.M12 + p.Y * m.M22 + m.OffsetY,
                                Width = p.Width * scale,
                            };
                        }
                        // 坐标已被整体变换，模型状态与收锋窗口都失效，避免后续按旧状态续算。
                        st.Modeler = null;
                        st.LiveWidths = null;
                        st.LiveFrom = -1;
                    }
                    _dirty = true;
                    break;
                }
            case CmdUndo:
                {
                    if (_undo.Count == 0)
                        break;
                    (IReadOnlyList<GdiStroke> added, IReadOnlyList<GdiStroke> removed) = _undo.Pop();
                    foreach (GdiStroke st in removed)
                        _strokes.Add(st);
                    foreach (GdiStroke st in added)
                        _strokes.Remove(st);
                    _redo.Push((added, removed));
                    _dirty = true;
                    break;
                }
            case CmdRedo:
                {
                    if (_redo.Count == 0)
                        break;
                    (IReadOnlyList<GdiStroke> added, IReadOnlyList<GdiStroke> removed) = _redo.Pop();
                    foreach (GdiStroke st in added)
                        _strokes.Add(st);
                    foreach (GdiStroke st in removed)
                        _strokes.Remove(st);
                    _undo.Push((added, removed));   // 放回撤销栈，不能清空重做栈
                    _dirty = true;
                    break;
                }
            case CmdClear:
                {
                    if (_strokes.Count == 0)
                        break;
                    var all = new List<GdiStroke>(_strokes);
                    _strokes.Clear();
                    _active.Clear();
                    PushUndo((Array.Empty<GdiStroke>(), all));
                    _dirty = true;
                    break;
                }
            case CmdResize rs:
                _width = Math.Max(1, rs.Width);
                _height = Math.Max(1, rs.Height);
                DestroySurface();
                if (CreateSurface())
                    _dirty = true;
                break;
            case CmdExportSvg ex:
                {
                    // 渲染线程独占笔画列表，导出必须排进这条命令流里做。
                    try
                    {
                        var points = new List<List<InkSample>>(_strokes.Count);
                        foreach (GdiStroke st in _strokes)
                        {
                            if (!st.PendingErase)
                                points.Add(st.Points);
                        }
                        int segments = SvgExporter.WriteFile(ex.Path, _width, _height, points);
                        Log.Write($"[导出] SVG {ex.Path} 笔画={points.Count} 线段={segments}");
                    }
                    catch (Exception err)
                    {
                        Log.Write($"[导出] SVG 失败：{err}");
                    }
                    break;
                }
            case CmdShutdown:
                _shutdown = true;
                break;
        }
    }

    private void EraseCircle(float x, float y, float radius)
    {
        var removed = new List<GdiStroke>();
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            GdiStroke st = _strokes[i];
            bool hit = false;
            foreach (InkSample p in st.Points)
            {
                float dx = p.X - x, dy = p.Y - y;
                float cut = radius + p.Width * 0.5f;
                if (dx * dx + dy * dy <= cut * cut)
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
                continue;
            removed.Add(st);
            _strokes.RemoveAt(i);
            _active.Remove(st.Id);
        }
        if (removed.Count > 0)
        {
            PushUndo((Array.Empty<GdiStroke>(), removed));
            _dirty = true;
        }
    }

    /// <summary>线擦预览：命中的整条笔画只标成待删除（半透明），不切段、不进撤销栈。</summary>
    private void PreviewEraseCircle(float x, float y, float radius)
    {
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            GdiStroke st = _strokes[i];
            if (st.PendingErase)
                continue;
            bool hit = false;
            foreach (InkSample p in st.Points)
            {
                float dx = p.X - x, dy = p.Y - y;
                float cut = radius + p.Width * 0.5f;
                if (dx * dx + dy * dy <= cut * cut)
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
                continue;
            st.PendingErase = true;
            _dirty = true;
        }
    }

    /// <summary>抬手提交：删除所有待删除笔画（可撤销）。</summary>
    private void CommitPendingErase()
    {
        var removed = new List<GdiStroke>();
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            GdiStroke st = _strokes[i];
            if (!st.PendingErase)
                continue;
            st.PendingErase = false;
            removed.Add(st);
            _strokes.RemoveAt(i);
            _active.Remove(st.Id);
        }
        if (removed.Count > 0)
        {
            PushUndo((Array.Empty<GdiStroke>(), removed));
            _dirty = true;
        }
    }

    private void RemoveStrokesInRect(float x, float y, float halfW, float halfH)
    {
        float left = x - halfW, right = x + halfW, top = y - halfH, bottom = y + halfH;
        var removed = new List<GdiStroke>();
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            GdiStroke st = _strokes[i];
            bool hit = false;
            foreach (InkSample p in st.Points)
            {
                float pad = p.Width * 0.5f;
                if (p.X + pad >= left && p.X - pad <= right && p.Y + pad >= top && p.Y - pad <= bottom)
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
                continue;
            removed.Add(st);
            _strokes.RemoveAt(i);
            _active.Remove(st.Id);
        }
        if (removed.Count > 0)
        {
            PushUndo((Array.Empty<GdiStroke>(), removed));
            _dirty = true;
        }
    }

    // ================= 清理 =================

    private void DestroySurface()
    {
        if (_pendingGraphics != IntPtr.Zero) { GdipDeleteGraphics(_pendingGraphics); _pendingGraphics = IntPtr.Zero; }
        if (_pendingAttrs != IntPtr.Zero) { GdipDisposeImageAttributes(_pendingAttrs); _pendingAttrs = IntPtr.Zero; }
        if (_pendingBitmap != IntPtr.Zero) { GdipDisposeImage(_pendingBitmap); _pendingBitmap = IntPtr.Zero; }
        if (_graphics != IntPtr.Zero) { GdipDeleteGraphics(_graphics); _graphics = IntPtr.Zero; }
        if (_bitmap != IntPtr.Zero) { GdipDisposeImage(_bitmap); _bitmap = IntPtr.Zero; }
        if (_oldDib != IntPtr.Zero) { SelectObject(_memDc, _oldDib); _oldDib = IntPtr.Zero; }
        if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; _bits = IntPtr.Zero; }
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
    }

    private void ReleaseAll()
    {
        foreach (IntPtr pen in _pens.Values)
            if (pen != IntPtr.Zero) GdipDeletePen(pen);
        foreach (IntPtr brush in _brushes.Values)
            if (brush != IntPtr.Zero) GdipDeleteBrush(brush);
        _pens.Clear();
        _brushes.Clear();

        DestroySurface();
        if (_screenDc != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, _screenDc); _screenDc = IntPtr.Zero; }
        if (_gdiplusToken != IntPtr.Zero) { GdiplusShutdown(_gdiplusToken); _gdiplusToken = IntPtr.Zero; }
    }

    public override void Dispose()
    {
        base.Dispose();
        try { _thread?.Join(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _initDone.Dispose();
    }
}

/// <summary>回退层的一支笔画（颜色随采样点带，宽度逐点存）。</summary>
internal sealed class GdiStroke
{
    public GdiStroke(int id, List<InkSample> points)
    {
        Id = id;
        Points = points;
    }

    public int Id { get; }
    public List<InkSample> Points { get; }

    /// <summary>位置模型（弹簧 + wobble + 固定间隔重采样）。关掉平滑或没有时间戳时为 null。</summary>
    public StrokeModeler? Modeler { get; set; }

    /// <summary>实时收锋的最后一帧有效笔宽，只覆盖点数组的尾部窗口。</summary>
    public float[]? LiveWidths { get; set; }

    /// <summary><see cref="LiveWidths"/> 对应的起始点索引；-1 = 没有缓存。</summary>
    public int LiveFrom { get; set; } = -1;

    /// <summary>上一帧的收锋长度（防抖：同一输入间期内只能缩短，不能变长）。</summary>
    public float LiveEffective { get; set; }

    /// <summary><see cref="LiveEffective"/> 对应的是哪一次输入（末点时间戳）。</summary>
    public long LiveInputTicks { get; set; }

    public InkSample Last => Points[^1];

    /// <summary>线擦的"待删除"标记：渲染成半透明，抬手提交后才真的删除。</summary>
    public bool PendingErase { get; set; }
}

/// <summary>ULW + GDI+ 回退后端用到的 Win32 / GDI / GDI+ 最小集合。</summary>
internal static class Gdi
{
    public const int PixelFormat32bppArgb = 0x0026200A;
    public const int UnitPixel = 2;
    public const int SmoothingModeAntiAlias = 4;
    public const int LineJoinRound = 2;
    public const int LineCapRound = 2;
    public const int AC_SRC_OVER = 0;
    public const int AC_SRC_ALPHA = 1;
    public const uint ULW_ALPHA = 2;

    /// <summary>GDI+ ColorAdjustType.Default：矩阵作用于所有颜色通道。</summary>
    public const int ColorAdjustTypeDefault = 0;

    /// <summary>GDI+ ColorMatrix：5×5 行主序。M33（第 4 行第 4 列）是 alpha 的缩放系数。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ColorMatrix
    {
        public float M00, M01, M02, M03, M04;
        public float M10, M11, M12, M13, M14;
        public float M20, M21, M22, M23, M24;
        public float M30, M31, M32, M33, M34;
        public float M40, M41, M42, M43, M44;

        /// <summary>单位矩阵，只把 alpha 乘上一个系数（颜色本身不动）。</summary>
        public static ColorMatrix AlphaScale(float scale) => new()
        {
            M00 = 1f,
            M11 = 1f,
            M22 = 1f,
            M33 = scale,
            M44 = 1f,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int CX, CY;
        public SIZE(int cx, int cy) { CX = cx; CY = cy; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern void GdiplusShutdown(IntPtr token);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format,
        IntPtr scan0, out IntPtr bitmap);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipGetImageGraphicsContext(IntPtr image, out IntPtr graphics);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDeleteGraphics(IntPtr graphics);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDisposeImage(IntPtr image);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipCreatePen1(uint color, float width, int unit, out IntPtr pen);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDeletePen(IntPtr pen);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipSetPenLineJoin(IntPtr pen, int lineJoin);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipSetPenStartCap(IntPtr pen, int startCap);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipSetPenEndCap(IntPtr pen, int endCap);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDrawLine(IntPtr graphics, IntPtr pen, float x1, float y1, float x2, float y2);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipGraphicsClear(IntPtr graphics, uint color);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipCreateImageAttributes(out IntPtr imageattr);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDisposeImageAttributes(IntPtr imageattr);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipSetImageAttributesColorMatrix(IntPtr imageattr, int type, int enable,
        ref ColorMatrix colorMatrix, IntPtr grayMatrix, int flags);

    /// <summary>带 ImageAttributes 的整图绘制（用 ColorMatrix 把整张临时位图按 35% 合成回主表面）。</summary>
    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDrawImageRectRect(IntPtr graphics, IntPtr image, float dstX, float dstY,
        float dstW, float dstH, float srcX, float srcY, float srcW, float srcH, int srcUnit,
        IntPtr imageAttributes, IntPtr callback, IntPtr callbackData);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipCreateSolidFill(uint color, out IntPtr brush);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipDeleteBrush(IntPtr brush);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    public static extern int GdipFillEllipse(IntPtr graphics, IntPtr brush, float x, float y, float width, float height);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
        ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    /// <summary>UPDATELAYEREDWINDOWINFO：带 prcDirty 的 ULW 提交，只更新脏区（D2D+ULW 后端用）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UPDATELAYEREDWINDOWINFO
    {
        public int cbSize;
        public IntPtr hdcDst;
        public IntPtr pptDst;
        public IntPtr psize;
        public IntPtr hdcSrc;
        public IntPtr pptSrc;
        public uint crKey;
        public IntPtr pblend;
        public uint dwFlags;
        public IntPtr prcDirty;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UPDATELAYEREDWINDOWINFO info);
}
