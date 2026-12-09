using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TouchSuite.App;

namespace TouchSuite.InputSizeProbe;

/// <summary>
/// 研究用窗口：向窗口客户区中心注入「已知接触尺寸」的合成触摸，
/// 同时采集 WPF Touch / StylusPoint 与 RawInput HID 上报的接触尺寸做对照。
/// </summary>
public partial class MainWindow : Window
{
    private const int WM_INPUT = 0x00FF;

    private static readonly (int W, int H)[] TestSizes =
    {
        (40, 40), (100, 100), (120, 80), (80, 120), (200, 300),
    };

    private const int UpdateFrames = 12;
    private const int FrameDelayMs = 20;
    private const int AfterUpDelayMs = 250;

    private readonly bool _auto;
    private readonly ProbeTouchInjector _injector = new();
    private readonly List<HidReader.HidDeviceInfo> _hidDevices = new();
    private readonly Dictionary<string, RawDeviceStats> _rawDeviceStats = new(StringComparer.OrdinalIgnoreCase);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _running;
    private bool _closed;
    private int _wmInputErrors;

    private DpiScale _dpi = new(1.0, 1.0);

    private HidReader.RawTouchSample? _lastRaw;
    private long _lastRawTicks;

    private Size _lastTouchSize;
    private long _lastTouchTicks;

    private double? _lastStylusWidth;
    private double? _lastStylusHeight;
    private long _lastStylusTicks;

    private sealed class RawDeviceStats
    {
        public int Count;
        public string LastText = "";
    }

    public MainWindow(bool auto)
    {
        InitializeComponent();
        _auto = auto;
    }

    // ================= 生命周期 =================

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (PresentationSource.FromVisual(this) is HwndSource src)
        {
            _source = src;
            src.AddHook(WndProc);
        }

        _dpi = VisualTreeHelper.GetDpi(this);

        Append("== WPF × RawInput 触摸尺寸对照 ==");
        Append($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}　窗口 DPI：{_dpi.DpiScaleX:0.00}×{_dpi.DpiScaleY:0.00}　模式：{(_auto ? "--auto（自动测试后写文件并退出）" : "手动")}");

        try
        {
            _hidDevices.Clear();
            _hidDevices.AddRange(HidReader.Scan());
            PrintTouchDevices("初始扫描");
            bool ok = HidReader.Register(_hwnd);
            Append($"RawInput 注册（RIDEV_INPUTSINK）：{(ok ? "成功" : "失败")}");
        }
        catch (Exception ex)
        {
            Append("HID 初始化失败：" + ex.Message);
        }

        if (!_auto)
            return;

