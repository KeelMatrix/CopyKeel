using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CopyKeel.App;

namespace CopyKeel.Benchmarks;

internal static class AmbientRaster
{
    // Synchronous software raster. Live window submission times exclude this work.
    public static void Run(int seed)
    {
        const int width = 900, height = 500;
        var surface = new AmbientSurface { Width = width, Height = height };
        surface.Measure(new Size(width, height));
        surface.Arrange(new Rect(0, 0, width, height));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        foreach (var design in Enum.GetValues<AmbientDesign>())
        {
            var pattern = new AmbientPattern(design, seed, 0);
            List<double> draw = [], raster = [], bytes = [];
            for (var i = -20; i < 120; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                // Warm the dynamic path, including the retained-geometry case.
                surface.Draw(pattern, i < 0 ? (i + 20) * 0.05 : i * 0.05, false);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var submitted = Stopwatch.GetTimestamp();
                target.Clear();
                target.Render(surface);
                var end = Stopwatch.GetTimestamp();
                if (i < 0)
                    continue;
                draw.Add(Stopwatch.GetElapsedTime(start, submitted).TotalMilliseconds);
                bytes.Add(allocated);
                raster.Add(Stopwatch.GetElapsedTime(submitted, end).TotalMilliseconds);
            }
            AmbientBenchmark.Print(new
            {
                software = design.ToString(), width, height, drawMs = AmbientSample.Stats(draw),
                rasterMs = AmbientSample.Stats(raster), allocatedBytes = AmbientSample.Stats(bytes)
            });
        }
    }
}
