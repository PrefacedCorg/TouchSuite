using System.Globalization;
using System.IO;
using System.Text;

namespace TouchSuite.Ink;

/// <summary>设置窗口里的开关与预测模式（存到程序目录下 settings.json，读不到就用默认值）。</summary>
internal sealed class InkSettingsData
{
    public bool DComp { get; set; } = true;        // 是否用 DComp（GPU）墨迹层；关掉则走 D2D+ULW 回退（再失败才退 GDI+）
    public bool PredictionTouch { get; set; } = true; // 触摸屏笔迹预测（外推笔尖）
    public bool PredictionMouse { get; set; } = true; // 鼠标笔迹预测（外推笔尖）
    public bool Smoothing { get; set; } = true;    // 二次贝塞尔平滑
    public bool Taper { get; set; } = true;        // 笔锋（收笔渐细）
    /// <summary>笔迹用"整条轮廓一次填充"渲染，而不是逐段 DrawLine 拼圆头。</summary>
    public bool OutlineFill { get; set; } = true;
    /// <summary>速度→笔宽（慢写粗、快写细）；关掉则笔宽只由压力/固定宽度决定。</summary>
    public bool SimulatedWidth { get; set; } = true;
    /// <summary>
    /// 笔/手指输入源：true = WM_POINTER（真实时间戳、系统稳定 pointerId），
    /// false = 原来的 RawInput HID 自解析。鼠标始终走 RawInput。
    /// </summary>
    public bool PointerInput { get; set; } = true;

    /// <summary>
    /// 笔/手指输入源。Auto = 按系统版本选（Win8+ Pointer / Win7 WmTouch / 更早 RawInput）；
    /// 也可手动固定，用于在任意系统上回归某一条路径。
    /// </summary>
    public int InputSource { get; set; } = 0;
    /// <summary>实验：D2D+ULW 回退层改用纯 D3D11 三角形渲染（DComp 后端不受影响）。</summary>
    public bool D3DRender { get; set; }

    /// <summary>启用多鼠标支持：≥2 只鼠标才隐藏系统指针并各画一个软件光标；单鼠标仍用系统指针。</summary>
    public bool MultiMouse { get; set; } = true;

    /// <summary>粗细模式：0=固定宽度（用 Width），1=跟随触摸接触尺寸，2=触摸尺寸×WidthScale。</summary>
    public int WidthMode { get; set; } = 0;
    public double Width { get; set; } = 6;
    public double WidthScale { get; set; } = 2.5;
    /// <summary>压感对粗细的影响 0..1；0=完全按固定/触摸尺寸，1=完全按压力。</summary>
    public double PressureInfluence { get; set; } = 0;

    /// <summary>圆形擦/矩形擦的半径（像素）；线擦仍用笔宽派生的小半径。</summary>
    public double EraserAreaSize { get; set; } = 40;
    /// <summary>橡皮模式：0=线擦，1=圆形擦，2=矩形擦。</summary>
    public int EraserMode { get; set; }
}

internal static class InkSettings
{
    /// <summary>
    /// 配置文件路径。
    /// <para>NativeAOT 模块里的 <c>AppContext.BaseDirectory</c> 指向 dotnet 安装目录，
    /// 不是宿主 exe 目录；宿主在加载核心前会写入 <c>TSINK_HOST_DIR</c>，这里优先用它，
    /// 保证宿主和核心读写的是同一个 settings.json。</para>
    /// </summary>
    private static string FilePath
    {
        get
        {
            string? hostDir = Environment.GetEnvironmentVariable("TSINK_HOST_DIR");
            string dir = string.IsNullOrWhiteSpace(hostDir) ? AppContext.BaseDirectory : hostDir;
            return Path.Combine(dir, "settings.json");
        }
    }

    private static InkSettingsData _data = new();

    public static bool DComp
    {
        get => _data.DComp;
        set => _data.DComp = value;
    }

    public static bool PredictionTouch
    {
        get => _data.PredictionTouch;
        set => _data.PredictionTouch = value;
    }

    public static bool PredictionMouse
    {
        get => _data.PredictionMouse;
        set => _data.PredictionMouse = value;
    }

    public static bool Smoothing
    {
        get => _data.Smoothing;
        set => _data.Smoothing = value;
    }

    public static bool Taper
    {
        get => _data.Taper;
        set => _data.Taper = value;
    }

    public static bool OutlineFill
    {
        get => BoolOverride(nameof(InkSettingsData.OutlineFill), _data.OutlineFill);
        set => _data.OutlineFill = value;
    }

