using System;
using System.Collections.Generic;

namespace TouchSuite.Ink;

/// <summary>
/// 几何层的二维点：<b>不依赖任何 UI 框架</b>。
///
/// <para>原来这里直接用了 WPF 的 <c>System.Windows.Point</c>，导致整个几何模块
/// 被绑死在 WPF 上 —— 既进不了 AOT 原生核心（Core 是 UseWPF=false），
/// 也没法在非 WPF 宿主里复用。几何只关心 x/y，没有任何理由依赖 UI 类型。</para>
/// </summary>
internal readonly record struct ShapePoint(double X, double Y)
{
    public static ShapePoint operator +(ShapePoint p, ShapeVector v) => new(p.X + v.X, p.Y + v.Y);
    public static ShapeVector operator -(ShapePoint a, ShapePoint b) => new(a.X - b.X, a.Y - b.Y);
}

/// <summary>几何层的二维向量（同样不依赖 UI 框架）。</summary>
internal readonly record struct ShapeVector(double X, double Y)
{
    public double Length => Math.Sqrt(X * X + Y * Y);
}

/// <summary>
/// 轴对齐包围盒（不依赖 UI 框架）。语义与 WPF 的 Rect(x, y, width, height) 一致，
/// 只保留几何识别真正用到的部分。
/// </summary>
internal readonly record struct ShapeRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
}


/// <summary>几何菜单里可选的图形（与手写识别的 <see cref="InkShapeKind"/> 分开）。</summary>
internal enum ShapeToolKind
{
    None,

    // 线条
    Line,
    DashedLine,
    DashDotLine,
    Arrow,

    // 平面图形
    Rectangle,
    Square,
    Parallelogram,
    Triangle,
    Circle,
    Ellipse,

    // 坐标系
    GridAxes,
    Axes,

    // 圆锥曲线
    EllipseFocus,
    EllipsePlain,
    HyperbolaAsymptote,
    HyperbolaPlain,
    ParabolaUp,
    ParabolaRight,

    // 三角函数曲线
    Sine,
    Cosine,
    Wave,
    Tangent,

    // 立体图形
    Cylinder,
    Cone,
    FrustumCone,
    Sphere,
    Prism3, Prism4, Prism5, Prism6,
    Pyramid3, Pyramid4, Pyramid5, Pyramid6,
    PyramidFrustum3, PyramidFrustum4, PyramidFrustum5, PyramidFrustum6,
}

internal enum ShapeCategory
{
    Line,
    Plane,
    Axes,
    Conic,
    Trig,
    Solid,
}

/// <summary>线型：实线 / 虚线 / 点划线。</summary>
internal enum ShapeLineStyle
{
    Solid,
    Dashed,
    DashDot,
}

/// <summary>
/// 一个图形的子路径：图形由多条互不相连的折线组成（坐标轴、立方体的隐藏边、虚线的一段）。
/// <paramref name="WidthScale"/> 让网格线/标注线能比主线细一些。
/// </summary>
internal sealed record ShapePath(List<ShapePoint> Points, bool Closed, ShapeLineStyle Style = ShapeLineStyle.Solid, float WidthScale = 1f);

/// <summary>
/// 菜单几何图形的生成器：给定拖动起止点，输出若干子路径；<see cref="Flatten"/> 再把它们
/// 展开成墨迹层认识的一条折线 —— 子路径之间插一个宽度 0 的"断笔"采样。
/// </summary>
internal static class ShapeBuilder
{
    // ---- 菜单目录（一级 = 类别，二级 = 具体图形）----
    public static readonly (ShapeCategory Cat, string Title, ShapeToolKind[] Items)[] Catalog =
    {
        (ShapeCategory.Line, "线条", new[]
        {
            ShapeToolKind.Line, ShapeToolKind.DashedLine, ShapeToolKind.DashDotLine, ShapeToolKind.Arrow,
        }),
        (ShapeCategory.Plane, "平面图形", new[]
        {
            ShapeToolKind.Rectangle, ShapeToolKind.Square, ShapeToolKind.Parallelogram,
            ShapeToolKind.Triangle, ShapeToolKind.Circle, ShapeToolKind.Ellipse,
        }),
        (ShapeCategory.Axes, "坐标系", new[]
        {
            ShapeToolKind.GridAxes, ShapeToolKind.Axes,
        }),
        (ShapeCategory.Conic, "圆锥曲线", new[]
        {
            ShapeToolKind.EllipseFocus, ShapeToolKind.EllipsePlain,
            ShapeToolKind.HyperbolaAsymptote, ShapeToolKind.HyperbolaPlain,
            ShapeToolKind.ParabolaUp, ShapeToolKind.ParabolaRight,
        }),
        (ShapeCategory.Trig, "三角函数", new[]
        {
            ShapeToolKind.Sine, ShapeToolKind.Cosine, ShapeToolKind.Wave, ShapeToolKind.Tangent,
        }),
        (ShapeCategory.Solid, "立体图形", new[]
        {
            ShapeToolKind.Cylinder, ShapeToolKind.Cone, ShapeToolKind.FrustumCone, ShapeToolKind.Sphere,
            ShapeToolKind.Prism3, ShapeToolKind.Prism4, ShapeToolKind.Prism5, ShapeToolKind.Prism6,
            ShapeToolKind.Pyramid3, ShapeToolKind.Pyramid4, ShapeToolKind.Pyramid5, ShapeToolKind.Pyramid6,
            ShapeToolKind.PyramidFrustum3, ShapeToolKind.PyramidFrustum4,
            ShapeToolKind.PyramidFrustum5, ShapeToolKind.PyramidFrustum6,
        }),
    };

