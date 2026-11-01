using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace TouchSuite.Ink;

/// <summary>橡皮形状：线擦（细点随笔画）、圆形擦、矩形擦。</summary>
internal enum EraserShape
{
    Line = 0,
    Circle = 1,
    Rect = 2,
}

/// <summary>双指行为：自动手势（阈值严，达不到就是多指书写）/ 多指书写 / 双指手势。</summary>
internal enum TwoFingerMode
{
    Auto = 0,
    MultiWrite = 1,
    Gesture = 2,
}

/// <summary>
/// 工具栏状态的唯一来源（MVVM 的 ViewModel）。
///
/// <para>这里只放"用户看得见、会改"的状态：模式、工具、颜色、粗细、橡皮形状、双指策略、手掌擦、几何工具。
/// 笔画输入/渲染的热路径直接读这些普通属性（不走通知），只有工具栏控件在属性变化时才刷新。</para>
/// </summary>
internal sealed class InkToolViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _annotating = true;
    private InkToolKind _tool = InkToolKind.Pen;
    private Color _penColor = Color.FromRgb(0xE2, 0x3D, 0x3D);
    private double _strokeWidth;
    private int _eraserModeIndex;
    private int _twoFingerModeIndex;
    private bool _palmEraseEnabled = true;
    private InkShapeKind _shapeTool = InkShapeKind.None;
    private string _statusText = "";

    public InkToolViewModel()
    {
        _strokeWidth = InkSettings.Width;
        _eraserModeIndex = Math.Clamp(InkSettings.EraserMode, 0, 2);
    }

    // ---- 鼠标 / 批注模式 ----

    public bool Annotating
    {
        get => _annotating;
        set
        {
            if (value != _annotating)
                _annotating = value;
            Raise(nameof(Annotating));
            Raise(nameof(IsMouseMode));
            Raise(nameof(IsAnnotateMode));
        }
    }

    public bool IsMouseMode => !_annotating;
    public bool IsAnnotateMode => _annotating;

    // ---- 笔 / 橡皮 ----

    public InkToolKind Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            Raise(nameof(Tool));
            Raise(nameof(IsPenTool));
            Raise(nameof(IsEraserTool));
        }
    }

    public bool IsPenTool
    {
        get => _tool == InkToolKind.Pen;
        set { if (value || _tool == InkToolKind.Pen) Tool = InkToolKind.Pen; }
    }

    public bool IsEraserTool
    {
        get => _tool == InkToolKind.Eraser;
        set { if (value || _tool == InkToolKind.Eraser) Tool = InkToolKind.Eraser; }
    }

    // ---- 颜色 / 粗细 ----

    public Color PenColor
    {
        get => _penColor;
        set
        {
            if (_penColor == value)
                return;
            _penColor = value;
            Raise();
        }
    }

    public double StrokeWidth
    {
        get => _strokeWidth;
        set
        {
            double v = Math.Clamp(value, 2, 32);
            if (Math.Abs(v - _strokeWidth) < 0.0001)
                return;
            _strokeWidth = v;
            Raise();
        }
    }

    // ---- 橡皮形状 ----

    public int EraserModeIndex
    {
        get => _eraserModeIndex;
        set
        {
            int v = Math.Clamp(value, 0, 2);
            if (v == _eraserModeIndex)
                return;
            _eraserModeIndex = v;
            Raise();
            Raise(nameof(EraserShape));
        }
    }

    public EraserShape EraserShape => (EraserShape)_eraserModeIndex;

    // ---- 双指策略 ----

    public int TwoFingerModeIndex
    {
        get => _twoFingerModeIndex;
        set
        {
            int v = Math.Clamp(value, 0, 2);
            if (v == _twoFingerModeIndex)
                return;
            _twoFingerModeIndex = v;
            Raise();
            Raise(nameof(TwoFingerMode));
            Raise(nameof(StrictGesture));
            Raise(nameof(GestureEnabled));
        }
    }

    public TwoFingerMode TwoFingerMode => (TwoFingerMode)_twoFingerModeIndex;

    /// <summary>自动模式用严格阈值；双指手势模式用常规阈值。</summary>
    public bool StrictGesture => TwoFingerMode == TwoFingerMode.Auto;

    /// <summary>手势逻辑是否启用（多指书写模式下彻底关闭）。</summary>
    public bool GestureEnabled => TwoFingerMode != TwoFingerMode.MultiWrite;

    // ---- 手掌擦 ----

    public bool PalmEraseEnabled
    {
        get => _palmEraseEnabled;
        set
        {
            if (value == _palmEraseEnabled)
                return;
            _palmEraseEnabled = value;
            Raise();
        }
    }

    // ---- 几何工具 ----

    public InkShapeKind ShapeTool
    {
        get => _shapeTool;
        set
        {
            if (value == _shapeTool)
                return;
            _shapeTool = value;
            Raise();
            Raise(nameof(ShapeLabel));
        }
    }

    public string ShapeLabel => _shapeTool switch
    {
        InkShapeKind.Line => "直线",
        InkShapeKind.Rectangle => "矩形",
        InkShapeKind.Square => "正方形",
        InkShapeKind.TriangleEquilateral => "等边三角",
        InkShapeKind.TriangleIsosceles => "等腰三角",
        InkShapeKind.TriangleRight => "直角三角",
        InkShapeKind.Circle => "圆",
        InkShapeKind.Ellipse => "椭圆",
        _ => "几何",
    };

    // ---- 状态栏 ----

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText == value)
                return;
            _statusText = value;
            Raise();
        }
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
