# Measuring ambient animation costs

Use Windows x64 with .NET 10, Windows animations enabled and high contrast off. Keep the benchmark window visible and uncovered. Leave the controls alone and discard interrupted trials. Check frame counts and FPS for unexpected drops. Use the same display, scaling, theme, power mode, hardware and local NTFS temp volume for both builds. Close other heavy workloads. CopyKeel creates an isolated application configuration and its own temporary data. The copy workload needs space for both 288 MiB trees plus staging and filesystem overhead.

Build once in Release and run the following commands from the repository root. These commands write newline-delimited JSON. Keep the output from each revision separate.

```powershell
dotnet build tools/CopyKeel.Benchmarks -c Release
$bench = 'tools/CopyKeel.Benchmarks/bin/Release/net10.0-windows/CopyKeel.Benchmarks.dll'
dotnet $bench --ambient compare | Tee-Object -FilePath compare.jsonl
dotnet $bench --ambient copy --real --copy | Tee-Object -FilePath copy.jsonl
dotnet $bench --ambient render | Tee-Object -FilePath render.jsonl
```

The first record includes the application version, WPF rendering tier, DPI, window dimensions and seed. The benchmark opens CopyKeel's main window, drives the regular operation and progress UI and leaves space for the real renderer. It deliberately omits preview rows and final page publication because they would ordinarily cover the animation. This measures continuous visible playback. A full results table suspends it.

## Paired workloads

* `compare` runs 24 independent scans of a million mixed synthetic entries each, with 20% changed, in a single tracked operation. Sessions can be collected between passes. Use `--passes N` to adjust duration.
* `copy --real --copy` runs 1,152 physical 256 KiB replacements with SHA-256 verification, one worker and versions off. Data creation, Strict comparison, immutable plan preparation, approval and fixture disposal stay outside the timer. Execution includes staging, validation, recovery writes, flushes and installation. Use `--count N` to adjust the file count. The default writes several GiB across the run.

Pair zero warms both paths. Six measured pairs follow in alternating order (off/on, on/off). Each trial resets Weave to seed 155 and palette zero, settles the window, collects garbage outside the timed region and processes the same amount of work. Use `--pairs N` for longer runs. If individual trials finish in less than 15 seconds, increase the work per trial and keep it fixed across revisions. For a quick plumbing check only, try `--pairs 1 --passes 1` or `--pairs 1 --count 96`.

The last record reports each pair's percentage overhead, `100 × (on seconds / off seconds − 1)`. Compare the **median of these percentages** and their spread. A ratio of separate medians can give a different answer. Timing alone cannot establish a small regression when the pair differences vary widely. Inspect the CPU and allocation deltas too.

## Reading the measurements

* `perSecond` is entries or files per wall second. Copy `workerSeconds` breaks out cumulative stage time. Worker time can overlap other work.
* `cpuSeconds` includes the whole process, including WPF. `cpuPercent` divides this by elapsed time and logical processor count. It excludes GPU time. `allocatedMiB` covers all managed allocations. `uiMiBPerSecond` covers the dispatcher thread. Working set is sampled in MiB and is sensitive to garbage collection and earlier trials.
* `frames` counts actual application drawing submissions, including layout-triggered redraws. It does not count display presentations. Dispatcher operation completions sample the latest submission cost and interval. Multiple submissions in one callback contribute one timing sample. `inputQueueMs` measures how long an input-priority callback waits on the dispatcher, with one outstanding probe at most every 20 ms. It excludes timer wakeup delay.
* `render` measures 15 seconds per live design and checks for zero drawing submissions with the timer stopped while paused, stopped, hidden and on the report tab. Separate warm software samples draw 120 frames per design at 900 × 500, 96 DPI, advancing by 50 ms per frame. `rasterMs` times clearing and rendering a reusable WPF bitmap synchronously. The older 18.1 ms measurement swept 60 seconds in 72 frames, forcing many more palette updates. Use the same sampling cadence for before/after comparisons.