    private static readonly Dictionary<ShapeToolKind, string> Names = new()
    {
        [ShapeToolKind.Line] = "实线",
        [ShapeToolKind.DashedLine] = "虚线",
        [ShapeToolKind.DashDotLine] = "点划线",
        [ShapeToolKind.Arrow] = "箭头",
        [ShapeToolKind.Rectangle] = "矩形",
        [ShapeToolKind.Square] = "正方形",
        [ShapeToolKind.Parallelogram] = "平行四边形",
        [ShapeToolKind.Triangle] = "三角形",
        [ShapeToolKind.Circle] = "圆",
        [ShapeToolKind.Ellipse] = "椭圆",
        [ShapeToolKind.GridAxes] = "网格坐标系",
        [ShapeToolKind.Axes] = "无网格坐标系",
        [ShapeToolKind.EllipseFocus] = "带焦点椭圆",
        [ShapeToolKind.EllipsePlain] = "无焦点椭圆",
        [ShapeToolKind.HyperbolaAsymptote] = "带渐近线双曲线",
        [ShapeToolKind.HyperbolaPlain] = "无渐近线双曲线",
        [ShapeToolKind.ParabolaUp] = "开口上抛物线",
        [ShapeToolKind.ParabolaRight] = "开口右抛物线",
        [ShapeToolKind.Sine] = "正弦",
        [ShapeToolKind.Cosine] = "余弦",
        [ShapeToolKind.Wave] = "波浪",
        [ShapeToolKind.Tangent] = "正切",
        [ShapeToolKind.Cylinder] = "圆柱",
        [ShapeToolKind.Cone] = "圆锥",
        [ShapeToolKind.FrustumCone] = "圆台",
        [ShapeToolKind.Sphere] = "球",
        [ShapeToolKind.Prism3] = "三棱柱",
        [ShapeToolKind.Prism4] = "四棱柱",
        [ShapeToolKind.Prism5] = "五棱柱",
        [ShapeToolKind.Prism6] = "六棱柱",
        [ShapeToolKind.Pyramid3] = "三棱锥",
        [ShapeToolKind.Pyramid4] = "四棱锥",
        [ShapeToolKind.Pyramid5] = "五棱锥",
        [ShapeToolKind.Pyramid6] = "六棱锥",
        [ShapeToolKind.PyramidFrustum3] = "三棱台",
        [ShapeToolKind.PyramidFrustum4] = "四棱台",
        [ShapeToolKind.PyramidFrustum5] = "五棱台",
        [ShapeToolKind.PyramidFrustum6] = "六棱台",
    };

    public static string Label(ShapeToolKind kind) => Names.TryGetValue(kind, out string? name) ? name : "几何";

    // ================= 生成 =================

