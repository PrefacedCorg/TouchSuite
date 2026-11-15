using System;
using System.Collections.Generic;
using System.Linq;

namespace TouchSuite.Ink;

/// <summary>可识别的几何形状。</summary>
internal enum InkShapeKind
{
    None,
    Line,
    Rectangle,
    Square,
    TriangleEquilateral,
    TriangleIsosceles,
    TriangleRight,
    TriangleScalene,
    Circle,
    Ellipse,
}

internal readonly record struct InkShapeResult(InkShapeKind Kind, ShapePoint[] Vertices, bool Closed)
{
    public static readonly InkShapeResult None = new(InkShapeKind.None, Array.Empty<ShapePoint>(), false);
    public bool Recognized => Kind != InkShapeKind.None;
}

/// <summary>
/// 把自由笔迹识别成直线/矩形/正方形/各类三角形/圆/椭圆。
/// 只做保守识别：识别不出就返回 None，保持原来的自由笔迹。
/// </summary>
internal static class ShapeRecognizer
{
    private const double MinSizePx = 18.0;
    private const double MinSegmentPx = 10.0;

    public static InkShapeResult Recognize(IReadOnlyList<ShapePoint> raw, bool forceLine)
    {
        if (raw.Count < 2)
            return InkShapeResult.None;

        var pts = new List<ShapePoint>(raw.Count);
        foreach (ShapePoint p in raw)
            if (pts.Count == 0 || Distance(pts[^1], p) >= 1.0)
                pts.Add(p);
        if (pts.Count < 2)
            return InkShapeResult.None;

        ShapeRect bounds = BoundsOf(pts);
        double diag = Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height);
        if (diag < MinSizePx)
            return InkShapeResult.None;

        ShapePoint start = pts[0], end = pts[^1];
        if (forceLine)
            return Line(start, end);

        double path = PathLength(pts);
        double chord = Distance(start, end);
        bool closed = chord <= Math.Max(MinSegmentPx, diag * 0.20);

        // 很直：直线。
        if (!closed && chord > MinSegmentPx && path / chord < 1.08)
            return Line(start, end);

        // 抽稀成折线顶点。
        double eps = Math.Clamp(diag * 0.025, 2.5, 14.0);
        var corners = Rdp(pts, eps);
        if (corners.Count > 1 && Distance(corners[0], corners[^1]) < 2.0)
            corners.RemoveAt(corners.Count - 1);

        // 手画的闭合图形终点常差几像素，RDP 会在起点附近多留一个拐点；
        // 把离起点很近的末尾拐点并回起点，避免矩形/三角形多一个顶点。
        if (closed)
        {
            double merge = Math.Max(6.0, diag * 0.08);
            while (corners.Count > 3 && Distance(corners[^1], corners[0]) < merge)
                corners.RemoveAt(corners.Count - 1);
            if (corners.Count == 4 && Distance(corners[^1], corners[0]) < merge)
                corners.RemoveAt(corners.Count - 1);
        }

        if (closed)
        {
            var poly = corners.ToList();
            if (poly.Count == 3)
                return Triangle(poly);
            if (poly.Count == 4)
                return Quadrilateral(poly);
            if (poly.Count >= 5 && LooksLikeEllipse(pts, out bool circle, out ShapePoint c, out double rx, out double ry))
                return Ellipse(circle, c, rx, ry);
            if (poly.Count <= 2 && LooksLikeEllipse(pts, out circle, out c, out rx, out ry))
                return Ellipse(circle, c, rx, ry);
        }

        // 非闭合但有三/四个强拐点：仍按多边形处理（用户可能没连上最后一点）。
        if (corners.Count == 3 && PatternFit(pts, corners) > 0.72)
            return Triangle(corners);
        if (corners.Count == 4 && PatternFit(pts, corners) > 0.72)
            return Quadrilateral(corners);

