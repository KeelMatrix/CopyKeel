using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

internal sealed class AmbientBenchmark(MainWindow window)
{
    private readonly AmbientOverlay art = window.Ambient;
    private readonly MainViewModel model = (MainViewModel)window.DataContext;
    private const int Seed = 155;

    // Exercise the production progress UI without publishing a million rows
    // (which would immediately suspend the renderer under test).
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Track")]
    private static extern Task<T> Track<T>(MainViewModel model, Func<OperationControl, ProgressTracker, T> work,
        SyncPlan? plan = null, bool dryRun = false, string? heading = null);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pattern")]
    private static extern ref AmbientPattern Pattern(AmbientOverlay art);

    internal static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("compare" or "copy" or "render"))
            throw new ArgumentException("Choose --ambient compare, copy or render.");
        var workload = args[0];
        var copy = workload == "copy";
        var pairs = 6;
        var size = copy ? 1152 : 24;
        var real = false;
        var approved = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pairs" when workload != "render": pairs = Number(30); break;
                case "--count" when copy: size = Number(10000); break;
                case "--passes" when workload == "compare": size = Number(200); break;
                case "--real" when copy: real = true; break;
                case "--copy" when copy: approved = true; break;
                default: throw new ArgumentException($"Invalid argument {args[i]} for {workload}.");
            }
            int Number(int limit) => ++i < args.Length && int.TryParse(args[i], out var n) && n > 0 && n <= limit
                ? n : throw new ArgumentException($"Expected a number from 1 to {limit}.");
        }
        if (copy && !(real && approved))
            throw new ArgumentException("Physical replacements require --real --copy.");

        var dispatcher = Dispatcher.CurrentDispatcher;
        var result = 1;
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var app = new App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // Finish WPF startup before loading StartupUri. Never open the user's LocalState.
                await dispatcher.InvokeAsync(app.InitializeComponent, DispatcherPriority.Loaded);
                using var state = new TemporaryState();
                var view = new MainWindow(state.Store) { Width = 1280, Height = 800, ShowActivated = false };
                app.MainWindow = view;
                view.Show();
                try { await new AmbientBenchmark(view).RunAsync(workload, pairs, size); }
                finally { view.Close(); }
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        });
        Dispatcher.Run();
        return result;
    }

    private sealed class TemporaryState : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("CopyKeel-ambient-");
        public LocalState Store => new(root.FullName);
        public void Dispose() => root.Delete(recursive: true);
    }

    private async Task RunAsync(string workload, int pairs, int size)
    {
        await Task.Delay(600);
        if (!model.Idle || !art.IsRunning)
            throw new InvalidOperationException("Start with a visible window and Windows animations enabled.");
        Print(new
        {
            version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            runtime = Environment.Version.ToString(), processors = Environment.ProcessorCount,
            tier = RenderCapability.Tier >> 16, dpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX,
            window.ActualWidth, window.ActualHeight, seed = Seed, workload, pairs, size
        });
        if (workload == "render")
        {
            await Render();
            return;
        }

        var copy = workload == "copy";
        var deltas = new List<double>();
        for (var pair = 0; pair <= pairs; pair++)
        {
            var warmup = pair == 0;
            var n = warmup ? Math.Min(size, copy ? 96 : 2) : size;
            var durations = new double[2];
            for (var repeat = 0; repeat < 2; repeat++)
            {
                var mode = (pair + repeat + 1) % 2;
                await SetPlaying(false);
                durations[mode] = copy
                    ? await Copy(n, mode == 1, pair)
                    : await Compare(n, mode == 1, pair);
            }
            if (!warmup)
                deltas.Add((durations[1] / durations[0] - 1) * 100);
        }
        Print(new { workload, pairedOverheadPercent = deltas, summary = AmbientSample.Stats([.. deltas]) });
    }

    private async Task SetPlaying(bool playing, AmbientDesign design = AmbientDesign.Weave)
    {
        if (art.Mode != AmbientPlayback.Stopped)
            art.ToggleStop();
        Pattern(art) = new AmbientPattern(design, Seed, 0);
        if (playing)
            art.ToggleStop();
        await Task.Delay(350);
        if (art.IsRunning != playing || art.ArtBounds.IsEmpty)
            throw new InvalidOperationException("Unexpected artwork visibility.");
    }

    private async Task<double> Compare(int passes, bool playing, int pair)
    {
        const int count = 1_000_000;
        var options = new Options(count, "mixed", 20, false, 0, 0, false, "mixed", VerificationMode.Sha256, false, 1);
        await SetPlaying(playing);
        return await new AmbientSample(art).Measure("compare", playing, pair, passes * count, () =>
            Track(model, (operation, tracker) =>
            {
                for (var i = 0; i < passes; i++)
                {
                    var scanner = new ComparisonService(new SyntheticData(options));
                    var selected = scanner.Compare(SyntheticData.Original, SyntheticData.Backup, new() { Depth = null },
                        operation, tracker).SelectedCount;
                    if (selected != count / 5)
                        throw new InvalidOperationException($"Unexpected selection count {selected}.");
                }
                return passes;
            }));
    }

    private async Task<double> Copy(int count, bool playing, int pair)
    {
        var options = new Options(count, "wide", 100, true, 256, 0, true, "verified", VerificationMode.Sha256, false, 1);
        using var fixture = await Task.Run(() => PhysicalData.Create(options));
        var timings = new CopyTimings();
        var (plan, approved) = await Task.Run(() =>
        {
            var session = new ComparisonService(fixture.FileSystem).Compare(fixture.Original, fixture.Backup,
                new() { Depth = null, Mode = ComparisonMode.Strict }, new(CancellationToken.None), new());
            var built = PlanBuilder.Build(session, Guid.NewGuid(), new() { Verification = VerificationMode.Sha256 },
                fixture.FileSystem.Details(fixture.Backup).AllocationUnit);
            if (built.Summary.Replacements != count)
                throw new InvalidOperationException("Expected only verified replacements.");
            return (built, built.Approve(session));
        });
        await SetPlaying(playing);
        return await new AmbientSample(art).Measure("copy", playing, pair, count, async () =>
        {
            var report = await Track(model, (control, tracker) =>
                new CopyEngine(fixture.FileSystem, fixture.State.Recovery, timings).Execute(approved, control, tracker), plan);
            if (!report.Successful || report.Results.Length != count)
                throw new InvalidOperationException("Copy did not complete. " + string.Join(", ", report.Issues.Take(3)));
        }, timings);
    }

    private async Task Render()
    {
        foreach (var design in Enum.GetValues<AmbientDesign>())
        {
            await SetPlaying(true, design);
            await new AmbientSample(art).Measure(design.ToString(), true, 1, 0, () => Task.Delay(15_000));
        }

        art.TogglePause();
        await Quiet("paused");
        await SetPlaying(false);
        await Quiet("stopped");
        await SetPlaying(true);
        window.Hide();
        await Quiet("hidden");
        window.Show();
        model.ResultTab = 1;
        await Quiet("report");
        AmbientRaster.Run(Seed);

        async Task Quiet(string state)
        {
            await Task.Delay(300);
            await new AmbientSample(art).Measure(state, false, 1, 0, () => Task.Delay(1500));
        }
    }
}
