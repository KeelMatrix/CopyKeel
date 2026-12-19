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
            art.SetPreferences(true, false);
            foreach (var design in Enum.GetValues<AmbientDesign>())
            {
                app.ApplyTheme(design == AmbientDesign.Tide ? AppTheme.Light : AppTheme.Dark);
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
                            Assert.Equal(AmbientPattern.Strands, visual.Drawing.Children.Count);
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