    public static List<ShapePath> Build(ShapeToolKind kind, ShapePoint a, ShapePoint b)
    {
        var paths = new List<ShapePath>();
        double l = Math.Min(a.X, b.X), r = Math.Max(a.X, b.X);
        double t = Math.Min(a.Y, b.Y), bt = Math.Max(a.Y, b.Y);
        double w = r - l, h = bt - t;
        double cx = (l + r) / 2, cy = (t + bt) / 2;

        switch (kind)
        {
            // ---------- 线条 ----------
            case ShapeToolKind.Line:
                paths.Add(new ShapePath(new List<ShapePoint> { a, b }, false));
                break;
            case ShapeToolKind.DashedLine:
                paths.Add(new ShapePath(new List<ShapePoint> { a, b }, false, ShapeLineStyle.Dashed));
                break;
            case ShapeToolKind.DashDotLine:
                paths.Add(new ShapePath(new List<ShapePoint> { a, b }, false, ShapeLineStyle.DashDot));
                break;
            case ShapeToolKind.Arrow:
                {
                    paths.Add(new ShapePath(new List<ShapePoint> { a, b }, false));
                    double dx = b.X - a.X, dy = b.Y - a.Y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len > 1)
                    {
                        double ux = dx / len, uy = dy / len;
                        double head = Math.Min(26, len * 0.3);
                        ShapeVector h1 = Rotate(ux, uy, head, 0.42);
                        ShapeVector h2 = Rotate(ux, uy, head, -0.42);
                        ShapePoint p1 = new(b.X - h1.X, b.Y - h1.Y);
                        ShapePoint p2 = new(b.X - h2.X, b.Y - h2.Y);
                        paths.Add(new ShapePath(new List<ShapePoint> { p1, b, p2 }, false));
                    }
                    break;
                }

            // ---------- 平面 ----------
            case ShapeToolKind.Rectangle:
                paths.Add(RectPath(l, t, r, bt));
                break;
            case ShapeToolKind.Square:
                {
                    if (w < 2 || h < 2)
                        break;
                    double side = Math.Min(w, h);
                    double sx = b.X >= a.X ? 1 : -1, sy = b.Y >= a.Y ? 1 : -1;
                    double x2 = a.X + sx * side, y2 = a.Y + sy * side;
                    paths.Add(RectPath(Math.Min(a.X, x2), Math.Min(a.Y, y2), Math.Max(a.X, x2), Math.Max(a.Y, y2)));
                    break;
                }
            case ShapeToolKind.Parallelogram:
                {
                    if (w < 2 || h < 2)
                        break;
                    double skew = w * 0.22;
                    paths.Add(new ShapePath(new List<ShapePoint>
                    {
                        new(l + skew, t), new(r, t), new(r - skew, bt), new(l, bt),
                    }, true));
                    break;
                }
            case ShapeToolKind.Triangle:
                if (w < 2 || h < 2)
                    break;
                paths.Add(new ShapePath(new List<ShapePoint> { new(l, bt), new(r, bt), new(cx, t) }, true));
                break;
            case ShapeToolKind.Circle:
                {
                    double radius = Math.Min(w, h) / 2;
                    if (radius < 1)
                        break;
                    paths.Add(new ShapePath(Ellipse(cx, cy, radius, radius), true));
                    break;
                }
            case ShapeToolKind.Ellipse:
                if (w < 4 || h < 4)
                    break;
                paths.Add(new ShapePath(Ellipse(cx, cy, w / 2, h / 2), true));
                break;

            // ---------- 坐标系 ----------
            case ShapeToolKind.Axes:
            case ShapeToolKind.GridAxes:
                BuildAxes(paths, l, t, r, bt, kind == ShapeToolKind.GridAxes);
                break;

            // ---------- 圆锥曲线 ----------
            case ShapeToolKind.EllipseFocus:
            case ShapeToolKind.EllipsePlain:
                BuildEllipseConic(paths, cx, cy, w / 2, h / 2, kind == ShapeToolKind.EllipseFocus);
                break;
            case ShapeToolKind.HyperbolaAsymptote:
            case ShapeToolKind.HyperbolaPlain:
                BuildHyperbola(paths, cx, cy, w / 2, h / 2, kind == ShapeToolKind.HyperbolaAsymptote);
                break;
            case ShapeToolKind.ParabolaUp:
                BuildParabola(paths, l, t, r, bt, true);
                break;
            case ShapeToolKind.ParabolaRight:
                BuildParabola(paths, l, t, r, bt, false);
                break;

            // ---------- 三角函数 ----------
            case ShapeToolKind.Sine:
            case ShapeToolKind.Cosine:
            case ShapeToolKind.Wave:
                BuildTrig(paths, l, t, r, bt, kind);
                break;
            case ShapeToolKind.Tangent:
                BuildTangent(paths, l, t, r, bt);
                break;

            // ---------- 立体 ----------
            case ShapeToolKind.Cylinder:
            case ShapeToolKind.Cone:
            case ShapeToolKind.FrustumCone:
            case ShapeToolKind.Sphere:
                BuildRoundSolid(paths, l, t, r, bt, kind);
                break;
            case ShapeToolKind.Prism3:
            case ShapeToolKind.Prism4:
            case ShapeToolKind.Prism5:
            case ShapeToolKind.Prism6:
                BuildPrism(paths, l, t, r, bt, SidesOf(kind));
                break;
            case ShapeToolKind.Pyramid3:
            case ShapeToolKind.Pyramid4:
            case ShapeToolKind.Pyramid5:
            case ShapeToolKind.Pyramid6:
                BuildPyramid(paths, l, t, r, bt, SidesOf(kind), false);
                break;
            case ShapeToolKind.PyramidFrustum3:
            case ShapeToolKind.PyramidFrustum4:
            case ShapeToolKind.PyramidFrustum5:
            case ShapeToolKind.PyramidFrustum6:
                BuildPyramid(paths, l, t, r, bt, SidesOf(kind), true);
                break;
        }

