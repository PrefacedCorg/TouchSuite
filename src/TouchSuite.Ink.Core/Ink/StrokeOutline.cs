using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// 把一条带宽度折线转成"填充轮廓"，交给 ID2D1RenderTarget::FillGeometry 一次画完。
///
/// <para><b>为什么不是逐段 DrawLine</b>：每段单独画时，相邻线段的圆头在同一像素上反复合成，
/// 接缝处覆盖率被叠成接近全不透明，边缘梯度塌陷 → 斜线和粗笔上能看到台阶；
/// 变宽段还要切成平头子线拼楔形，末端补圆。整条轮廓一次填充后，
/// 一条笔画只被光栅化一次，抗锯齿和 alpha 都是对的。</para>
///
/// <para><b>轮廓怎么来</b>：沿折线按点法线做左侧/右侧偏移，得到两条边；两端各补一个半圆
/// （用 8 段折线近似，半径 ≥2px 时肉眼看不出多边形）。宽度渐变时左右偏移量按各自点的宽度取，
/// 两条边长度不同也不影响——D2D 会按填充规则处理自交。</para>
///
/// <para><b>退化情况</b>：单点画成圆；零宽点是"断笔"标记，遇到就断开成两条独立轮廓。</para>
/// </summary>
internal static class StrokeOutline
{
    /// <summary>半圆近似的段数（每端）。半径大时适当加段，避免粗笔端头看出棱角。</summary>
    private const int ArcSegmentsMin = 6;
    private const int ArcSegmentsMax = 18;

    /// <summary>一次提交给 D2D SinkAddLines 的点数上限，避免超长笔画撑爆临时数组。</summary>
    private const int ChunkSize = 4096;

    /// <summary>
    /// 生成轮廓（屏幕物理像素）：把折线按"断笔"（宽度 ≤ 0）切开，
    /// 每个连续段返回一个<b>独立的闭合环</b>。返回 null 表示这条笔迹没有可画的段。
    ///
    /// <para><b>为什么必须分开返回</b>：D2D 的一个 figure 是"一笔连续的闭合轮廓"，
    /// 把多个环塞进同一个 figure，环与环之间会被直线接起来 —— 表现就是虚线变实线、
    /// 几何图形的多条子路径之间连出一堆斜线（预览按子路径拆开所以正常，抬手合成
    /// 一条笔迹后才暴露）。调用方必须每个环各 BeginFigure/EndFigure 一次。</para>
    ///
    /// <para>每个环的走向：顺时针走左侧边 → 终点半圆 → 逆时针走右侧边 → 起点半圆。
    /// WINDING 填充规则下自交区域（急转弯）也只会被填一次。</para>
    /// </summary>
    public static List<List<Gfx.D2D1_POINT_2F>>? Build(List<InkSample> points, float[]? widths, int widthFrom)
    {
        int n = points.Count;
        if (n == 0)
            return null;
        if (n == 1)
        {
            float w0 = WidthAt(points, widths, widthFrom, 0);
            if (w0 <= 0.01f)
                return null;
            return new List<List<Gfx.D2D1_POINT_2F>> { Circle(points[0].X, points[0].Y, w0 * 0.5f) };
        }

        // 先把"断笔"（宽度 <= 0）切开：图形预览用零宽点分隔子路径。
        // 另外在"原地掉头"处也切开：折返点两侧的切向差 180°，直接连成一条轮廓时
        // 左右两条边会在端点互换，画出的轮廓在笔尖上缺半圆（快速来回画时最明显）。
        // 切开后两段各自有圆端帽，叠在一起仍然是同一笔迹、同一次填充。
        var loops = new List<List<Gfx.D2D1_POINT_2F>>();
        int start = 0;
        for (int i = 0; i <= n; i++)
        {
            bool breakHere = i == n || WidthAt(points, widths, widthFrom, i) <= 0.01f;
            bool turnBack = !breakHere && i > 0 && IsTurnBack(points, i);
            if (!breakHere && !turnBack)
                continue;
            if (i - start >= 2)
            {
                var loop = new List<Gfx.D2D1_POINT_2F>((i - start) * 2 + 32);
                if (AppendRun(points, widths, widthFrom, start, i - 1, loop))
                    loops.Add(MakePositive(loop));
            }
            else if (i - start == 1)
            {
                // 孤点：画个圆点
                float w = WidthAt(points, widths, widthFrom, start);
                if (w > 0.01f)
                    loops.Add(MakePositive(Circle(points[start].X, points[start].Y, w * 0.5f)));
            }
            start = breakHere ? i + 1 : i;
        }
        return loops.Count > 0 ? loops : null;
    }

