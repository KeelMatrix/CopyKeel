using System.Windows;
using System.Windows.Media;

namespace CopyKeel.App;

// Keep the point buffers and pens. Submit a fresh drawing to the compositor
// for each distinct frame, even while all stroke colors stay the same.
internal sealed class AmbientSurface : FrameworkElement
{
    private readonly DrawingVisual drawing = new();
    private readonly Point[] points = new Point[AmbientPattern.Samples + 1];
    private readonly IList<Point>[] whole;
    private readonly IList<Point>[] ribbon;
    private readonly IList<Point>[] quarters;
    private (AmbientPattern Pattern, double Time, double Width, double Height, bool Dark)? last;
    private readonly Pen[] pens = new Pen[AmbientPattern.Strands];
    private (int Palette, double Step, bool Dark)? cached;

    public AmbientSurface()
    {
        IsHitTestVisible = false;
        AddVisualChild(drawing);
        whole = SplitPath(1, AmbientPattern.Samples);
        ribbon = SplitPath(1, AmbientPattern.Samples / 2);
        quarters = SplitPath(4, AmbientPattern.Samples / 2);
    }

    private IList<Point>[] SplitPath(int count, int samples)
    {
        var length = samples / count;
        var parts = new IList<Point>[count];
        for (var i = 0; i < count; i++)
            parts[i] = new ArraySegment<Point>(points, 1 + i * length, length);
        return parts;
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? drawing : throw new ArgumentOutOfRangeException(nameof(index));

    internal void Clear()
    {
        if (last is null)
            return;
        drawing.RenderOpen().Close();
        last = null;
    }

    internal bool Draw(AmbientPattern pattern, double seconds, bool dark)
    {
        // Layout and theme notifications can refer to an already drawn frame.
        var key = (pattern, seconds, Width, Height, dark);
        if (last == key)
            return false;
        var frame = pattern.At(seconds, Width, Height);
        var closed = pattern.Design != AmbientDesign.Tide;
        var cubic = pattern.Design != AmbientDesign.Bloom;
        // Crossfades take nearly a minute. Half-second steps keep channel
        // changes tiny and let us reuse the frozen strokes between steps.
        var step = Math.Floor(seconds * 2) * 0.5;
        if (cached != (pattern.Palette, step, dark))
        {
            for (var i = 0; i < pens.Length; i++)
            {
                var color = AmbientColors.At(pattern.Palette, step, (double)i / (pens.Length - 1), dark);
                if (pens[i]?.Brush is SolidColorBrush previous && previous.Color == color)
                    continue;
                var pen = new Pen(new SolidColorBrush(color), 1.08) { LineJoin = PenLineJoin.Round };
                pen.Freeze();
                pens[i] = pen;
            }
            cached = (pattern.Palette, step, dark);
        }

        // Weave crosses itself many times. WPF rasterizes four adjoining
        // arcs much faster than one large intersecting stroke. Each end
        // point is also the exact start of the next arc, including the seam.
        var parts = pattern.Design switch
        {
            AmbientDesign.Weave => quarters,
            AmbientDesign.Tide => ribbon,
            _ => whole
        };
        using var context = drawing.RenderOpen();
        for (var i = 0; i < pens.Length; i++)
        {
            pattern.Trace(frame, i, points, alternateSamples: cubic);
            if (closed)
                points[^1] = points[0];
            if (!cubic)
            {
                // Keep the full sampling density for Bloom's tighter petal folds.
                for (var j = 1; j < points.Length; j += 2)
                    points[j] = new Point(2 * points[j].X - (points[j - 1].X + points[j + 1].X) / 2,
                        2 * points[j].Y - (points[j - 1].Y + points[j + 1].Y) / 2);
            }
            else
                FitCubics(points);
            var start = points[0];
            foreach (var part in parts)
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    path.BeginFigure(start, false, closed && parts.Length == 1);
                    if (cubic)
                        path.PolyBezierTo(part, true, true);
                    else
                        path.PolyQuadraticBezierTo(part, true, true);
                }
                geometry.Freeze();
                context.DrawGeometry(null, pens[i], geometry);
                start = part[^1];
            }
        }
        last = key;
        return true;
    }

    // The two lower-frequency patterns need only every other sample.
    // Interpolate at 1/3 and 2/3 of each cubic, packing into the same buffer.
    internal static void FitCubics(Point[] points)
    {
        for (int i = 0, j = 1; i < AmbientPattern.Samples; i += 6, j += 3)
        {
            var a = points[i];
            var b = points[i + 2];
            var c = points[i + 4];
            var d = points[i + 6];
            points[j] = new((-5 * a.X + 18 * b.X - 9 * c.X + 2 * d.X) / 6,
                (-5 * a.Y + 18 * b.Y - 9 * c.Y + 2 * d.Y) / 6);
            points[j + 1] = new((2 * a.X - 9 * b.X + 18 * c.X - 5 * d.X) / 6,
                (2 * a.Y - 9 * b.Y + 18 * c.Y - 5 * d.Y) / 6);
            points[j + 2] = d;
        }
    }
}
