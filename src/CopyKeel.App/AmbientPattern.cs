using System.Windows;

namespace CopyKeel.App;

internal enum AmbientDesign { Weave, Tide, Bloom }

// All random choices are made once. Only temporal phases drift: integral spatial
// harmonics keep the two sculptures closed at the seam for every frame.
internal sealed class AmbientPattern
{
    internal const int Strands = 28;
    internal const int Samples = 120;
    private static readonly Sample[] angles = MakeAngles();

    private readonly record struct Wave(double Sin, double Cos)
    {
        public static Wave At(double angle)
        {
            var (sin, cos) = Math.SinCos(angle);
            return new(sin, cos);
        }

        public double Shift(Wave phase) => Sin * phase.Cos + Cos * phase.Sin;
    }

    private readonly record struct Sample(Wave One, Wave Two, Wave Three, Wave Five);
    private static Sample[] MakeAngles()
    {
        var table = new Sample[Samples + 1];
        for (var i = 0; i <= Samples; i++)
        {
            var a = i * (Math.Tau / Samples);
            table[i] = new(Wave.At(a), Wave.At(2 * a), Wave.At(3 * a), Wave.At(5 * a));
        }
        return table;
    }

    private readonly double a0, b0, c0, speedA, speedB, speedC, spread, skew, drift;
    internal AmbientDesign Design { get; }
    internal int Palette { get; }

    internal AmbientPattern(AmbientDesign design, int seed, int? palette = null)
    {
        Design = design;
        var random = new Random(seed);
        double Offset(double range) => (random.NextDouble() * 2 - 1) * range;
        var direction = random.Next(2) == 0 ? -1 : 1;
        a0 = Offset(0.75);
        b0 = 0.7 + Offset(0.7);
        c0 = 1.2 + Offset(1.1);
        speedA = direction * (0.19 + Offset(0.016));
        speedB = direction * (-0.123 + Offset(0.014));
        speedC = direction * (0.079 + Offset(0.009));
        spread = 1 + Offset(0.13);
        skew = Offset(0.025);
        drift = random.NextDouble() * Math.Tau;
        Palette = palette ?? random.Next(AmbientColors.Count);
    }

    internal readonly record struct Frame(double A, double B, double C, double Spread, double Variation,
        double CenterX, double CenterY, double Width, double Height);

    internal Frame At(double t, double width, double height)
    {
        var w = width;
        var h = height;
        if (Design == AmbientDesign.Bloom)
            w = h = Math.Min(width, height);
        else if (Design == AmbientDesign.Weave)
        {
            w = Math.Min(width, height * 1.6);
            h = Math.Min(height, width / 1.12);
        }

        return new(a0 + speedA * t, b0 + speedB * t, c0 + speedC * t,
            spread + 0.11 * Math.Sin(drift + 0.038 * t), skew + 0.028 * Math.Sin(drift - 0.053 * t),
            width / 2, height / 2, w, h);
    }

    // One reusable point buffer for the entire visual. The caller closes the
    // last segment of a sculpture, whereas the ribbon reaches both endpoints.
    internal void Trace(in Frame f, int strand, Point[] points, bool alternateSamples = false)
    {
        var stride = alternateSamples ? 2 : 1;
        var u = 2d * strand / (Strands - 1) - 1;
        var v = u * f.Spread;
        var k = f.Variation;
        var cx = f.CenterX;
        var cy = f.CenterY;
        switch (Design)
        {
            case AmbientDesign.Weave:
                var x2 = Wave.At(f.A + 0.36 * v);
                var x3 = Wave.At(f.B - 0.60 * v);
                var y3 = Wave.At(-f.B - 0.37 * v);
                var y2 = Wave.At(f.C + 0.50 * v);
                for (var i = 0; i < Samples; i += stride)
                {
                    ref readonly var a = ref angles[i];
                    var x = (0.71 + k) * a.Two.Shift(x2) + (0.20 - k) * a.Three.Shift(x3);
                    var y = (0.69 - k) * a.Three.Shift(y3) + (0.22 + k) * a.Two.Shift(y2);
                    points[i] = new(cx + 0.48 * f.Width * x, cy + 0.49 * f.Height * y);
                }
                break;
            case AmbientDesign.Tide:
                var first = Wave.At(f.A + 0.88 * v);
                var second = Wave.At(f.B - 0.65 * v);
                var third = Wave.At(f.C + 0.45 * v + Math.PI / 2);
                for (var i = 0; i <= Samples; i += stride)
                {
                    ref readonly var a = ref angles[i];
                    var y = (0.19 + k * 0.5) * a.One.Shift(first) +
                        (0.108 - k * 0.5) * a.Two.Shift(second) + 0.052 * a.Three.Shift(third) + 0.064 * u;
                    points[i] = new(f.Width * (0.025 + 0.95 * i / Samples), cy + f.Height * y);
                }
                break;
            case AmbientDesign.Bloom:
                // Deepen the folds gradually so the petals fan out and weave
                // through the interior instead of leaving a large empty ring.
                var depth = 0.283 + 0.028 * Math.Sin(f.C);
                var petals = Wave.At(f.A + 2.08 * v + Math.PI / 2);
                var folds = Wave.At(f.B - 0.80 * v);
                for (var i = 0; i < Samples; i++)
                {
                    ref readonly var a = ref angles[i];
                    var r = 0.86 - depth + (depth + k * 0.34) * a.Five.Shift(petals) +
                        (0.080 - k * 0.34) * a.Three.Shift(folds) + 0.055 * u;
                    var radius = 0.47 * f.Width * r;
                    points[i] = new(cx + radius * a.One.Cos, cy + radius * a.One.Sin);
                }
                break;
        }
    }
}
