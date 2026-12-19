using System.Windows;
using System.Windows.Media;

namespace CopyKeel.App;

// A retained drawing with no layout children. Opening the visual replaces only
// its drawing commands, without invalidating the grid or measuring any rows.
internal sealed class AmbientSurface : FrameworkElement
{
    private readonly DrawingVisual drawing = new();
    private readonly Point[] points = new Point[AmbientPattern.Samples + 1];
    private readonly IList<Point> closedTail;
    private readonly IList<Point> openTail;
    private readonly Pen[] pens = new Pen[AmbientPattern.Strands];
    private (int Palette, double Step, bool Dark)? cached;

    public AmbientSurface()
    {
        IsHitTestVisible = false;
        AddVisualChild(drawing);
        closedTail = new ArraySegment<Point>(points, 1, AmbientPattern.Samples - 1);
        openTail = new ArraySegment<Point>(points, 1, AmbientPattern.Samples);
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

        using var context = drawing.RenderOpen();
        for (var i = 0; i < pens.Length; i++)
        {
            pattern.Trace(frame, i, points);
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(points[0], false, closed);
                path.PolyLineTo(closed ? closedTail : openTail, true, true);
            }
            geometry.Freeze();
            context.DrawGeometry(null, pens[i], geometry);
        }
    }
}
