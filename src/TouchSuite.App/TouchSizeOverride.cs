namespace TouchSuite.App;

/// <summary>
/// 全局 Raw HID 接触计数覆盖：只替换 WLogical / HLogical，
/// 后续仍按设备 LogicalMax、屏幕分辨率和当前宽高换算方式计算物理尺寸。
/// </summary>
public static class TouchSizeOverride
{
    public const int MinimumRaw = 1;
    public const int MaximumRaw = 1_000_000;

    public static bool Enabled { get; private set; }
    public static int WidthRaw { get; private set; } = 1200;
    public static int HeightRaw { get; private set; } = 1800;

    public static event Action? Changed;

    public static bool TryGetRaw(out int widthRaw, out int heightRaw)
    {
        widthRaw = WidthRaw;
        heightRaw = HeightRaw;
        return Enabled
            && widthRaw >= MinimumRaw && widthRaw <= MaximumRaw
            && heightRaw >= MinimumRaw && heightRaw <= MaximumRaw;
    }

    public static void Set(bool enabled, int widthRaw, int heightRaw)
    {
        bool valid = widthRaw >= MinimumRaw && widthRaw <= MaximumRaw
                  && heightRaw >= MinimumRaw && heightRaw <= MaximumRaw;
        if (valid)
        {
            WidthRaw = widthRaw;
            HeightRaw = heightRaw;
        }

        Enabled = enabled && valid;
        Changed?.Invoke();
    }

    public static void Disable()
    {
        if (!Enabled) return;
        Enabled = false;
        Changed?.Invoke();
    }

    public static bool TryApplyToSample(TouchSample source, out TouchSample adjusted)
    {
        adjusted = source;
        if (source.Source != "RawHID" || !TryGetRaw(out int widthRaw, out int heightRaw))
            return false;

        IReadOnlyList<ContactRect>? contacts = source.Contacts?
            .Select(c => c with { WLogical = widthRaw, HLogical = heightRaw })
            .ToList();
        adjusted = source with
        {
            WidthLogical = widthRaw,
            HeightLogical = heightRaw,
            Contacts = contacts,
            OverrideWidthRaw = widthRaw,
            OverrideHeightRaw = heightRaw,
        };
        return true;
    }
}
