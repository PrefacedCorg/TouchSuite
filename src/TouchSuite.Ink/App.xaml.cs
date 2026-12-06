using System.Windows;
using System.Collections.Generic;
using TouchSuite.RawInput;

namespace TouchSuite.Ink;

public partial class App : Application
{
    /// <summary>--selftest：启动后自动推一条测试笔画然后退出，用来验证 DComp 通路（不碰真实输入）。</summary>
    public static bool SelfTest { get; private set; }

    /// <summary>--inputprobe：只测 RawInput 注册与收帧（不算绘制），10 秒后打印直方图并退出。</summary>
    public static bool InputProbe { get; private set; }

    /// <summary>--inputtrace：把 RawInput 每一步写成独立跟踪日志，供现场复现后分析。</summary>
    public static bool InputTraceEnabled { get; private set; }

    /// <summary>--selftest-hold：自检描完笔画后停 12 秒再退出，方便外部截图对比。</summary>
    public static bool SelfTestHold { get; private set; }

    /// <summary>--selftest-thick：自检画粗笔 + 强烈变宽，用来放大逐段拼接与轮廓填充的差异。</summary>
    public static bool SelfTestThick { get; private set; }

    /// <summary>

    protected override void OnStartup(StartupEventArgs e)
    {
        SelfTest = e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase));
        InputProbe = e.Args.Any(a => string.Equals(a, "--inputprobe", StringComparison.OrdinalIgnoreCase));
        SelfTestHold = e.Args.Any(a => string.Equals(a, "--selftest-hold", StringComparison.OrdinalIgnoreCase));
        SelfTestThick = e.Args.Any(a => string.Equals(a, "--selftest-thick", StringComparison.OrdinalIgnoreCase));
        // A/B 用：命令行强制开关，覆盖 settings.json（不写回文件）。
        if (e.Args.Any(a => string.Equals(a, "--segments", StringComparison.OrdinalIgnoreCase)))
            InkSettings.ForceBool(nameof(InkSettingsData.OutlineFill), false);
        if (e.Args.Any(a => string.Equals(a, "--no-simwidth", StringComparison.OrdinalIgnoreCase)))
            InkSettings.ForceBool(nameof(InkSettingsData.SimulatedWidth), false);

        InputTraceEnabled = e.Args.Any(a => string.Equals(a, "--inputtrace", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("TSINK_INPUT_TRACE") == "1";

        // 这两个输入算法开关在设置页里，命令行版本只做本次运行的临时覆盖（不落盘）。
        if (e.Args.Any(a => string.Equals(a, "--cidzero", StringComparison.OrdinalIgnoreCase)))
            InkSettings.ForceBool(nameof(InkSettingsData.CidZeroAlgorithm), true);
        if (e.Args.Any(a => string.Equals(a, "--no-cidzero", StringComparison.OrdinalIgnoreCase)))
            InkSettings.ForceBool(nameof(InkSettingsData.CidZeroAlgorithm), false);
        if (e.Args.Any(a => string.Equals(a, "--no-overflow-merge", StringComparison.OrdinalIgnoreCase)))
            InkSettings.ForceBool(nameof(InkSettingsData.OverflowMerge), false);

        Log.Write($"===== TouchSuite.Ink 启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        Log.Write($"系统: {Environment.OSVersion}  .NET {Environment.Version}  64位={Environment.Is64BitProcess}");
        Log.Write($"参数: [{string.Join(' ', e.Args)}]  selftest={SelfTest} inputprobe={InputProbe} "
                + $"inputtrace={InputTraceEnabled}");

        // RawInput 共享库不依赖宿主的日志实现，这里把它的诊断输出接到 Ink 的日志文件。
        RawInputDiagnostics.Sink = Log.Write;

        if (InputTraceEnabled)
        {
            InputTrace.Start();
            RawHidTouch.Trace = s => InputTrace.Write("R " + s);
        }
        Log.Write($"日志文件: {Log.FilePath}");

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write($"未处理异常：{args.Exception}");
            args.Handled = true;
        };

        CheckWin7Compatibility();

        base.OnStartup(e);
    }

    /// <summary>
    /// Win7 兼容自检（Win8+ 直接返回）：
    /// ① manifest 的 PerMonitorV2 在 Win7 上不生效，补一次系统 DPI 感知，否则物理像素坐标会错位；
    /// ② Win7 关闭 Aero 时 WPF 透明窗口会变成黑底，提示用户但不禁用功能。
    /// 必须在 StartupUri 创建窗口之前执行。
    /// </summary>
    private static void CheckWin7Compatibility()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return;

        if (OperatingSystem.IsWindowsVersionAtLeast(6, 1))
        {
            bool ok = Win32.SetProcessDPIAware();
            Log.Write($"[兼容] Win7 系统 DPI 感知兜底 SetProcessDPIAware={ok}");
        }

        int hr = Win32.DwmIsCompositionEnabled(out int enabled);
        if (hr < 0)
        {
            Log.Write($"[兼容] DwmIsCompositionEnabled 失败 (0x{hr:X8})，跳过 Aero 检查");
            return;
        }

        Log.Write($"[兼容] 桌面组合(Aero)={(enabled != 0 ? "开启" : "关闭")}");
        if (enabled != 0 || SelfTest || InputProbe)
            return;

        MessageBox.Show(
            "Windows Aero（桌面组合）当前未开启，工具栏的透明背景会显示为黑色。\n"
            + "请在「控制面板 → 个性化」中启用 Aero 主题后重新启动 TouchSuite。",
            "TouchSuite 批注", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        InputTrace.Stop();
        Log.Write("===== 退出 =====");
        base.OnExit(e);
    }
}
