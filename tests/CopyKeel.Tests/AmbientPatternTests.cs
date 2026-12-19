using System.Windows;
using CopyKeel.App;

namespace CopyKeel.Tests;

public sealed class AmbientPatternTests
{
    [Theory]
    [InlineData(nameof(AmbientDesign.Weave))]
    [InlineData(nameof(AmbientDesign.Tide))]
    [InlineData(nameof(AmbientDesign.Bloom))]
    public void Geometry_is_deterministic_and_bounded(string name)
    {
        var design = Enum.Parse<AmbientDesign>(name);
        var first = new Point[AmbientPattern.Samples + 1];
        var second = new Point[first.Length];
        foreach (var (width, height) in new[] { (900, 480), (260, 810), (1730, 160) })
        for (var seed = 0; seed < 48; seed++)
        {
            var pattern = new AmbientPattern(design, seed);
            var repeat = new AmbientPattern(design, seed);
            foreach (var t in new[] { 0d, 9, 26, 60, 543.5, 86400, 1_000_000 })
            {
                var frame = pattern.At(t, width, height);
                var again = repeat.At(t, width, height);
                if (design == AmbientDesign.Bloom)
                    Assert.Equal(frame.Width, frame.Height);
                for (var strand = 0; strand < AmbientPattern.Strands; strand++)
                {
                    pattern.Trace(frame, strand, first);
                    repeat.Trace(again, strand, second);
                    var count = design == AmbientDesign.Tide ? first.Length : AmbientPattern.Samples;
                    Assert.True(first.AsSpan(0, count).SequenceEqual(second.AsSpan(0, count)));
                    for (var i = 0; i < count; i++)
                    {
                        var pt = first[i];
                        if (!(pt.X >= 0 && pt.X <= width && pt.Y >= 0 && pt.Y <= height))
                            Assert.Fail($"Seed {seed} at {t}s put point {pt} outside {width} x {height}.");
                    }
                    if (design == AmbientDesign.Tide)
                        Assert.True(first[^1].X - first[0].X > width * 0.9);
                    else
                        Assert.True((first[0] - first[count - 1]).Length < Math.Max(width, height) * 0.06);
                }
            }
        }
    }

    [Fact]
    public void Cubics_preserve_the_dense_curve_at_interpolated_samples()
    {
        var dense = new Point[AmbientPattern.Samples + 1];
        var packed = new Point[dense.Length];
        foreach (var design in new[] { AmbientDesign.Weave, AmbientDesign.Tide })
        for (var seed = 0; seed < 12; seed++)
        foreach (var time in new[] { 0, 9, 26, 60, 314 })
        {
            var pattern = new AmbientPattern(design, seed);
            var frame = pattern.At(time, 900, 500);
            for (var strand = 0; strand < AmbientPattern.Strands; strand++)
            {
                pattern.Trace(frame, strand, dense);
                pattern.Trace(frame, strand, packed, alternateSamples: true);
                if (design == AmbientDesign.Weave)
                {
                    dense[^1] = dense[0];
                    packed[^1] = packed[0];
                }
                AmbientSurface.FitCubics(packed);
                for (var i = 0; i < AmbientPattern.Samples; i++)
                {
                    int j = i / 6 * 3;
                    var t = i % 6 / 6d;
                    var s = 1 - t;
                    var p = s * s * s * (Vector)packed[j] + 3 * s * s * t * (Vector)packed[j + 1] +
                        3 * s * t * t * (Vector)packed[j + 2] + t * t * t * (Vector)packed[j + 3];
                    Assert.True((p - (Vector)dense[i]).Length < (i % 2 == 0 ? 1e-8 : 0.12));
                }
                Assert.Equal(dense[^1], packed[AmbientPattern.Samples / 2]);
            }
        }
    }

