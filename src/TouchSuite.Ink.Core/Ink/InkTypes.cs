using System.Collections.Concurrent;
using TouchSuite.RawInput;

namespace TouchSuite.Ink;

/// <summary>落笔工具（工具栏切换）。</summary>
internal enum InkToolKind
{
    Pen,
    Eraser,
}

/// <summary>
/// 一个采样点。位置是屏幕物理像素、原样不滤波；宽度已含压感与工具粗细。
/// <para><see cref="Ticks"/> 是采样时刻（<c>Stopwatch.GetTimestamp()</c> 的 QPC 计数），
/// 只给笔迹预测估速度用；手填的测试样本可以留 0，此时不预测。</para>
/// </summary>
internal readonly record struct InkSample(float X, float Y, float Width, byte R, byte G, byte B, byte A, long Ticks = 0);

/// <summary>矩形（屏幕物理像素，左闭右开）。</summary>
internal readonly record struct RectI(int L, int T, int R, int B)
{
    public static RectI Empty => new(int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
    public bool IsEmpty => R <= L || B <= T;
    public static RectI Union(RectI a, RectI b) =>
        new(Math.Min(a.L, b.L), Math.Min(a.T, b.T), Math.Max(a.R, b.R), Math.Max(a.B, b.B));
    public static RectI Around(float x, float y, float r) =>
        new((int)MathF.Floor(x - r - 2), (int)MathF.Floor(y - r - 2),
            (int)MathF.Ceiling(x + r + 2), (int)MathF.Ceiling(y + r + 2));
    public RectI Clamp(int w, int h)
    {
        int l = Math.Clamp(L, 0, w - 1), t = Math.Clamp(T, 0, h - 1);
        int r = Math.Clamp(R, l + 1, w), b = Math.Clamp(B, t + 1, h);
        return new RectI(l, t, r, b);
    }
    public bool Intersects(RectI o) => L < o.R && o.L < R && T < o.B && o.T < B;
}

/// <summary>
/// 2×3 仿射矩阵（双指平移/缩放/旋转）。只用系统无关的字段，避免墨迹层依赖 WPF 的 Matrix。
/// </summary>
internal readonly record struct InkMatrix(float M11, float M12, float M21, float M22, float OffsetX, float OffsetY);

/// <summary>一支墨迹（源数据，渲染线程独占）。</summary>
internal sealed class InkStroke
{
    public int Id { get; init; }
    public List<InkSample> Points { get; init; } = new();
    public RectI Bounds { get; set; } = RectI.Empty;

    /// <summary>位置模型（弹簧 + wobble + 固定间隔重采样）。关掉平滑或没有时间戳时为 null，直接用原始点。</summary>
    public StrokeModeler? Modeler { get; init; }

    /// <summary>
    /// 这条笔画是否允许实时预测。按输入源区分：触摸屏预测 / 鼠标预测各自独立开关。
    /// </summary>
    public bool Predict { get; init; } = true;

    /// <summary>线擦的"待删除"标记：拖动经过时先半透明显示，抬手才真正删除。</summary>
    public bool PendingErase { get; set; }

    /// <summary>
    /// 实时收锋的最后一帧有效笔宽（渲染线程写，抬笔固化用），只覆盖点数组的尾部窗口。
    /// <para>null = 这一帧没有收锋（或者这笔画已经固化完）。有了它，抬笔时只需要把这批宽度写回
    /// <see cref="Points"/>，形状和屏幕上最后一帧完全一致 —— 不会再"抬起后尾巴闪一下"。</para>
    /// </summary>
    public float[]? LiveWidths { get; set; }

    /// <summary><see cref="LiveWidths"/> 对应的起始点索引；-1 = 没有缓存。</summary>
    public int LiveFrom { get; set; } = -1;

    /// <summary>
    /// 上一帧的收锋长度（Inkeys 3 的防抖：同一个输入间期内收锋长度只能缩短不能变长）。
    /// 否则渲染节拍和采样节拍不同步，笔尖会每帧"呼吸"。
    /// </summary>
    public float LiveEffective { get; set; }

    /// <summary><see cref="LiveEffective"/> 对应的是哪一次输入（末点时间戳），换输入才允许重新变长。</summary>
    public long LiveInputTicks { get; set; }

    public InkSample Last => Points[^1];
}

/// <summary>撤销栈的一条记录。</summary>
internal sealed record UndoEntry(IReadOnlyList<InkStroke> Added, IReadOnlyList<InkStroke> Removed);

/// <summary>喂给渲染线程的命令（不可变，跨线程传递，所以不会共享可变状态）。</summary>
internal abstract record InkCommand;
internal sealed record CmdBegin(int Id, InkSample S, bool Predict) : InkCommand;
internal sealed record CmdExtend(int Id, InkSample S) : InkCommand;
internal sealed record CmdEnd(int Id) : InkCommand;
internal sealed record CmdCancel(int Id) : InkCommand;
internal sealed record CmdCancelAllActive : InkCommand;
internal sealed record CmdRemoveStroke(int Id) : InkCommand;
internal sealed record CmdErase(float X, float Y, float Radius) : InkCommand;
internal sealed record CmdEraseRect(float X, float Y, float HalfW, float HalfH) : InkCommand;
internal sealed record CmdErasePreview(float X, float Y, float Radius) : InkCommand;
internal sealed record CmdEraseCommit : InkCommand;
/// <summary>几何拖动预览：某触点当前的完整临时折线（整体替换上一次）。</summary>
internal sealed record CmdShapePreview(int PointerId, InkSample[] Points) : InkCommand;
internal sealed record CmdShapePreviewCancel(int PointerId) : InkCommand;
internal sealed record CmdShapePreviewClear : InkCommand;
internal sealed record CmdTransform(InkMatrix Matrix) : InkCommand;
internal sealed record CmdHoldPrediction(int Id) : InkCommand;
internal sealed record CmdReleasePrediction(int Id) : InkCommand;
internal sealed record CmdUndo : InkCommand;
internal sealed record CmdRedo : InkCommand;
internal sealed record CmdClear : InkCommand;
internal sealed record CmdResize(int Width, int Height) : InkCommand;
/// <summary>把当前已提交的笔画导出成 SVG 文件（在渲染线程上写，避免跨线程读笔画列表）。</summary>
internal sealed record CmdExportSvg(string Path) : InkCommand;
internal sealed record CmdShutdown : InkCommand;

/// <summary>墨迹层抽象：湿墨渲染后端的接口。UI 只往这里塞命令，不碰渲染细节。</summary>
internal interface IInkLayer : IDisposable
{
    /// <summary>后端名（写进标题栏，便于一眼看出是不是真跑在 DComp 上）。</summary>
    string BackendName { get; }

    /// <summary>初始化失败的原因（成功时为空）。</summary>
    string LastError { get; }

    bool Initialize();

    void Begin(int id, InkSample sample, bool predict);
    void Extend(int id, InkSample sample);
    void End(int id);
    /// <summary>撤销一根尚未抬起的笔画（双指手势起手时取消第一指墨迹）。</summary>
    void Cancel(int id);
    /// <summary>取消所有尚未抬起的湿墨（双指手势起手时清掉第一指预览）。</summary>
    void CancelAllActive();
    void RemoveStroke(int id);
    void Erase(float x, float y, float radius);
    /// <summary>矩形擦：以 (x,y) 为中心、半宽半高各 halfW/halfH 的轴对齐矩形，只切掉框内的笔迹。</summary>
    void EraseRect(float x, float y, float halfW, float halfH);
    /// <summary>线擦预览：命中整条笔画只标记为半透明（待删除），不真的删。</summary>
    void ErasePreview(float x, float y, float radius);
    /// <summary>线擦提交：删除所有被预览标记的笔画（可撤销）。</summary>
    void EraseCommit();
    /// <summary>几何拖动预览：某触点当前的完整临时折线（同一后端画笔风格，不进撤销栈）。</summary>
    void ShapePreview(int pointerId, IReadOnlyList<InkSample> points);
    /// <summary>收起某触点的几何预览（抬手或取消拖动时用）。</summary>
    void ShapePreviewCancel(int pointerId);
    /// <summary>收起全部几何预览（退出几何工具时用）。</summary>
    void ShapePreviewClear();
    /// <summary>把当前所有笔画按矩阵整体变换（双指平移/缩放/旋转）。</summary>
    void Transform(InkMatrix matrix);
    void Undo();
    /// <summary>重做：把上一次撤销的操作放回来。</summary>
    void Redo();
    void Clear();
    void Resize(int width, int height);
    /// <summary>渲染线程累计上屏帧数、累计呈现耗时与最近一帧耗时（Stopwatch ticks），供调试浮层算 FPS/帧时间。</summary>
    void GetFrameStats(out long frames, out long busyTicks, out long lastTicks);

    /// <summary>最近一次统计窗口内"采样 → 墨水提交"的 P50/P95/最大值（Stopwatch ticks），调试浮层用。</summary>
    void GetLatencyStats(out long p50Ticks, out long p95Ticks, out long maxTicks);

    /// <summary>最近一段"等上一帧被 DWM 合成"的 P50/P95 耗时（Stopwatch ticks），调试浮层用。</summary>
    void GetSyncStats(out long p50Ticks, out long p95Ticks);

    /// <summary>导出当前墨迹为 SVG（坐标 1:1 屏幕物理像素），由渲染线程同步写文件。</summary>
    void ExportSvg(string path);

    /// <summary>抬手确认窗口内冻结预测尾巴，避免它按 age 缩回后再在 End 闪现。</summary>
    void HoldPrediction(int id);
    void ReleasePrediction(int id);
}

/// <summary>
/// 墨迹承载窗口的抽象：一个永不接收输入的纯 Win32 全屏窗口，DComp / ULW 的输出挂在它上面。
/// <para>两种实现用的是同一份源码：原生核心（AOT）里的 NativeSurface，以及宿主内托管的
/// <see cref="InkSurfaceWindow"/>（没有原生核心时用它，画布照常能画）。</para>
/// </summary>
internal interface IMouseHost
{
    /// <summary>当前是不是批注（画布笔）模式；鼠标模式要放行鼠标，不能落笔。</summary>
    bool Annotating { get; }

    void MouseDown(int pointerId, float x, float y);
    void MouseMove(int pointerId, float x, float y);
    void MouseUp(int pointerId);
    /// <summary>软件光标位置（只给视图用，输入不经过 WPF）。</summary>
    void MouseCursor(int pointerId, float x, float y, bool down, bool visible);

    /// <summary>宿主是否临时把系统光标交还给 WPF（滑块拖动、下拉弹层期间），这段时间原生路由完全放行。</summary>
    bool SystemCursorActive { get; }

    /// <summary>
    /// 系统指针模式（单鼠标，或关闭了多鼠标支持）：鼠标就是真实系统指针，工具栏点击交给 WPF 处理，
    /// 路由不再重复执行点击。
    /// </summary>
    bool SystemPointerMode { get; }

    /// <summary>菜单/弹层/设置对话框打开期间返回 true：路由不得把鼠标移动和点击当成落笔。</summary>
    bool MouseInputSuppressed { get; }

    /// <summary>
    /// 工具栏按下：普通按钮由宿主直接执行点击；滑块/下拉框返回 true 表示宿主接管系统光标，
    /// 后续移动与抬起交给 WPF 原生逻辑处理（拖动、弹层选择都走系统鼠标）。
    /// </summary>
    bool ToolbarDown(int itemId, int x, int y);
}

/// <summary>工具栏可点击区域的屏幕矩形；Id=0 表示工具栏背景（吞掉落笔，不执行命令）。</summary>
internal readonly record struct ToolbarHit(int Id, int Left, int Top, int Right, int Bottom)
{
    public bool Contains(int x, int y) => x >= Left && y >= Top && x < Right && y < Bottom;
}

/// <summary>墨迹层表面的宿主抽象：一张覆盖全屏的置顶窗口，负责把输入与几何交给底层墨迹层。</summary>
/// <remarks>
/// 输入不从窗口消息来：触摸/笔由 RawInput 在输入线程解析成 <see cref="RawMouseInput.Event"/>，
/// 再经 <see cref="IMouseHost"/> 回调送进来，所以这里没有"再把消息转发给某个目标"这一层。
/// </remarks>
internal interface IInkSurface : IDisposable
{
    IntPtr Handle { get; }

    int X { get; }
    int Y { get; }
    int Width { get; }
    int Height { get; }

    /// <summary>把鼠标输入交给原生路由；宿主只提供回调。</summary>
    void SetMouseHost(IMouseHost host);
    void SetToolbarHits(IReadOnlyList<ToolbarHit> hits);

    /// <summary>输入线程解析好的一条鼠标报文：和落笔/工具栏走同一套原生路由。</summary>
    void HandleMouse(RawMouseInput.Event e);

    void SetVisible(bool visible);
}

/// <summary>把命令排队交给渲染线程的公共底座。</summary>
internal abstract class InkLayerBase : IInkLayer
{
    protected readonly BlockingCollection<InkCommand> Queue = new();
    private int _nextId;

    public abstract string BackendName { get; }
    public abstract string LastError { get; }
    public abstract bool Initialize();

    public int AllocateId() => Interlocked.Increment(ref _nextId);

    public void Begin(int id, InkSample sample, bool predict) => Post(new CmdBegin(id, sample, predict));
    public void Extend(int id, InkSample sample) => Post(new CmdExtend(id, sample));
    public void End(int id) => Post(new CmdEnd(id));
    public void Cancel(int id) => Post(new CmdCancel(id));
    public void CancelAllActive() => Post(new CmdCancelAllActive());
    public void RemoveStroke(int id) => Post(new CmdRemoveStroke(id));
    public void Erase(float x, float y, float radius) => Post(new CmdErase(x, y, radius));
    public void EraseRect(float x, float y, float halfW, float halfH) => Post(new CmdEraseRect(x, y, halfW, halfH));
    public void ErasePreview(float x, float y, float radius) => Post(new CmdErasePreview(x, y, radius));
    public void EraseCommit() => Post(new CmdEraseCommit());
    public void ShapePreview(int pointerId, IReadOnlyList<InkSample> points) => Post(new CmdShapePreview(pointerId, points.ToArray()));
    public void ShapePreviewCancel(int pointerId) => Post(new CmdShapePreviewCancel(pointerId));
    public void ShapePreviewClear() => Post(new CmdShapePreviewClear());
    public void Transform(InkMatrix matrix) => Post(new CmdTransform(matrix));
    public void Undo() => Post(new CmdUndo());
    public void Redo() => Post(new CmdRedo());
    public void Clear() => Post(new CmdClear());
    public void Resize(int width, int height) => Post(new CmdResize(width, height));

    /// <summary>统计口径由各后端自己维护，基类默认给 0。</summary>
    public virtual void GetFrameStats(out long frames, out long busyTicks, out long lastTicks)
    {
        frames = 0;
        busyTicks = 0;
        lastTicks = 0;
    }

    public virtual void GetLatencyStats(out long p50Ticks, out long p95Ticks, out long maxTicks)
    {
        p50Ticks = 0;
        p95Ticks = 0;
        maxTicks = 0;
    }

    public virtual void GetSyncStats(out long p50Ticks, out long p95Ticks)
    {
        p50Ticks = 0;
        p95Ticks = 0;
    }
    public void ExportSvg(string path) => Post(new CmdExportSvg(path));
    public void HoldPrediction(int id) => Post(new CmdHoldPrediction(id));
    public void ReleasePrediction(int id) => Post(new CmdReleasePrediction(id));

    protected void Post(InkCommand cmd)
    {
        try { Queue.Add(cmd); }
        catch (InvalidOperationException) { /* 队列已关闭（退出中） */ }
    }

    public virtual void Dispose()
    {
        try { Queue.Add(new CmdShutdown()); } catch (InvalidOperationException) { /* 忽略 */ }
        try { Queue.CompleteAdding(); } catch { /* 忽略 */ }
        GC.SuppressFinalize(this);
    }
}
