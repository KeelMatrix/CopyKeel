using System.Windows;
using System.Windows.Media;

namespace CopyKeel.App;

// A retained drawing with no layout children. Opening the visual replaces only
// its drawing commands, without invalidating the grid or measuring any rows.
internal sealed class AmbientSurface : FrameworkElement
{
    private readonly DrawingVisual drawing = new();
    private readonly Point[] points = new Point[AmbientPattern.Samples + 1];
    private readonly IList<Point>[] whole;
    private readonly IList<Point>[] quarters;
    private readonly Pen[] pens = new Pen[AmbientPattern.Strands];
    private (int Palette, double Step, bool Dark)? cached;

    public AmbientSurface()
    {
        IsHitTestVisible = false;
        AddVisualChild(drawing);
        whole = SplitPath(1);
        quarters = SplitPath(4);
    }

    private IList<Point>[] SplitPath(int count)
    {
        var length = AmbientPattern.Samples / count;
        var parts = new IList<Point>[count];
        for (var i = 0; i < count; i++)
            parts[i] = new ArraySegment<Point>(points, 1 + i * length, length);
        return parts;
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? drawing : throw new ArgumentOutOfRangeException(nameof(index));

    internal void Clear() => drawing.RenderOpen().Close();

    internal void Draw(AmbientPattern pattern, double seconds, bool dark)
    {
        var frame = pattern.At(seconds, Width, Height);
        var closed = pattern.Design != AmbientDesign.Tide;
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
        var parts = pattern.Design == AmbientDesign.Weave ? quarters : whole;
        using var context = drawing.RenderOpen();
        for (var i = 0; i < pens.Length; i++)
        {
            pattern.Trace(frame, i, points);
            if (closed)
                points[^1] = points[0];
            // Each pair of samples defines a quadratic arc. Fit the control
            // point so that the arc passes exactly through the middle sample.
            for (var j = 1; j < points.Length; j += 2)
                points[j] = new Point(2 * points[j].X - (points[j - 1].X + points[j + 1].X) / 2,
                    2 * points[j].Y - (points[j - 1].Y + points[j + 1].Y) / 2);
            var start = points[0];
            foreach (var part in parts)
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    path.BeginFigure(start, false, closed && parts.Length == 1);
                    path.PolyQuadraticBezierTo(part, true, true);
                }
                geometry.Freeze();
                context.DrawGeometry(null, pens[i], geometry);
                start = part[^1];
            }
        }
    }
}
