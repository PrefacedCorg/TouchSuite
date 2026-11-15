using System.Globalization;
using System.IO;
using System.Text;

namespace TouchSuite.Ink;

/// <summary>
/// 墨迹 → SVG。
///
/// <para><b>体积</b>：不是每两个采样输出一条 &lt;line&gt;，而是把"笔宽相近"的一串连续采样合并成
/// 一条 &lt;polyline&gt;（共用一个 stroke-width）。常宽笔画（手指书写没有压感变化）整支只剩一个元素，
/// 文件比逐段一条 line 小一个量级；收锋/压感区按 <see cref="WidthSpreadPx"/> 自动切成几条，
/// 视觉上最多差半根头发丝。</para>
///
/// <para>公共样式（fill / 圆头端点）提到 &lt;svg&gt; 根节点上靠继承，只有颜色和透明度写在每个
/// &lt;g&gt; 里。坐标向下取到 0.1px、只保留必要的小数位，也是体积优化的一部分。</para>
///
/// <para>坐标直接用屏幕物理像素，viewBox 与画面 1:1，导入其它软件不会缩放变形。
/// 宽度为 0 的采样是"断笔"标记（几何图形的多条子路径靠它分隔），跨过它的段不输出。</para>
/// </summary>
internal static class SvgExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>同一条 polyline 内允许的笔宽变化（px）。渲染层的等宽判定是 0.6，这里放宽一倍。</summary>
    private const float WidthSpreadPx = 1.2f;

    /// <summary>把笔画写成 SVG 文件，返回实际输出的线段数。</summary>
    public static int WriteFile(string path, int width, int height, IEnumerable<List<InkSample>> strokes)
    {
        int segments;
        string svg = Build(width, height, strokes, out segments);
        File.WriteAllText(path, svg, new UTF8Encoding(false));
        return segments;
    }

    private static string Build(int width, int height, IEnumerable<List<InkSample>> strokes, out int segments)
    {
        var sb = new StringBuilder(1 << 16);
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(width)
          .Append("\" height=\"").Append(height)
          .Append("\" viewBox=\"0 0 ").Append(width).Append(' ').Append(height)
          .Append("\" fill=\"none\" stroke-linecap=\"round\" stroke-linejoin=\"round\">\n");

        segments = 0;
        foreach (List<InkSample> pts in strokes)
            AppendStroke(sb, pts, ref segments);

        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>
    /// 一支笔画：按笔宽容差切成若干段连续折线，每段一条 &lt;polyline&gt;。
    /// 宽度超差时新段从上一个采样开始（共享端点），相邻段靠圆头相接，视觉上不断开。
    /// </summary>
    private static void AppendStroke(StringBuilder sb, List<InkSample> pts, ref int segments)
    {
        int n = pts.Count;
        if (n < 2)
            return;

        bool groupOpen = false;
        int runStart = -1;
        float minW = 0f, maxW = 0f, sumW = 0f;

        // 本地函数不能捕获 ref/out 参数，先在本方法内计数，最后再写回。
        int written = 0;

        void Flush(int endExclusive)
        {
            if (runStart < 0 || endExclusive - runStart < 2)
            {
                runStart = -1;
                return;
            }

            if (!groupOpen)
            {
                OpenGroup(sb, pts[0]);
                groupOpen = true;
            }

            sb.Append("<polyline points=\"");
            for (int i = runStart; i < endExclusive; i++)
            {
                if (i > runStart)
                    sb.Append(' ');
                sb.Append(Coord(pts[i].X)).Append(',').Append(Coord(pts[i].Y));
            }
            sb.Append("\" stroke-width=\"").Append(Num(sumW / (endExclusive - runStart))).Append("\"/>\n");
            written += endExclusive - runStart - 1;
            runStart = -1;
        }

        for (int i = 0; i < n; i++)
        {
            InkSample p = pts[i];
            if (p.Width <= 0.01f)
            {
                // 断笔标记：结束当前折线，这个点本身不画。
                Flush(i);
                continue;
            }

            if (runStart < 0)
            {
                runStart = i;
                minW = maxW = sumW = p.Width;
                continue;
            }

            float lo = MathF.Min(minW, p.Width);
            float hi = MathF.Max(maxW, p.Width);
            if (hi - lo > WidthSpreadPx)
            {
                // 笔宽超出容差：当前段画到 i-1，新段从 i-1 开始，两段共享端点。
                Flush(i);
                InkSample prev = pts[i - 1];
                runStart = i - 1;
                minW = MathF.Min(prev.Width, p.Width);
                maxW = MathF.Max(prev.Width, p.Width);
                sumW = prev.Width + p.Width;
                continue;
            }

            minW = lo;
            maxW = hi;
            sumW += p.Width;
        }

        Flush(n);
        if (groupOpen)
            sb.Append("</g>\n");

        segments += written;
    }

    private static void OpenGroup(StringBuilder sb, InkSample style)
    {
        sb.Append("<g stroke=\"#")
          .Append(Hex(style.R)).Append(Hex(style.G)).Append(Hex(style.B)).Append('"');
        if (style.A < 255)
            sb.Append(" stroke-opacity=\"").Append(Num(style.A / 255f)).Append('"');
        sb.Append(">\n");
    }

    /// <summary>坐标：保留 0.1px 精度（墨迹本身就是像素级的，再细没有意义，只会白占体积）。</summary>
    private static string Coord(float value) => value.ToString("0.#", Inv);

    /// <summary>笔宽 / 透明度。</summary>
    private static string Num(float value) => value.ToString("0.###", Inv);

    private static string Hex(byte channel) => channel.ToString("X2", Inv);
}