    /// <summary>
    /// 把环统一成"正走向"（有向面积为正）。WINDING 填充下，反走向的环与正走向的环
    /// 重叠时会互相抵消 —— 一段轮廓里同时有正反两段（来回画、几何子路径方向不一致）
    /// 就会在重叠处出现全透明的洞。
    /// </summary>
    private static List<Gfx.D2D1_POINT_2F> MakePositive(List<Gfx.D2D1_POINT_2F> loop)
    {
        double area = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            Gfx.D2D1_POINT_2F a = loop[i];
            Gfx.D2D1_POINT_2F b = loop[(i + 1) % loop.Count];
            area += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        if (area < 0)
            loop.Reverse();
        return loop;
    }

    /// <summary>
    /// i 处是不是"原地掉头"：前后各 3 个点的平均方向夹角超过 120°。
    /// 快速来回画时折返发生在一两个采样之内，轮廓必须在折返点断开，
    /// 否则左右两条边在笔尖互换，端帽会被切成半个。
    /// </summary>
    private static bool IsTurnBack(List<InkSample> pts, int i)
    {
        const int Window = 3;
        if (i - Window < 0 || i + Window >= pts.Count)
            return false;
        float ax = pts[i].X - pts[i - Window].X, ay = pts[i].Y - pts[i - Window].Y;
        float bx = pts[i + Window].X - pts[i].X, by = pts[i + Window].Y - pts[i].Y;
        float al = MathF.Sqrt(ax * ax + ay * ay), bl = MathF.Sqrt(bx * bx + by * by);
        // 位移太短说明只是原地抖动，方向没有意义，不能判成掉头。
        if (al <= 1.0f || bl <= 1.0f)
            return false;
        float cos = (ax * bx + ay * by) / (al * bl);
        return cos < -0.5f;
    }

    /// <summary>重采样后相邻保留点的最小间距（物理像素）。</summary>
    private const float MinStep = 0.75f;

    /// <summary>
    /// i 处是不是拐点：用前后各 6 个采样（慢画时约 1–2px 弧长）的平均方向做比较，夹角超过 30° 就算。
    /// 单个采样之间的夹角在慢画时全是噪声，不能拿来判拐点。
    /// </summary>
    private static bool IsCorner(List<InkSample> pts, int from, int to, int i)
    {
        const int Window = 6;
        int a0 = Math.Max(from, i - Window);
        int b1 = Math.Min(to, i + Window);
        if (i - a0 < 3 || b1 - i < 3)
            return false;
        float ax = pts[i].X - pts[a0].X, ay = pts[i].Y - pts[a0].Y;
        float bx = pts[b1].X - pts[i].X, by = pts[b1].Y - pts[i].Y;
        float al = MathF.Sqrt(ax * ax + ay * ay), bl = MathF.Sqrt(bx * bx + by * by);
        // 窗口两端位移太短说明只是原地抖动，方向没有意义，不能判成拐点。
        if (al <= 0.8f || bl <= 0.8f)
            return false;
        float cos = (ax * bx + ay * by) / (al * bl);
        return cos < 0.866f;
    }

