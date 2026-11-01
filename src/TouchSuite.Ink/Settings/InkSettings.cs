using System.IO;
using System.Text.Json;

namespace TouchSuite.Ink;

/// <summary>设置窗口里的开关与预测模式（存到程序目录下 settings.json，读不到就用默认值）。</summary>
internal sealed class InkSettingsData
{
    public bool DComp { get; set; } = true;        // 是否用 DComp（GPU）墨迹层；关掉则退回 WPF 层
    public bool Prediction { get; set; } = true;   // 笔迹预测（外推笔尖）
    public bool Smoothing { get; set; } = true;    // 二次贝塞尔平滑
    public bool Taper { get; set; } = true;        // 笔锋（收笔渐细）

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
    private static readonly string FilePath =
        Path.Combine(AppContext.BaseDirectory, "settings.json");

    private static InkSettingsData _data = new();

    public static bool DComp
    {
        get => _data.DComp;
        set => _data.DComp = value;
    }

    public static bool Prediction
    {
        get => _data.Prediction;
        set => _data.Prediction = value;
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

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;
            string json = File.ReadAllText(FilePath);
            _data = JsonSerializer.Deserialize<InkSettingsData>(json) ?? new InkSettingsData();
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
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 无写权限就只在本次运行内生效
        }
    }
}
