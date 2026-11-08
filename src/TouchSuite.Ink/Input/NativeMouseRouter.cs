using System.Collections.Generic;

namespace TouchSuite.Ink;

/// <summary>
/// 原生鼠标路由：每只物理鼠标独立位置/按键/pointerId，直接决定落笔还是命中工具栏。
/// 这里不引用任何 WPF 类型；宿主实现 <see cref="IMouseHost"/> 只负责把结果转成墨迹或命令。
/// </summary>
internal sealed class NativeMouseRouter
{
    private readonly IMouseHost _host;
    private readonly HashSet<int> _down = new();
    private IReadOnlyList<ToolbarHit> _hits = Array.Empty<ToolbarHit>();

    public NativeMouseRouter(IMouseHost host)
    {
        _host = host;
    }

    public void SetToolbarHits(IReadOnlyList<ToolbarHit> hits) => _hits = hits;

    /// <summary>处理 WM_INPUT；返回 true 表示这是鼠标报文（触摸报文返回 false）。</summary>
    private int _traceCount;
    private int _pausedTrace;

    public bool TryHandle(IntPtr lParam)
    {
        if (!RawMouseInput.TryRead(lParam, out RawMouseInput.Event e, out _))
            return false;
        TryHandle(e);
        return true;
    }

    /// <summary>处理一条已经解析好的鼠标报文（独立输入线程归并后，在 UI 线程调用）。</summary>
    public bool TryHandle(RawMouseInput.Event e)
    {
        // 软件合成的事件（工具栏接管时补的按下）不再当物理输入。
        if (e.Injected)
            return true;

        // 鼠标模式：让点击穿到桌面去，也不显示软件光标。
        if (!_host.Annotating)
            return true;

        // 滑块/下拉弹层期间系统光标已交还给 WPF，这里全部放行。
        if (_host.SystemCursorActive)
        {
            // 暂停期间的按下/抬起不跟踪；恢复后别拿旧按键状态挡了新笔画。
            _down.Clear();
            if (_pausedTrace++ < 5)
                Log.Write($"[MouseRouter] 暂停中，丢弃 dev=0x{e.Device.ToInt64():X} id={e.PointerId} move={e.Move}");
            return true;
        }

        // 菜单/弹层开着：真实指针在操作 WPF 控件，别在画布上留墨。
        if (_host.MouseInputSuppressed)
        {
            _down.Clear();
            return true;
        }

        if (_traceCount++ < 40)
            Log.Write($"[MouseRouter] dev=0x{e.Device.ToInt64():X} id={e.PointerId} "
                    + $"x={e.X} y={e.Y} raw=({e.RawX},{e.RawY}) flags=0x{e.Flags:X} btn=0x{e.ButtonFlags:X} "
                    + $"down={e.Down} up={e.Up} move={e.Move} hits={_hits.Count}");

        bool wasDown = _down.Contains(e.PointerId);
        if (e.Down && !wasDown)
        {
            int hit = HitTest(e.X, e.Y);
            if (_traceCount <= 40)
                Log.Write($"[MouseRouter] 按下命中 hit={hit} at=({e.X},{e.Y})");
            if (hit > 0)
            {
                // 系统指针模式（单鼠标）：真实点击本来就落在 WPF 工具栏上，路由不能再补一次，
                // 否则按钮会被执行两遍。只在"隐藏系统指针 + 软件光标"的多鼠标模式下代理点击。
                if (!_host.SystemPointerMode)
                    _host.ToolbarDown(hit, e.X, e.Y);
            }
            else if (hit < 0)
            {
                _down.Add(e.PointerId);
                _host.MouseDown(e.PointerId, e.X, e.Y);
            }
            // hit == 0：工具栏背景，吞掉落笔但不执行命令
        }
        else if (e.Up && wasDown)
        {
            _down.Remove(e.PointerId);
            _host.MouseUp(e.PointerId);
        }
        else if (e.Move && wasDown)
        {
            _host.MouseMove(e.PointerId, e.X, e.Y);
        }

        _host.MouseCursor(e.PointerId, e.X, e.Y, e.LeftDown, true);
        return true;
    }

    /// <summary>返回 -1=没命中，0=工具栏背景，&gt;0=可点击项。</summary>
    private int HitTest(int x, int y)
    {
        // 控件排在背景后面，倒序先命中控件。
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Contains(x, y))
                return _hits[i].Id;
        }
        return -1;
    }
}