    /// <summary>把 [from, to] 这一段折线追加成闭合轮廓；点数不足返回 false。</summary>
    private static bool AppendRun(List<InkSample> pts, float[]? widths, int widthFrom,
        int from, int to, List<Gfx.D2D1_POINT_2F> outPts)
    {
        if (to - from + 1 < 2)
            return false;

        // 0) 先按弧长重采样，保留首末点。
        //    慢画时相邻采样只隔零点几像素，切线方向基本由传感器噪声决定；直接按 ±半宽
        //    偏移会让左右两条边来回折返，自交之后 WINDING 归零 —— 屏幕上就是笔画边缘
        //    被"啃"掉一条条细缝（截图上那种锯齿/镂空），而且越慢越明显。
        var keep = new List<int>(to - from + 2) { from };
        var isCorner = new List<bool>(to - from + 2) { false };
        float lx = pts[from].X, ly = pts[from].Y;
        for (int i = from + 1; i < to; i++)
        {
            // 拐点不参与抽稀：直角、尖角被按弧长抽稀后，粗笔在角上会被切成一条大斜边。
            bool corner = IsCorner(pts, from, to, i);
            float dx = pts[i].X - lx, dy = pts[i].Y - ly;
            if (!corner && dx * dx + dy * dy < MinStep * MinStep)
                continue;
            keep.Add(i);
            isCorner.Add(corner);
            lx = pts[i].X;
            ly = pts[i].Y;
        }
        keep.Add(to);
        isCorner.Add(false);
        int m = keep.Count;
        if (m < 2)
            return false;

        // 1) 左右两条边：法线用重采样点做中心差分（基线约 3px），噪声被压掉。
        var left = new List<Gfx.D2D1_POINT_2F>(m);
        var right = new List<Gfx.D2D1_POINT_2F>(m);
        for (int k = 0; k < m; k++)
        {
            int i = keep[k];
            float w = MathF.Max(0.01f, WidthAt(pts, widths, widthFrom, i) * 0.5f);
            (float nx, float ny) = NormalAt(pts, keep, k);
            var lp = new Gfx.D2D1_POINT_2F(pts[i].X + nx * w, pts[i].Y + ny * w);
            var rp = new Gfx.D2D1_POINT_2F(pts[i].X - nx * w, pts[i].Y - ny * w);

            // 折叠保护：偏移点沿笔画方向倒退时沿用上一个点，绝不生成回折。
            // 急转弯内侧本来就会折回来，把它压平只是让内侧变成一条弦，肉眼看不出来。
            // 但拐点本身不能压平 —— 拐点处上一段的切向和这一段的偏移方向天然相反，
            // 一压就成了横切整个角的弦（粗笔在角上被啃掉一大块）。
            bool turning = isCorner[k] || (k > 0 && isCorner[k - 1]);
            if (k > 0 && !turning)
            {
                int prev = keep[k - 1];
                float tx = pts[i].X - pts[prev].X;
                float ty = pts[i].Y - pts[prev].Y;
                if ((lp.X - left[k - 1].X) * tx + (lp.Y - left[k - 1].Y) * ty < 0f)
                    lp = left[k - 1];
                if ((rp.X - right[k - 1].X) * tx + (rp.Y - right[k - 1].Y) * ty < 0f)
                    rp = right[k - 1];
            }
            left.Add(lp);
            right.Add(rp);
        }

        outPts.AddRange(left);

        // 2) 终点半圆：从左端点绕到右端点
        float endW = WidthAt(pts, widths, widthFrom, to) * 0.5f;
        (float enx, float eny) = NormalAt(pts, keep, m - 1);
        AppendArc(outPts, pts[to].X, pts[to].Y, enx, eny, endW);

        // 3) 右侧边（逆向）
        for (int i = right.Count - 1; i >= 0; i--)
            outPts.Add(right[i]);

        // 4) 起点半圆：从右端点绕回左端点
        float startW = WidthAt(pts, widths, widthFrom, from) * 0.5f;
        (float snx, float sny) = NormalAt(pts, keep, 0);
        AppendArc(outPts, pts[from].X, pts[from].Y, -snx, -sny, startW);

        return true;
    }