        // 自动模式：等窗口稳定后跑同一套测试，无论成败都把结果写盘再退出。
        try
        {
            await Task.Delay(800);
            await RunTestAsync();
        }
        catch (Exception ex)
        {
            Append("自动测试异常：" + ex);
        }
        finally
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "probe-results.txt");
                File.WriteAllText(path, ResultsBox.Text, new UTF8Encoding(false));
            }
            catch
            {
                // 写结果失败不阻塞退出
            }
            Application.Current.Shutdown();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        try { _source?.RemoveHook(WndProc); } catch { /* 退出阶段忽略 */ }
        try { _injector.Dispose(); } catch { /* 退出阶段忽略 */ }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        await RunTestAsync();
    }

    // ================= 测试主流程 =================

    private async Task RunTestAsync()
    {
        if (_running)
            return;

        _running = true;
        StartButton.IsEnabled = false;
        try
        {
            Append("");
            Append($"== 开始测试 {DateTime.Now:HH:mm:ss} ==");

            if (!_injector.Initialize())
            {
                Append("注入器初始化失败：" + _injector.LastErrorText);
                Append("无法注入合成触摸，测试终止。");
                return;
            }
            Append($"注入 API：{_injector.ApiName}；pointerId 固定 1，touchMask=CONTACTAREA");

            // 给 Windows 一点时间创建并上线合成指针的虚拟 HID 设备，再重扫能力表。
            await Task.Delay(300);
            try
            {
                _hidDevices.Clear();
                _hidDevices.AddRange(HidReader.Scan());
                PrintTouchDevices("注入器初始化后");
            }
            catch (Exception ex)
            {
                Append("注入器初始化后重扫失败：" + ex.Message);
            }

            _dpi = VisualTreeHelper.GetDpi(this);
            Append($"测试 DPI：{_dpi.DpiScaleX:0.00}×{_dpi.DpiScaleY:0.00}（PointToScreen 输出物理像素）");

            // 合成指针的虚拟 HID 设备刚上线时，第一组注入帧会被输入栈吞掉（上一轮 40×40 就是这样），
            // 先打一组热身帧，保证每个正式尺寸都能同时拿到 WPF 与 Raw 样本。
            await WarmUpAsync();

            var wpfRatios = new List<double>();
            var rawRatios = new List<double>();

            foreach ((int w, int h) in TestSizes)
                await RunSizeAsync(w, h, wpfRatios, rawRatios);

            Append("");
            Append($"注入帧：成功 {_injector.InjectedFrames}，失败 {_injector.FailedFrames}"
                + (_injector.FailedFrames > 0 ? $"（最近错误：{_injector.LastErrorText}）" : ""));

            Append("Raw 设备样本统计：" + (_rawDeviceStats.Count == 0
                ? "（无任何 RawInput 样本）"
                : string.Join("；", _rawDeviceStats.Select(kv =>
                    $"{kv.Key} ×{kv.Value.Count}（{kv.Value.LastText}）"))));

            if (wpfRatios.Count == 0 && rawRatios.Count == 0)
            {
                Append("比例：无可比数据（WPF 与 Raw 均未收到）。");
            }
            else
            {
                string wpfAvg = wpfRatios.Count > 0 ? $"{wpfRatios.Average():0.000}" : "无数据";
                string rawAvg = rawRatios.Count > 0 ? $"{rawRatios.Average():0.000}" : "无数据";
                Append($"比例：WPFpx/注入px = {wpfAvg}；Rawpx/注入px = {rawAvg}"
                    + $"（各尺寸 WPF：{JoinRatios(wpfRatios)}；Raw：{JoinRatios(rawRatios)}）");
            }

            Append($"== 测试结束 {DateTime.Now:HH:mm:ss} ==");
        }
        catch (Exception ex)
        {
            Append("测试异常：" + ex);
        }
        finally
        {
            _running = false;
            StartButton.IsEnabled = true;
        }
    }

    /// <summary>设备热身上线：注入一小段 20×20 触摸，丢弃结果，避免首组尺寸缺样本。</summary>
    private async Task WarmUpAsync()
    {
        Point center = PointToScreen(new Point(ActualWidth / 2.0, ActualHeight / 2.0));
        int cx = (int)Math.Round(center.X);
        int cy = (int)Math.Round(center.Y);

        _injector.Frame(cx, cy, 20, 20, down: true, up: false);
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(FrameDelayMs);
            _injector.Frame(cx + (i % 2 == 0 ? 1 : -1), cy, 20, 20, down: false, up: false);
        }
        await Task.Delay(FrameDelayMs);
        _injector.Frame(cx, cy, 20, 20, down: false, up: true);
        await Task.Delay(AfterUpDelayMs);

        Append("（已注入热身触点 20×20 px，排除设备首帧丢弃）");
    }

    /// <summary>单个尺寸：DOWN → 12 帧 UPDATE（±1px 抖动）→ UP，然后输出一行汇总。</summary>
    private async Task RunSizeAsync(int w, int h, List<double> wpfRatios, List<double> rawRatios)
    {
        long start = Environment.TickCount64;

        _lastRaw = null;
        _lastRawTicks = 0;
        _lastTouchTicks = 0;
        _lastStylusWidth = null;
        _lastStylusHeight = null;
        _lastStylusTicks = 0;

        var errors = new List<string>();

        Point center = PointToScreen(new Point(ActualWidth / 2.0, ActualHeight / 2.0));
        int cx = (int)Math.Round(center.X);
        int cy = (int)Math.Round(center.Y);

        if (!_injector.Frame(cx, cy, w, h, down: true, up: false))
            errors.Add("DOWN：" + _injector.LastErrorText);

        int lastX = cx;
        int lastY = cy;
        for (int i = 0; i < UpdateFrames; i++)
        {
            lastX = cx + (i % 2 == 0 ? -1 : 1);
            lastY = cy + (i % 2 == 0 ? 1 : -1);
            if (!_injector.Frame(lastX, lastY, w, h, down: false, up: false))
                errors.Add($"UPDATE#{i + 1}：" + _injector.LastErrorText);
            await Task.Delay(FrameDelayMs);
        }

        if (!_injector.Frame(lastX, lastY, w, h, down: false, up: true))
            errors.Add("UP：" + _injector.LastErrorText);

        await Task.Delay(AfterUpDelayMs);

        bool wpfSeen = _lastTouchTicks >= start;
        Size wpfSize = _lastTouchSize;
        HidReader.RawTouchSample? raw = _lastRawTicks >= start ? _lastRaw : null;

        string wpfText;
        if (!wpfSeen)
        {
            wpfText = "WPF 未收到";
        }
        else
        {
            double wpfPxW = wpfSize.Width * _dpi.DpiScaleX;
            double wpfPxH = wpfSize.Height * _dpi.DpiScaleY;
            wpfText = $"WPF {wpfSize.Width:0.00}×{wpfSize.Height:0.00} DIP "
                + $"(= {wpfPxW:0.0}×{wpfPxH:0.0} px @dpi {_dpi.DpiScaleX:0.00})";
            wpfRatios.Add((wpfPxW / w + wpfPxH / h) / 2.0);
        }

        string stylusText = $"StylusPoint W={Fmt(_lastStylusWidth)} H={Fmt(_lastStylusHeight)}";

        string rawText;
        if (raw is null)
        {
            rawText = "Raw 未收到";
        }
        else
        {
            string mmText = raw.WidthMm is double mw && raw.HeightMm is double mh
                ? $"{mw:0.00}×{mh:0.00} mm"
                : "mm 未声明";

            string pxText = "";
            if (raw.WidthMm is double mwPx && raw.HeightMm is double mhPx)
            {
                double rawPxW = mwPx / 25.4 * 96 * _dpi.DpiScaleX;
                double rawPxH = mhPx / 25.4 * 96 * _dpi.DpiScaleY;
                pxText = $"(={rawPxW:0.0}×{rawPxH:0.0} px)";
                rawRatios.Add((rawPxW / w + rawPxH / h) / 2.0);
            }

            rawText = $"Raw 逻辑 {raw.WidthLogical}×{raw.HeightLogical}"
                + $"/max {raw.WidthLogMax}×{raw.HeightLogMax} = {mmText}{pxText}";
        }

        string deviceName = raw?.DeviceName ?? "（无）";
        Append($"注入 {w}×{h} px | {wpfText} | {stylusText} | {rawText} | Raw设备 {deviceName}");

        if (errors.Count > 0)
            Append("  注入错误：" + string.Join("；", errors.Distinct().Take(4)));
    }

    // ================= WPF 输入采集 =================

    private void Window_PreviewTouchDown(object sender, TouchEventArgs e) => RecordTouch(e);

    private void Window_PreviewTouchMove(object sender, TouchEventArgs e) => RecordTouch(e);

    private void RecordTouch(TouchEventArgs e)
    {
        try
        {
            TouchPoint point = e.GetTouchPoint(this);
            _lastTouchSize = point.Size;             // DIP
            _lastTouchTicks = Environment.TickCount64;
        }
        catch
        {
            // 采集失败不影响测试
        }
    }

    private void Window_PreviewStylusDown(object sender, StylusEventArgs e) => RecordStylus(e);

    private void Window_PreviewStylusMove(object sender, StylusEventArgs e) => RecordStylus(e);

    private void RecordStylus(StylusEventArgs e)
    {
        try
        {
            StylusPointCollection points = e.GetStylusPoints(this);
            if (points.Count == 0)
                return;

            StylusPoint point = points[^1];

            double? width = null;
            double? height = null;
            if (point.HasProperty(StylusPointProperties.Width))
                width = point.GetPropertyValue(StylusPointProperties.Width);
            if (point.HasProperty(StylusPointProperties.Height))
                height = point.GetPropertyValue(StylusPointProperties.Height);

            _lastStylusWidth = width;
            _lastStylusHeight = height;
            _lastStylusTicks = Environment.TickCount64;
        }
        catch
        {
            // 采集失败不影响测试
        }
    }

    // ================= RawInput（WM_INPUT） =================

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUT)
        {
            try
            {
                HidReader.WmInputResult result = HidReader.TryHandleWmInput(lParam, out HidReader.RawTouchSample? sample);

                // 合成指针的虚拟 HID 设备是运行时才出现的：句柄不在能力表时重扫再解一次。
                if (result == HidReader.WmInputResult.UnknownDevice && HidReader.TryBeginAutoRescan())
                {
                    try
                    {
                        _hidDevices.Clear();
                        _hidDevices.AddRange(HidReader.Scan());
                    }
                    catch
                    {
                        // 重扫失败保持旧表
                    }
                    HidReader.TryHandleWmInput(lParam, out sample);
                }

                if (sample is not null)
                    RecordRaw(sample);
            }
            catch (Exception ex)
            {
                _wmInputErrors++;
                if (_wmInputErrors <= 3)
                    Append("WM_INPUT 解析异常：" + ex.Message);
            }
        }

        return IntPtr.Zero;
    }

    private void RecordRaw(HidReader.RawTouchSample sample)
    {
        if (!_rawDeviceStats.TryGetValue(sample.DeviceName, out RawDeviceStats? stats))
        {
            stats = new RawDeviceStats();
            _rawDeviceStats[sample.DeviceName] = stats;
        }
        stats.Count++;
        stats.LastText = $"W={sample.WidthLogical}/{sample.WidthLogMax} H={sample.HeightLogical}/{sample.HeightLogMax}";

        // 只采纳合成指针设备的样本作为对照对象。
        if (sample.DeviceName.Contains("Microsoft HID RID", StringComparison.OrdinalIgnoreCase))
        {
            _lastRaw = sample;
            _lastRawTicks = Environment.TickCount64;
        }
    }

    // ================= 辅助 =================

    private void PrintTouchDevices(string label)
    {
        List<HidReader.HidDeviceInfo> touch = _hidDevices.Where(d => d.IsTouchScreen).ToList();
        Append($"HID 触摸设备（{label}）：{touch.Count} 个（全部 HID 集合 {_hidDevices.Count} 个）");

        if (touch.Count == 0)
        {
            Append("  （未枚举到触摸类 HID 集合）");
            return;
        }

        foreach (HidReader.HidDeviceInfo d in touch)
        {
            Append($"  · {d.DeviceName} | 尺寸 W={d.HasWidth} H={d.HasHeight} 压感={d.HasPressure}"
                + $" | 逻辑屏 {d.GroupKey}");
        }
    }

    private void Append(string text)
    {
        if (_closed)
            return;
        ResultsBox.AppendText(text + Environment.NewLine);
        ResultsBox.ScrollToEnd();
    }

    private static string Fmt(double? value) => value is double v ? v.ToString("0.##") : "-";

    private static string JoinRatios(List<double> values)
        => values.Count == 0 ? "未收到" : string.Join("，", values.Select(v => v.ToString("0.000")));
}