    public static bool SimulatedWidth
    {
        get => BoolOverride(nameof(InkSettingsData.SimulatedWidth), _data.SimulatedWidth);
        set => _data.SimulatedWidth = value;
    }

    public static bool PointerInput
    {
        get => BoolOverride(nameof(InkSettingsData.PointerInput), _data.PointerInput);
        set => _data.PointerInput = value;
    }

    public static int InputSource
    {
        get => IntOverride(nameof(InkSettingsData.InputSource), _data.InputSource);
        set => _data.InputSource = Math.Clamp(value, 0, 3);
    }

    /// <summary>解析后的实际输入源（Auto 已按系统版本展开）。</summary>
    public static InkInputSource ResolvedInputSource => InputSource switch
    {
        1 => InkInputSource.Pointer,
        2 => InkInputSource.WmTouch,
        3 => InkInputSource.RawInput,
        _ => WmTouchInput.ResolveAuto(),
    };

    public static bool D3DRender
    {
        get => _data.D3DRender;
        set => _data.D3DRender = value;
    }

    public static bool MultiMouse
    {
        get => _data.MultiMouse;
        set => _data.MultiMouse = value;
    }

    public static int WidthMode
    {
        get => _data.WidthMode;
        set => _data.WidthMode = Math.Clamp(value, 0, 2);
    }

    public static double Width
    {
        get => _data.Width;
        set => _data.Width = Math.Clamp(value, 1, 40);
    }

    public static double WidthScale
    {
        get => _data.WidthScale;
        set => _data.WidthScale = Math.Clamp(value, 0.5, 8);
    }

    public static double PressureInfluence
    {
        get => _data.PressureInfluence;
        set => _data.PressureInfluence = Math.Clamp(value, 0, 1);
    }

    public static double EraserAreaSize
    {
        get => _data.EraserAreaSize;
        set => _data.EraserAreaSize = Math.Clamp(value, 8, 200);
    }

    public static int EraserMode
    {
        get => _data.EraserMode;
        set => _data.EraserMode = Math.Clamp(value, 0, 2);
    }

    /// <summary>
    /// 读配置。这里刻意不用 <c>System.Text.Json</c> 的反射序列化：Core 是 NativeAOT 发布的，
    /// 反射路径在 AOT 下会直接失效（编译期还会报 IL2026 / IL3050）。字段就这么几个，手写扫描足够。
    /// </summary>
    /// <summary>
    /// 命令行强制值（--segments / --no-simwidth 等）。Load 读完盘要再套一遍，
    /// 否则命令行开关会被 settings.json 里的旧值覆盖掉 —— 这个坑实际踩过一次。
    /// </summary>
    /// <summary>
    /// 命令行覆盖：只作用在<b>读取</b>这一侧，绝不写回 <c>_data</c>。
    /// <para>踩过的坑：一开始是直接给 static 属性赋值，结果 <see cref="Save"/> 把调试用的
    /// <c>--segments</c> 假值写进了 settings.json，之后每次启动都变成逐段渲染，
    /// 排查了半天才发现"轮廓填充"其实一直在生效、只是被配置关掉了。</para>
    /// </summary>
    private static readonly Dictionary<string, bool> _cliBool = new();
    private static readonly Dictionary<string, int> _cliInt = new();

    /// <summary>登记一个命令行布尔覆盖（本次运行有效，不落盘）。</summary>
    public static void ForceBool(string name, bool value) => _cliBool[name] = value;

    /// <summary>登记一个命令行整数覆盖（本次运行有效，不落盘）。</summary>
    public static void ForceInt(string name, int value) => _cliInt[name] = value;

    private static bool BoolOverride(string name, bool fallback) =>
        _cliBool.TryGetValue(name, out bool v) ? v : fallback;