    /// <summary>
    /// 第 k 个保留点的单位法线（左正右负）。基线取 ±2 个保留点：
    /// 慢画时相邻采样只差零点几像素，只用 ±1 个点等于拿噪声当方向。
    /// </summary>
    private static (float X, float Y) NormalAt(List<InkSample> pts, List<int> keep, int k)
    {
        int last = keep.Count - 1;
        int a = Math.Max(0, k - 2);
        int b = Math.Min(last, k + 2);
        if (a == b)
        {
            a = Math.Max(0, k - 1);
            b = Math.Min(last, k + 1);
        }
        float dx = pts[keep[b]].X - pts[keep[a]].X;
        float dy = pts[keep[b]].Y - pts[keep[a]].Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len <= 0.0001f)
            return (0f, -1f);
        return (-dy / len, dx / len);
    }

    /// <summary>
    /// 从 (nx,ny) 方向绕到 (-nx,-ny) 的半圆（顺时针），圆心 (cx,cy) 半径 r。
    /// 段数按半径走，粗笔端头才不会被看出是折线。
    /// </summary>
    private static void AppendArc(List<Gfx.D2D1_POINT_2F> outPts, float cx, float cy,
        float nx, float ny, float r)
    {
        if (r <= 0.01f)
            return;
        int seg = (int)MathF.Ceiling(r * 1.2f);
        seg = Math.Clamp(seg, ArcSegmentsMin, ArcSegmentsMax);

        // ⚠ 必须朝 **-t** 方向扫。
        // 法线 n = (-dy, dx) 是"左法线"，把 n 绕 **-90°** 才是笔的前进方向 d = (dx, dy)，
        // 再绕 -90° 才到 -n。也就是说：从 +n 顺时针（数学意义上的负角）扫 180° 画出的半圆，
        // 才是朝"笔尖外"鼓出去的那个端帽。
        // 之前写成 +t，端帽整个翻到笔画内侧，于是两端被一段圆弧向内切掉 —— 正是
        // "墨迹两头被一个圆切割、圆弧向内凹" 那个现象。
        for (int i = 1; i <= seg; i++)
        {
            float t = -MathF.PI * i / seg;
            float cos = MathF.Cos(t), sin = MathF.Sin(t);
            float px = nx * cos - ny * sin;
            float py = nx * sin + ny * cos;
            outPts.Add(new Gfx.D2D1_POINT_2F(cx + px * r, cy + py * r));
        }
    }

    private static List<Gfx.D2D1_POINT_2F> Circle(float cx, float cy, float r)
    {
        int seg = Math.Clamp((int)MathF.Ceiling(r * 2f), 8, 32);
        var pts = new List<Gfx.D2D1_POINT_2F>(seg);
        for (int i = 0; i < seg; i++)
        {
            float t = MathF.PI * 2f * i / seg;
            pts.Add(new Gfx.D2D1_POINT_2F(cx + MathF.Cos(t) * r, cy + MathF.Sin(t) * r));
        }
        return pts;
    }

    /// <summary>取第 i 点实际使用的笔宽（实时收锋窗口优先）。</summary>
    private static float WidthAt(List<InkSample> pts, float[]? widths, int widthFrom, int i)
    {
        if (widths is not null && widthFrom >= 0)
        {
            int k = i - widthFrom;
            if (k >= 0 && k < widths.Length)
                return widths[k];
        }
        return i >= 0 && i < pts.Count ? pts[i].Width : 0f;
    }

    /// <summary>
    /// 把轮廓环写进 ID2D1PathGeometry，再用一次 FillGeometry 填完。
    ///
    /// <para><b>每个环单独 BeginFigure/EndFigure</b>：figure 之间互不相连，虚线/断笔/
    /// 几何图形的各条子路径都不会被直线接起来；同时整条笔画仍然只被光栅化一次，
    /// 抗锯齿与 alpha 合成保持不变。</para>
    /// </summary>
    public static bool FillOutline(IntPtr renderTarget, IntPtr brush,
        List<List<Gfx.D2D1_POINT_2F>> loops, IntPtr factory)
    {
        int valid = 0;
        foreach (List<Gfx.D2D1_POINT_2F> loop in loops)
        {
            if (loop.Count >= 3)
                valid++;
        }
        if (valid == 0)
            return false;

        var createPath = Vtbl.Slot<Vtbl.FactoryCreatePathGeometry>(factory, Gfx.Factory.CreatePathGeometry);
        if (createPath(factory, out IntPtr path) < 0 || path == IntPtr.Zero)
            return false;
        try
        {
            var open = Vtbl.Slot<Vtbl.GeometryOpen>(path, Gfx.Path.Open);
            if (open(path, out IntPtr sink) < 0 || sink == IntPtr.Zero)
                return false;
            bool closed = false;
            try
            {
                var setFillMode = Vtbl.Slot<Vtbl.SinkSetFillMode>(sink, Gfx.Sink.SetFillMode);
                var beginFigure = Vtbl.Slot<Vtbl.SinkBeginFigure>(sink, Gfx.Sink.BeginFigure);
                var addLines = Vtbl.Slot<Vtbl.SinkAddLines>(sink, Gfx.Sink.AddLines);
                var endFigure = Vtbl.Slot<Vtbl.SinkEndFigure>(sink, Gfx.Sink.EndFigure);

                setFillMode(sink, Gfx.D2D1_FILL_MODE_WINDING);

                foreach (List<Gfx.D2D1_POINT_2F> loop in loops)
                {
                    if (loop.Count < 3)
                        continue;

                    beginFigure(sink, Vtbl.PackPoint(loop[0].X, loop[0].Y), Gfx.D2D1_FIGURE_BEGIN_FILLED);
                    int index = 1;
                    while (index < loop.Count)
                    {
                        int take = Math.Min(ChunkSize, loop.Count - index);
                        IntPtr buffer = Marshal.AllocHGlobal(take * 8);
                        try
                        {
                            for (int i = 0; i < take; i++, index++)
                                Marshal.WriteInt64(buffer, i * 8, (long)Vtbl.PackPoint(loop[index].X, loop[index].Y));
                            addLines(sink, buffer, (uint)take);
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(buffer);
                        }
                    }
                    endFigure(sink, Gfx.D2D1_FIGURE_END_CLOSED);
                }

                closed = Vtbl.Slot<Vtbl.SinkClose>(sink, Gfx.Sink.Close)(sink) >= 0;
            }
            finally
            {
                Vtbl.Release(sink);
            }
            if (!closed)
                return false;
            Vtbl.Slot<Vtbl.FillGeometry>(renderTarget, Gfx.Rt.FillGeometry)(renderTarget, path, brush, IntPtr.Zero);
            return true;
        }
        finally
        {
            Vtbl.Release(path);
        }
    }
}