        return paths;
    }

    /// <summary>把子路径展开成一条墨迹折线：子路径之间插一个宽度 0 的断笔采样。</summary>
    public static void Flatten(List<ShapePath> paths, InkSample prototype, List<InkSample> output)
    {
        output.Clear();
        foreach (ShapePath path in paths)
        {
            if (path.Points.Count < 2)
                continue;

            List<ShapePoint> line = Densify(path.Points, path.Closed, 2.0);
            if (line.Count < 2)
                continue;

            float ww = MathF.Max(0.3f, prototype.Width * path.WidthScale);
            if (path.Style == ShapeLineStyle.Solid)
            {
                foreach (ShapePoint p in line)
                    output.Add(prototype with { X = (float)p.X, Y = (float)p.Y, Width = ww });
            }
            else
            {
                float[] pattern = path.Style == ShapeLineStyle.Dashed
                    ? new[] { 11f, 7f }
                    : new[] { 15f, 5f, 3f, 5f };
                float arc = 0f;
                for (int i = 0; i < line.Count; i++)
                {
                    if (i > 0)
                        arc += (float)Dist(line[i - 1], line[i]);
                    bool on = InPattern(arc, pattern);
                    output.Add(prototype with { X = (float)line[i].X, Y = (float)line[i].Y, Width = on ? ww : 0f });
                }
            }

            // 断笔：两端宽度都是 0 的那一段不会被画出来，等于在这里抬笔。
            ShapePoint last = line[^1];
            output.Add(prototype with { X = (float)last.X, Y = (float)last.Y, Width = 0f });
        }
    }

    // ================= 各部分实现 =================

    private static ShapePath RectPath(double l, double t, double r, double bt) =>
        new(new List<ShapePoint> { new(l, t), new(r, t), new(r, bt), new(l, bt) }, true);

    private static List<ShapePoint> Ellipse(double cx, double cy, double rx, double ry,
        double from = 0, double to = Math.PI * 2, int segments = 96)
    {
        var pts = new List<ShapePoint>(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            double ang = from + (to - from) * i / segments;
            pts.Add(new ShapePoint(cx + rx * Math.Cos(ang), cy + ry * Math.Sin(ang)));
        }
        return pts;
    }

    private static List<ShapePoint> Polygon(double cx, double cy, int n, double rx, double ry, double rot = -Math.PI / 2)
    {
        var pts = new List<ShapePoint>(n);
        for (int i = 0; i < n; i++)
        {
            double ang = rot + Math.PI * 2 * i / n;
            pts.Add(new ShapePoint(cx + rx * Math.Cos(ang), cy + ry * Math.Sin(ang)));
        }
        return pts;
    }

    private static ShapeVector Rotate(double ux, double uy, double len, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return new ShapeVector(len * (ux * c - uy * s), len * (ux * s + uy * c));
    }

    private static int SidesOf(ShapeToolKind kind) => kind switch
    {
        ShapeToolKind.Prism3 or ShapeToolKind.Pyramid3 or ShapeToolKind.PyramidFrustum3 => 3,
        ShapeToolKind.Prism4 or ShapeToolKind.Pyramid4 or ShapeToolKind.PyramidFrustum4 => 4,
        ShapeToolKind.Prism5 or ShapeToolKind.Pyramid5 or ShapeToolKind.PyramidFrustum5 => 5,
        _ => 6,
    };

    // ---- 坐标系 ----
    private static void BuildAxes(List<ShapePath> paths, double l, double t, double r, double bt, bool grid)
    {
        double pad = Math.Min(r - l, bt - t) * 0.16;
        double ox = l + pad, oy = bt - pad;
        double xEnd = r - pad * 0.4, yTop = t + pad * 0.4;

        double span = Math.Min(xEnd - ox, oy - yTop);

        if (grid)
        {
            // 背景网格（细线，不参与拖动语义）。格数跟着尺寸走：菜单缩略图只有十几像素，
            // 再画 8×8 就是一坨灰块，所以小尺寸自动减到 3 格。
            int div = Math.Clamp((int)Math.Round(span / 30.0), 3, 8);
            for (int i = 1; i < div; i++)
            {
                double gx = ox + (xEnd - ox) * i / div;
                paths.Add(new ShapePath(new List<ShapePoint> { new(gx, oy), new(gx, yTop) }, false,
                    ShapeLineStyle.Solid, 0.4f));
                double gy = oy + (yTop - oy) * i / div;
                paths.Add(new ShapePath(new List<ShapePoint> { new(ox, gy), new(xEnd, gy) }, false,
                    ShapeLineStyle.Solid, 0.4f));
            }
        }

        // 两条轴 + 箭头
        paths.Add(new ShapePath(new List<ShapePoint> { new(ox, oy), new(xEnd, oy) }, false));
        paths.Add(new ShapePath(new List<ShapePoint> { new(ox, oy), new(ox, yTop) }, false));
        double ah = Math.Min(12, (xEnd - ox) * 0.12);
        paths.Add(new ShapePath(new List<ShapePoint>
        {
            new(xEnd - ah, oy - ah * 0.5), new(xEnd, oy), new(xEnd - ah, oy + ah * 0.5),
        }, false));
        paths.Add(new ShapePath(new List<ShapePoint>
        {
            new(ox - ah * 0.5, yTop + ah), new(ox, yTop), new(ox + ah * 0.5, yTop + ah),
        }, false));

        // 刻度（同样按尺寸减量，缩略图上只留两三根）
        int ticks = Math.Clamp((int)Math.Round(span / 45.0), 2, 6);
        double tickLen = Math.Clamp(span * 0.12, 3, 6);
        for (int i = 1; i <= ticks; i++)
        {
            double gx = ox + (xEnd - ox) * i / (ticks + 1);
            paths.Add(new ShapePath(new List<ShapePoint> { new(gx, oy), new(gx, oy - tickLen) }, false,
                ShapeLineStyle.Solid, 0.7f));
            double gy = oy + (yTop - oy) * i / (ticks + 1);
            paths.Add(new ShapePath(new List<ShapePoint> { new(ox, gy), new(ox + tickLen, gy) }, false,
                ShapeLineStyle.Solid, 0.7f));
        }
    }

    // ---- 圆锥曲线 ----
    private static void BuildEllipseConic(List<ShapePath> paths, double cx, double cy, double rx, double ry, bool focus)
    {
        if (rx < 2 || ry < 2)
            return;
        paths.Add(new ShapePath(Ellipse(cx, cy, rx, ry), true));

        // 焦距 c = √(a²-b²)：长轴方向上的两个焦点（ICCE 的带焦点椭圆只点两个点）。
        double c = Math.Sqrt(Math.Max(0, rx * rx - ry * ry));
        if (focus)
        {
            if (rx >= ry)
            {
                paths.Add(Dot(cx - c, cy));
                paths.Add(Dot(cx + c, cy));
            }
            else
            {
                paths.Add(Dot(cx, cy - c));
                paths.Add(Dot(cx, cy + c));
            }
        }
        else
        {
            paths.Add(Cross(cx, cy, 5));
            paths.Add(new ShapePath(new List<ShapePoint> { new(cx - rx, cy), new(cx + rx, cy) }, false,
                ShapeLineStyle.DashDot, 0.7f));
            paths.Add(new ShapePath(new List<ShapePoint> { new(cx, cy - ry), new(cx, cy + ry) }, false,
                ShapeLineStyle.DashDot, 0.7f));
        }
    }

    private static ShapePath Cross(double x, double y, double arm) =>
        new(new List<ShapePoint> { new(x - arm, y), new(x + arm, y) }, false, ShapeLineStyle.Solid, 0.7f);

    /// <summary>实心小点：用一圈很短的闭合折线画出来，笔尖宽度决定它的大小。</summary>
    private static ShapePath Dot(double x, double y) =>
        new(Ellipse(x, y, 2.5, 2.5), true);

    private static void BuildHyperbola(List<ShapePath> paths, double cx, double cy, double hw, double hh, bool asymptotes)
    {
        int seg = 64;
        double a = hw * 0.42, b = hh * 0.9;
        double tMax = 1.25;

        // 右支 / 左支
        for (int sign = -1; sign <= 1; sign += 2)
        {
            var pts = new List<ShapePoint>(seg + 1);
            for (int i = 0; i <= seg; i++)
            {
                double tt = -tMax + 2 * tMax * i / seg;
                pts.Add(new ShapePoint(cx + sign * a * Math.Cosh(tt), cy + b * Math.Sinh(tt)));
            }
            paths.Add(new ShapePath(pts, false));
        }

        // 轴线（虚线）
        paths.Add(new ShapePath(new List<ShapePoint> { new(cx - hw, cy), new(cx + hw, cy) }, false,
            ShapeLineStyle.Dashed, 0.6f));
        paths.Add(new ShapePath(new List<ShapePoint> { new(cx, cy - hh), new(cx, cy + hh) }, false,
            ShapeLineStyle.Dashed, 0.6f));

        if (asymptotes)
        {
            double k = b / a;
            double spanX = a * Math.Cosh(tMax);
            foreach (int sign in new[] { -1, 1 })
            {
                paths.Add(new ShapePath(new List<ShapePoint>
                {
                    new(cx - spanX, cy - sign * k * spanX),
                    new(cx + spanX, cy + sign * k * spanX),
                }, false, ShapeLineStyle.Dashed, 0.7f));
            }
        }
    }

    private static void BuildParabola(List<ShapePath> paths, double l, double t, double r, double bt, bool up)
    {
        int seg = 80;
        if (up)
        {
            double cx = (l + r) / 2, bottom = bt, half = (r - l) / 2, height = bt - t;
            var pts = new List<ShapePoint>(seg + 1);
            for (int i = 0; i <= seg; i++)
            {
                double u = -1 + 2.0 * i / seg;
                pts.Add(new ShapePoint(cx + u * half, bottom - u * u * height));
            }
            paths.Add(new ShapePath(pts, false));
            paths.Add(new ShapePath(new List<ShapePoint> { new(cx, t), new(cx, bt) }, false,
                ShapeLineStyle.Dashed, 0.7f));
            paths.Add(new ShapePath(new List<ShapePoint> { new(l, bt), new(r, bt) }, false,
                ShapeLineStyle.Dashed, 0.7f));
        }
        else
        {
            double cy = (t + bt) / 2, left = l, half = (bt - t) / 2, width = r - l;
            var pts = new List<ShapePoint>(seg + 1);
            for (int i = 0; i <= seg; i++)
            {
                double u = -1 + 2.0 * i / seg;
                pts.Add(new ShapePoint(left + u * u * width, cy + u * half));
            }
            paths.Add(new ShapePath(pts, false));
            paths.Add(new ShapePath(new List<ShapePoint> { new(l, cy), new(r, cy) }, false,
                ShapeLineStyle.Dashed, 0.7f));
            paths.Add(new ShapePath(new List<ShapePoint> { new(l, t), new(l, bt) }, false,
                ShapeLineStyle.Dashed, 0.7f));
        }
    }

    // ---- 三角函数 ----
    private static void BuildTrig(List<ShapePath> paths, double l, double t, double r, double bt, ShapeToolKind kind)
    {
        double cx0 = l + (r - l) * 0.12;     // 纵轴位置
        double midY = (t + bt) / 2;
        double amp = (bt - t) * 0.36;
        double spanX = r - cx0;
        int cycles = kind == ShapeToolKind.Wave ? 2 : 1;
        int seg = 160;

        var curve = new List<ShapePoint>(seg + 1);
        for (int i = 0; i <= seg; i++)
        {
            double ang = Math.PI * 2 * cycles * i / seg;
            double y = kind == ShapeToolKind.Cosine ? Math.Cos(ang) : Math.Sin(ang);
            curve.Add(new ShapePoint(cx0 + spanX * i / seg, midY - y * amp));
        }
        paths.Add(new ShapePath(curve, false));

        // 坐标轴 + 箭头
        paths.Add(new ShapePath(new List<ShapePoint> { new(l + (r - l) * 0.06, midY), new(r, midY) }, false,
            ShapeLineStyle.Solid, 0.8f));
        paths.Add(new ShapePath(new List<ShapePoint> { new(cx0, bt), new(cx0, t) }, false,
            ShapeLineStyle.Solid, 0.8f));
        double ah = Math.Min(10, (r - l) * 0.06);
        paths.Add(new ShapePath(new List<ShapePoint>
        {
            new(r - ah, midY - ah * 0.5), new(r, midY), new(r - ah, midY + ah * 0.5),
        }, false, ShapeLineStyle.Solid, 0.8f));
        paths.Add(new ShapePath(new List<ShapePoint>
        {
            new(cx0 - ah * 0.5, t + ah), new(cx0, t), new(cx0 + ah * 0.5, t + ah),
        }, false, ShapeLineStyle.Solid, 0.8f));

        if (kind == ShapeToolKind.Wave)
            paths.Add(new ShapePath(new List<ShapePoint> { new(cx0, midY), new(r, midY) }, false,
                ShapeLineStyle.DashDot, 0.5f));
    }

    private static void BuildTangent(List<ShapePath> paths, double l, double t, double r, double bt)
    {
        double cx0 = l + (r - l) * 0.12;
        double midY = (t + bt) / 2;
        double amp = (bt - t) * 0.3;
        double spanX = r - cx0;
        int seg = 200;

        // 一个周期内避开两条渐近线附近
        List<ShapePoint> curve = new List<ShapePoint>();
        for (int i = 0; i <= seg; i++)
        {
            double ang = -1.15 + 2.3 * i / seg * Math.PI / 2;   // (-1.15, 1.15) × π/2
            double y = Math.Tan(ang);
            if (Math.Abs(y) > 4.2)
                continue;
            curve.Add(new ShapePoint(cx0 + spanX * i / seg, midY - y * amp / 1.0));
        }
        paths.Add(new ShapePath(curve, false));

        // 两条渐近线（虚线）
        foreach (double frac in new[] { 0.5 - 0.5 * 1.0 / 1.15, 0.5 + 0.5 * 1.0 / 1.15 })
            paths.Add(new ShapePath(new List<ShapePoint>
            {
                new(cx0 + spanX * frac, t), new(cx0 + spanX * frac, bt),
            }, false, ShapeLineStyle.Dashed, 0.6f));

        // 轴
        paths.Add(new ShapePath(new List<ShapePoint> { new(l + (r - l) * 0.06, midY), new(r, midY) }, false,
            ShapeLineStyle.Solid, 0.8f));
        paths.Add(new ShapePath(new List<ShapePoint> { new(cx0, bt), new(cx0, t) }, false,
            ShapeLineStyle.Solid, 0.8f));
    }

    // ---- 立体：旋转体 ----
    private static void BuildRoundSolid(List<ShapePath> paths, double l, double t, double r, double bt, ShapeToolKind kind)
    {
        double w = r - l, h = bt - t;
        double cx = (l + r) / 2;
        double rx = w / 2;
        double ry = Math.Min(h * 0.13, rx * 0.55);
        double topY = t + ry, botY = bt - ry;

        switch (kind)
        {
            case ShapeToolKind.Cylinder:
                paths.Add(new ShapePath(Ellipse(cx, topY, rx, ry), true));
                paths.Add(new ShapePath(Ellipse(cx, botY, rx, ry, 0, Math.PI), false));
                paths.Add(new ShapePath(new List<ShapePoint> { new(l, topY), new(l, botY) }, false));
                paths.Add(new ShapePath(new List<ShapePoint> { new(r, topY), new(r, botY) }, false));
                break;
            case ShapeToolKind.Cone:
                paths.Add(new ShapePath(Ellipse(cx, botY, rx, ry, 0, Math.PI), false));
                paths.Add(new ShapePath(Ellipse(cx, botY, rx, ry, Math.PI, Math.PI * 2), false, ShapeLineStyle.Dashed, 0.7f));
                paths.Add(new ShapePath(new List<ShapePoint> { new(l, botY), new(cx, t) }, false));
                paths.Add(new ShapePath(new List<ShapePoint> { new(r, botY), new(cx, t) }, false));
                break;
            case ShapeToolKind.FrustumCone:
                {
                    double topRx = rx * 0.58;
                    paths.Add(new ShapePath(Ellipse(cx, topY, topRx, ry * 0.58), true));
                    paths.Add(new ShapePath(Ellipse(cx, botY, rx, ry, 0, Math.PI), false));
                    paths.Add(new ShapePath(new List<ShapePoint> { new(cx - topRx, topY), new(l, botY) }, false));
                    paths.Add(new ShapePath(new List<ShapePoint> { new(cx + topRx, topY), new(r, botY) }, false));
                    break;
                }
            case ShapeToolKind.Sphere:
                {
                    double radius = Math.Min(w, h) / 2;
                    paths.Add(new ShapePath(Ellipse(cx, (t + bt) / 2, radius, radius), true));
                    // 赤道：前半实线、后半虚线
                    paths.Add(new ShapePath(Ellipse(cx, (t + bt) / 2, radius, radius * 0.34, 0, Math.PI), false));
                    paths.Add(new ShapePath(Ellipse(cx, (t + bt) / 2, radius, radius * 0.34, Math.PI, Math.PI * 2),
                        false, ShapeLineStyle.Dashed, 0.7f));
                    break;
                }
        }
    }

    // ---- 立体：棱柱 / 棱锥 / 棱台（等轴测：底面压扁成椭圆内接多边形）----
    private static void BuildPrism(List<ShapePath> paths, double l, double t, double r, double bt, int n)
    {
        double cx = (l + r) / 2;
        double hw = (r - l) / 2;
        double hh = (bt - t) / 2;
        double ry = hw * 0.38;
        double topY = t + ry, botY = bt - ry;
        if (botY < topY)
            return;

        List<ShapePoint> top = Polygon(cx, topY, n, hw, ry);
        List<ShapePoint> bot = Polygon(cx, botY, n, hw, ry);

        paths.Add(new ShapePath(top, true));
        AddLayeredRing(paths, bot);
        // 竖棱：靠前（sin>0）的实线，背面虚线
        for (int i = 0; i < n; i++)
        {
            bool front = Math.Sin(-Math.PI / 2 + Math.PI * 2 * i / n) > 0;
            paths.Add(new ShapePath(new List<ShapePoint> { top[i], bot[i] }, false,
                front ? ShapeLineStyle.Solid : ShapeLineStyle.Dashed, front ? 1f : 0.7f));
        }
    }

    private static void BuildPyramid(List<ShapePath> paths, double l, double t, double r, double bt, int n, bool frustum)
    {
        double cx = (l + r) / 2;
        double hw = (r - l) / 2;
        double ry = hw * 0.38;
        double botY = bt;
        if (frustum)
        {
            double topY = t + ry * 0.5;
            List<ShapePoint> top = Polygon(cx, topY, n, hw * 0.55, ry * 0.55);
            List<ShapePoint> bot = Polygon(cx, botY, n, hw, ry);
            paths.Add(new ShapePath(top, true));
            AddLayeredRing(paths, bot);
            for (int i = 0; i < n; i++)
            {
                bool front = Math.Sin(-Math.PI / 2 + Math.PI * 2 * i / n) > 0;
                paths.Add(new ShapePath(new List<ShapePoint> { top[i], bot[i] }, false,
                    front ? ShapeLineStyle.Solid : ShapeLineStyle.Dashed, front ? 1f : 0.7f));
            }
        }
        else
        {
            List<ShapePoint> bot = Polygon(cx, botY, n, hw, ry);
            AddLayeredRing(paths, bot);
            ShapePoint apex = new(cx, t);
            for (int i = 0; i < n; i++)
            {
                bool front = Math.Sin(-Math.PI / 2 + Math.PI * 2 * i / n) > 0;
                paths.Add(new ShapePath(new List<ShapePoint> { apex, bot[i] }, false,
                    front ? ShapeLineStyle.Solid : ShapeLineStyle.Dashed, front ? 1f : 0.7f));
            }
        }
    }

    /// <summary>底面的可见/隐藏边：靠前的边实线，靠后的边虚线。</summary>
    private static void AddLayeredRing(List<ShapePath> paths, List<ShapePoint> ring)
    {
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            ShapePoint p0 = ring[i], p1 = ring[(i + 1) % n];
            double midAng = -Math.PI / 2 + Math.PI * 2 * (i + 0.5) / n;
            bool front = Math.Sin(midAng) > 0;
            paths.Add(new ShapePath(new List<ShapePoint> { p0, p1 }, false,
                front ? ShapeLineStyle.Solid : ShapeLineStyle.Dashed, front ? 1f : 0.7f));
        }
    }

    // ================= 折线工具 =================

    private static List<ShapePoint> Densify(List<ShapePoint> pts, bool closed, double step)
    {
        var outPts = new List<ShapePoint>(pts.Count * 2);
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            outPts.Add(pts[i]);
            ShapePoint next = i + 1 < n ? pts[i + 1] : (closed ? pts[0] : pts[i]);
            if (i + 1 >= n && !closed)
                break;
            double d = Dist(pts[i], next);
            int k = Math.Max(1, (int)Math.Ceiling(d / step));
            for (int j = 1; j < k; j++)
            {
                double u = (double)j / k;
                outPts.Add(new ShapePoint(pts[i].X + (next.X - pts[i].X) * u, pts[i].Y + (next.Y - pts[i].Y) * u));
            }
        }
        if (closed && outPts.Count > 0)
            outPts.Add(pts[0]);
        return outPts;
    }

    private static bool InPattern(float arc, float[] pattern)
    {
        float period = 0f;
        foreach (float v in pattern)
            period += v;
        if (period <= 0f)
            return true;
        float pos = arc % period;
        float acc = 0f;
        for (int i = 0; i < pattern.Length; i++)
        {
            acc += pattern[i];
            if (pos < acc)
                return i % 2 == 0;
        }
        return false;
    }

    private static double Dist(ShapePoint a, ShapePoint b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
