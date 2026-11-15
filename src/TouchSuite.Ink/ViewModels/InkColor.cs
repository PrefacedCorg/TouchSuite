namespace TouchSuite.Ink;

/// <summary>
/// 8 位 sRGB 颜色（通道顺序 R/G/B/A）。
///
/// <para>工具栏状态（<see cref="InkToolViewModel"/>）与采样构造都用它，不把 WPF 的
/// <c>System.Windows.Media.Color</c> 渗进工具层：窗口需要画刷时在边界处转一次即可。
/// 将来画布搬到原生 Win32 时，这一层不用跟着改。</para>
/// </summary>
internal readonly record struct InkColor(byte R, byte G, byte B, byte A)
{
    /// <summary>不透明颜色（A = 255）。</summary>
    public static InkColor FromRgb(byte r, byte g, byte b) => new(r, g, b, 255);

    /// <summary>ARGB 顺序，与 <c>System.Windows.Media.Color.FromArgb</c> 的参数顺序一致。</summary>
    public static InkColor FromArgb(byte a, byte r, byte g, byte b) => new(r, g, b, a);
}
