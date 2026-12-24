using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CopyKeel.App;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Ambient_live_frames_advance_without_rearranging_the_results() => Scenario(async test =>
    {
        var app = (CopyKeel.App.App)Application.Current;
        var window = test.Window;
        var art = window.Ambient;
        var capture = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COPYKEEL_TEST_RENDER"));
        try
        {
            window.Width = 1280;
            window.Height = 800;
            foreach (var design in Enum.GetValues<AmbientDesign>())
            {
                app.ApplyTheme(design == AmbientDesign.Tide ? AppTheme.Light : AppTheme.Dark);
                // A Fluent theme change can reload the overlay and restore the host's
                // reduced-motion preference. Apply the test inputs after that layout.
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                art.SetPreferences(true, false);
                await WaitFor(() => art.IsRunning && art.ElapsedSeconds > 0);
                Assert.Equal(design, art.Design);
                AssertArtworkFits(window);
                var bounds = art.ArtBounds;
                var visual = Assert.IsType<DrawingVisual>(VisualTreeHelper.GetChild(art.Surface, 0));
                var first = visual.ContentBounds;
                var start = art.ElapsedSeconds;
                if (capture)
                {
                    DesktopLayoutTests.Capture(window.Workspace, 96, $"Live-{design}");
                    for (var i = 0; i < 6; i++)
                    {
                        await WaitFor(() => art.ElapsedSeconds >= start + i * 0.32);
                        DesktopLayoutTests.Capture(art.Surface, 48, $"Motion-{design}-{i}");
                    }
                }
                await WaitFor(() => art.ElapsedSeconds >= start + 0.25);
                Assert.NotEqual(first, visual.ContentBounds);
                Assert.Equal(bounds, art.ArtBounds);
                art.NextDesign();
            }

            foreach (var (width, height, dpi) in new[] { (960, 620, 144), (740, 460, 192) })
            {
                window.Width = width;
                window.Height = height;
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                await WaitFor(() => art.IsRunning);
                AssertArtworkFits(window);
                if (capture)
                    DesktopLayoutTests.Capture(window.Workspace, dpi, "Live-compact");
            }
        }
        finally
        {
            app.ApplyTheme(AppTheme.System);
        }
    });

    [Fact]
    public Task Ambient_frames_advance_between_palette_steps_and_redraw_after_clear() => desktop.Run(_ =>
    {
        const int width = 480, height = 280;
        var surface = Create();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        foreach (var design in Enum.GetValues<AmbientDesign>())
        {
            var pattern = new AmbientPattern(design, 155, 0);
            Assert.True(surface.Draw(pattern, 9, false));
            var first = Pixels(surface);
            Assert.False(surface.Draw(pattern, 9, false));
            Assert.True(surface.Draw(pattern, 9.05, false));
            var next = Pixels(surface);
            Assert.False(first.AsSpan().SequenceEqual(next));
            var fresh = Create();
            fresh.Draw(pattern, 9.05, false);
            Assert.True(next.AsSpan().SequenceEqual(Pixels(fresh)));

            Assert.True(surface.Draw(pattern, 9.05, true));
            var dark = Pixels(surface);
            Assert.False(next.AsSpan().SequenceEqual(dark));
            surface.Clear();
            Assert.True(surface.Draw(pattern, 9.05, true));
            Assert.True(dark.AsSpan().SequenceEqual(Pixels(surface)));
        }
        return Task.CompletedTask;

        static AmbientSurface Create()
        {
            var element = new AmbientSurface { Width = width, Height = height };
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            return element;
        }

        byte[] Pixels(AmbientSurface element)
        {
            bitmap.Clear();
            bitmap.Render(element);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
    });

    [Fact]
    public Task Ambient_sculptures_render_in_both_themes_at_fixed_times() => desktop.Run(app =>
    {
        var output = Environment.GetEnvironmentVariable("COPYKEEL_TEST_RENDER");
        var surface = new AmbientSurface { Width = 800, Height = 460 };
        surface.Measure(new Size(800, 460));
        surface.Arrange(new Rect(0, 0, 800, 460));
        Assert.False(surface.IsHitTestVisible);
        Assert.Equal(1, VisualTreeHelper.GetChildrenCount(surface));
        var visual = Assert.IsType<DrawingVisual>(VisualTreeHelper.GetChild(surface, 0));
        try
        {
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                app.ApplyTheme(theme);
                var background = (Brush)app.Resources["CardBackground"];
                var sheet = new DrawingVisual();
                using (var gallery = sheet.RenderOpen())
                {
                    foreach (var design in Enum.GetValues<AmbientDesign>())
                    {
                        var pattern = new AmbientPattern(design, 73, 0);
                        var column = 0;
                        foreach (var second in new[] { 0, 9, 26, 60 })
                        {
                            surface.Draw(pattern, second, theme == AppTheme.Dark);
                            var bounds = visual.ContentBounds;
                            Assert.True(new Rect(0, 0, 800, 460).Contains(bounds));
                            Assert.True(bounds.Width > 300 && bounds.Height > 150);
                            CheckFilaments(visual.Drawing, design);
                            var frame = new DrawingVisual();
                            using (var dc = frame.RenderOpen())
                            {
                                dc.DrawRectangle(background, null, new Rect(0, 0, 800, 460));
                                dc.DrawDrawing(visual.Drawing);
                            }
                            var image = RenderFrame(frame, 800, 460);
                            Save(image, $"{design}-{theme}-{second}");
                            gallery.DrawImage(image, new Rect(column++ * 400, (int)design * 230, 400, 230));
                        }
                    }
                }
                Save(RenderFrame(sheet, 1600, 690), $"Ambient-{theme}");
            }
            surface.Clear();
            Assert.True(visual.ContentBounds.IsEmpty);
        }
        finally
        {
            app.ApplyTheme(AppTheme.System);
        }
        return Task.CompletedTask;

        static void CheckFilaments(DrawingGroup drawing, AmbientDesign design)
        {
            var strands = drawing.Children.Cast<GeometryDrawing>().GroupBy(stroke => stroke.Pen).ToArray();
            Assert.Equal(AmbientPattern.Strands, strands.Length);
            foreach (var strand in strands)
            {
                Assert.True(strand.Key.IsFrozen && strand.Key.Brush.IsFrozen);
                Point? start = null, end = null;
                foreach (var stroke in strand)
                {
                    var path = PathGeometry.CreateFromGeometry(stroke.Geometry);
                    var figure = Assert.Single(path.Figures);
                    start ??= figure.StartPoint;
                    if (end.HasValue)
                        Assert.True((end.Value - figure.StartPoint).Length < 0.001);
                    path.GetPointAtFractionLength(1, out var last, out _);
                    end = last;
                }
                var distance = (start!.Value - end!.Value).Length;
                if (design == AmbientDesign.Tide)
                    Assert.True(distance > 720);
                else
                    Assert.True(distance < 0.001);
            }
        }

        static RenderTargetBitmap RenderFrame(Visual source, int width, int height)
        {
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(source);
            return bitmap;
        }

        void Save(BitmapSource bitmap, string name)
        {
            if (string.IsNullOrEmpty(output))
                return;
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(Directory.CreateDirectory(output).FullName, name + ".png"));
            png.Save(stream);
        }
    });
}