    private static int IntOverride(string name, int fallback) =>
        _cliInt.TryGetValue(name, out int v) ? v : fallback;

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            string json = File.ReadAllText(FilePath);
            DComp = ReadBool(json, nameof(InkSettingsData.DComp), DComp);
            // 兼容旧版单个 Prediction：没写新键时沿用它。
            bool legacyPrediction = ReadBool(json, "Prediction", true);
            PredictionTouch = ReadBool(json, nameof(InkSettingsData.PredictionTouch), legacyPrediction);
            PredictionMouse = ReadBool(json, nameof(InkSettingsData.PredictionMouse), legacyPrediction);
            Smoothing = ReadBool(json, nameof(InkSettingsData.Smoothing), Smoothing);
            Taper = ReadBool(json, nameof(InkSettingsData.Taper), Taper);
            OutlineFill = ReadBool(json, nameof(InkSettingsData.OutlineFill), OutlineFill);
            SimulatedWidth = ReadBool(json, nameof(InkSettingsData.SimulatedWidth), SimulatedWidth);
            PointerInput = ReadBool(json, nameof(InkSettingsData.PointerInput), PointerInput);
            InputSource = (int)ReadNumber(json, nameof(InkSettingsData.InputSource), InputSource);
            D3DRender = ReadBool(json, nameof(InkSettingsData.D3DRender), D3DRender);
            MultiMouse = ReadBool(json, nameof(InkSettingsData.MultiMouse), MultiMouse);
            WidthMode = (int)ReadNumber(json, nameof(InkSettingsData.WidthMode), WidthMode);
            Width = ReadNumber(json, nameof(InkSettingsData.Width), Width);
            WidthScale = ReadNumber(json, nameof(InkSettingsData.WidthScale), WidthScale);
            PressureInfluence = ReadNumber(json, nameof(InkSettingsData.PressureInfluence), PressureInfluence);
            EraserAreaSize = ReadNumber(json, nameof(InkSettingsData.EraserAreaSize), EraserAreaSize);
            EraserMode = (int)ReadNumber(json, nameof(InkSettingsData.EraserMode), EraserMode);
        }
        catch
        {
            // 配置坏了就用默认值，不影响启动
            _data = new InkSettingsData();
        }
    }

    public static void Save()
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"DComp\": ").Append(Bool(DComp)).Append(",\n");
            sb.Append("  \"PredictionTouch\": ").Append(Bool(PredictionTouch)).Append(",\n");
            sb.Append("  \"PredictionMouse\": ").Append(Bool(PredictionMouse)).Append(",\n");
            sb.Append("  \"Smoothing\": ").Append(Bool(Smoothing)).Append(",\n");
            sb.Append("  \"Taper\": ").Append(Bool(Taper)).Append(",\n");
            // Save 必须写 _data 原值：走 static getter 会把命令行的临时覆盖一起落盘，
            // 下次启动就变成"配置被调试开关改坏了"。
            sb.Append("  \"OutlineFill\": ").Append(Bool(_data.OutlineFill)).Append(",\n");
            sb.Append("  \"SimulatedWidth\": ").Append(Bool(_data.SimulatedWidth)).Append(",\n");
            sb.Append("  \"PointerInput\": ").Append(Bool(_data.PointerInput)).Append(",\n");
            sb.Append("  \"InputSource\": ").Append(_data.InputSource).Append(",\n");
            sb.Append("  \"D3DRender\": ").Append(Bool(D3DRender)).Append(",\n");
            sb.Append("  \"MultiMouse\": ").Append(Bool(MultiMouse)).Append(",\n");
            sb.Append("  \"WidthMode\": ").Append(WidthMode.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"Width\": ").Append(Number(Width)).Append(",\n");
            sb.Append("  \"WidthScale\": ").Append(Number(WidthScale)).Append(",\n");
            sb.Append("  \"PressureInfluence\": ").Append(Number(PressureInfluence)).Append(",\n");
            sb.Append("  \"EraserAreaSize\": ").Append(Number(EraserAreaSize)).Append(",\n");
            sb.Append("  \"EraserMode\": ").Append(EraserMode.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("}\n");
            File.WriteAllText(FilePath, sb.ToString());
        }
        catch
        {
            // 无写权限就只在本次运行内生效
        }
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>找到 <c>"Key"</c> 后面的冒号位置（找不到返回 -1）。</summary>
    private static int ValueStart(string json, string key)
    {
        int at = json.IndexOf('"' + key + '"', StringComparison.Ordinal);
        if (at < 0)
            return -1;
        int colon = json.IndexOf(':', at + key.Length + 2);
        return colon < 0 ? -1 : colon + 1;
    }

    private static bool ReadBool(string json, string key, bool fallback)
    {
        int start = ValueStart(json, key);
        if (start < 0)
            return fallback;
        ReadOnlySpan<char> rest = json.AsSpan(start).TrimStart();
        if (rest.StartsWith("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (rest.StartsWith("false", StringComparison.OrdinalIgnoreCase))
            return false;
        return fallback;
    }

    private static double ReadNumber(string json, string key, double fallback)
    {
        int start = ValueStart(json, key);
        if (start < 0)
            return fallback;
        ReadOnlySpan<char> rest = json.AsSpan(start).TrimStart();
        int end = 0;
        while (end < rest.Length &&
               ((rest[end] >= '0' && rest[end] <= '9') || rest[end] is '.' or '-' or '+' or 'e' or 'E'))
            end++;
        return double.TryParse(rest[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : fallback;
    }
}