    [Fact]
    public void Colors_stay_translucent_and_crossfade_smoothly_across_palette_boundaries()
    {
        foreach (var dark in new[] { false, true })
        for (var palette = 0; palette < AmbientColors.Count; palette++)
        for (var i = 0; i < AmbientPattern.Strands; i++)
        {
            var u = i / (AmbientPattern.Strands - 1d);
            var previous = AmbientColors.At(palette, 0, u, dark);
            Assert.InRange((int)previous.A, 1, 254);
            Assert.NotEqual(previous, AmbientColors.At(palette, 0, u, !dark));
            for (var t = 0.5; t <= 54; t += 0.5)
            {
                var next = AmbientColors.At(palette, t, u, dark);
                Assert.True(Math.Abs(next.R - previous.R) <= 4 &&
                            Math.Abs(next.G - previous.G) <= 4 &&
                            Math.Abs(next.B - previous.B) <= 4);
                previous = next;
            }
        }
    }

    [Theory]
    [InlineData(2, 1.0, 3.0)]
    [InlineData(2, 2.2, 0.4)]
    [InlineData(0, 1.0, 3.0)]
    public void Cadence_backs_off_only_under_sustained_pressure_and_recovers(int tier, double delay, double cost)
    {
        var cadence = new AmbientCadence(tier);
        var initial = cadence.Interval;
        Assert.True(initial.TotalSeconds >= 1d / 24);
        if (tier == 0)
            Assert.True(initial > new AmbientCadence(2).Interval);
        cadence.Observe(initial * delay, cost);
        Assert.Equal(initial, cadence.Interval);
        for (var i = 0; i < 24; i++)
            cadence.Observe(cadence.Interval * delay, cost);
        Assert.True(cadence.Interval > initial);
        for (var i = 0; i < 300; i++)
            cadence.Observe(cadence.Interval, 0.25);
        Assert.Equal(initial, cadence.Interval);
    }

    [Fact]
    public void Operation_cadence_respects_existing_pressure_and_software_rendering()
    {
        var cadence = new AmbientCadence(2);
        var idle = cadence.Interval;
        cadence.DuringOperation = true;
        var busy = cadence.Interval;
        Assert.True(busy > idle);
        for (var i = 0; i < 100; i++)
            cadence.Observe(busy, 0.3);
        Assert.Equal(busy, cadence.Interval);
        cadence.DuringOperation = false;
        Assert.Equal(idle, cadence.Interval);

        cadence.DuringOperation = true;
        for (var i = 0; i < 4; i++)
            cadence.Observe(busy * 2, 0.3);
        Assert.True(cadence.Interval > busy);
        cadence.DuringOperation = false;
        Assert.True(cadence.Interval > busy);
        for (var i = 0; i < 200; i++)
            cadence.Observe(cadence.Interval, 0.3);
        Assert.Equal(idle, cadence.Interval);

        var software = new AmbientCadence(0);
        var slower = software.Interval;
        software.DuringOperation = true;
        Assert.Equal(slower, software.Interval);
    }

    [Fact]
    public void Designs_vary_with_seed_and_time_without_jumping_between_frames()
    {
        foreach (var design in Enum.GetValues<AmbientDesign>())
        {
            var points = new Point[AmbientPattern.Samples + 1];
            var nearby = new Point[points.Length];
            var pattern = new AmbientPattern(design, 42);
            pattern.Trace(pattern.At(9, 880, 510), 0, points);
            pattern.Trace(pattern.At(9 + 1d / 24, 880, 510), 0, nearby);
            Assert.NotEqual(points, nearby);
            for (var i = 0; i < points.Length; i++)
                Assert.InRange((nearby[i] - points[i]).Length, 0, 3.5);
            var variation = new AmbientPattern(design, 12);
            variation.Trace(variation.At(9, 880, 510), 0, nearby);
            Assert.NotEqual(points, nearby);
            pattern.Trace(pattern.At(369, 880, 510), 0, nearby);
            Assert.NotEqual(points, nearby);
        }
    }
}