        return InkShapeResult.None;
    }

    private static InkShapeResult Line(ShapePoint a, ShapePoint b) =>
        new(InkShapeKind.Line, new[] { a, b }, false);

    private static InkShapeResult Triangle(List<ShapePoint> p)
    {
        double a = Distance(p[1], p[2]);
        double b = Distance(p[0], p[2]);
        double c = Distance(p[0], p[1]);
        double max = Math.Max(a, Math.Max(b, c));
        double min = Math.Min(a, Math.Min(b, c));
        if (max < MinSegmentPx)
            return InkShapeResult.None;

        double[] sides = { a, b, c };
        Array.Sort(sides);
        double small = sides[0], mid = sides[1], large = sides[2];
        if (small <= 0)
            return InkShapeResult.None;

        bool right = Math.Abs(small * small + mid * mid - large * large) <= large * large * 0.10;
        double ratio = large / small;
        InkShapeKind kind =
            ratio < 1.18 ? InkShapeKind.TriangleEquilateral :
            right ? InkShapeKind.TriangleRight :
            (Math.Abs(small - mid) / mid < 0.14 || Math.Abs(mid - large) / large < 0.14)
                ? InkShapeKind.TriangleIsosceles
                : InkShapeKind.TriangleScalene;
        return new InkShapeResult(kind, p.ToArray(), true);
    }

    private static InkShapeResult Quadrilateral(List<ShapePoint> p)
    {
        // 顶点按路径顺序；要求凸且接近直角，否则不硬套矩形。
        double[] angles = new double[4];
        double[] lens = new double[4];
        for (int i = 0; i < 4; i++)
        {
            ShapePoint prev = p[(i + 3) % 4], cur = p[i], next = p[(i + 1) % 4];
            lens[i] = Distance(cur, next);
            if (lens[i] < MinSegmentPx)
                return InkShapeResult.None;
            double ax = prev.X - cur.X, ay = prev.Y - cur.Y;
            double bx = next.X - cur.X, by = next.Y - cur.Y;
            double na = Math.Sqrt(ax * ax + ay * ay), nb = Math.Sqrt(bx * bx + by * by);
            if (na < 1e-6 || nb < 1e-6)
                return InkShapeResult.None;
            angles[i] = Math.Abs((ax * bx + ay * by) / (na * nb)); // 0 = 90°
        }
        if (angles.Any(c => c > 0.28))
            return InkShapeResult.None;

        double min = lens.Min(), max = lens.Max();
        InkShapeKind kind = max / min < 1.18 ? InkShapeKind.Square : InkShapeKind.Rectangle;
        return new InkShapeResult(kind, p.ToArray(), true);
    }

    private static InkShapeResult Ellipse(bool circle, ShapePoint center, double rx, double ry)
    {
        if (rx < MinSegmentPx * 0.5 || ry < MinSegmentPx * 0.5)
            return InkShapeResult.None;
        const int steps = 72;
        var pts = new ShapePoint[steps];
        for (int i = 0; i < steps; i++)
        {
            double t = Math.PI * 2 * i / steps;
            pts[i] = new ShapePoint(center.X + rx * Math.Cos(t), center.Y + ry * Math.Sin(t));
        }
        return new InkShapeResult(circle ? InkShapeKind.Circle : InkShapeKind.Ellipse, pts, true);
    }

    private static bool LooksLikeEllipse(List<ShapePoint> pts, out bool circle, out ShapePoint center, out double rx, out double ry)
    {
        ShapeRect b = BoundsOf(pts);
        center = new ShapePoint(b.Left + b.Width / 2, b.Top + b.Height / 2);
        rx = Math.Max(1, b.Width / 2);
        ry = Math.Max(1, b.Height / 2);
        circle = rx / ry is > 0.85 and < 1.18;
        double err = 0;
        int n = 0;
        foreach (ShapePoint p in pts)
        {
            double nx = (p.X - center.X) / rx;
            double ny = (p.Y - center.Y) / ry;
            err += Math.Abs(nx * nx + ny * ny - 1.0);
            n++;
        }
        return n > 6 && err / n < 0.32;
    }

    /// <summary>折线顶点与原始点的贴合度：越接近 1 越像这个多边形。</summary>
    private static double PatternFit(List<ShapePoint> raw, List<ShapePoint> poly)
    {
        double sum = 0;
        foreach (ShapePoint p in raw)
        {
            double best = double.MaxValue;
            for (int i = 0; i < poly.Count; i++)
            {
                ShapePoint a = poly[i], b = poly[(i + 1) % poly.Count];
                best = Math.Min(best, DistanceToSegment(p, a, b));
            }
            sum += best;
        }
        double avg = sum / raw.Count;
        ShapeRect rawBounds = BoundsOf(raw);
        double diag = Math.Max(1, Math.Sqrt(rawBounds.Width * rawBounds.Width + rawBounds.Height * rawBounds.Height));
        return 1.0 - Math.Clamp(avg / (diag * 0.08), 0, 1);
    }

    private static List<ShapePoint> Rdp(IReadOnlyList<ShapePoint> pts, double eps)
    {
        bool[] keep = new bool[pts.Count];
        keep[0] = keep[pts.Count - 1] = true;
        RdpRec(pts, 0, pts.Count - 1, eps, keep);
        var result = new List<ShapePoint>();
        for (int i = 0; i < pts.Count; i++)
            if (keep[i]) result.Add(pts[i]);
        return result;
    }

    private static void RdpRec(IReadOnlyList<ShapePoint> pts, int first, int last, double eps, bool[] keep)
    {
        double max = 0;
        int index = -1;
        for (int i = first + 1; i < last; i++)
        {
            double d = DistanceToSegment(pts[i], pts[first], pts[last]);
            if (d > max) { max = d; index = i; }
        }
        if (index >= 0 && max > eps)
        {
            keep[index] = true;
            RdpRec(pts, first, index, eps, keep);
            RdpRec(pts, index, last, eps, keep);
        }
    }

    private static double DistanceToSegment(ShapePoint p, ShapePoint a, ShapePoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Distance(p, a);
        double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
        t = Math.Clamp(t, 0, 1);
        return Distance(p, new ShapePoint(a.X + t * dx, a.Y + t * dy));
    }

    private static double Distance(ShapePoint a, ShapePoint b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double PathLength(IReadOnlyList<ShapePoint> pts)
    {
        double sum = 0;
        for (int i = 1; i < pts.Count; i++) sum += Distance(pts[i - 1], pts[i]);
        return sum;
    }

    private static ShapeRect BoundsOf(IReadOnlyList<ShapePoint> pts)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (ShapePoint p in pts)
        {
            l = Math.Min(l, p.X); t = Math.Min(t, p.Y);
            r = Math.Max(r, p.X); b = Math.Max(b, p.Y);
        }
        return new ShapeRect(l, t, Math.Max(0, r - l), Math.Max(0, b - t));
    }
}
