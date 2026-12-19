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

## Measured example

The unoptimized build at `a213141` has the renderer from `5e63f0f` plus the benchmark. The optimized build is `33d9b49`. The commands above ran on Windows x64 with .NET 10.0.16, 16 logical processors, WPF tier 2, a 1280 × 800 window and 150% scaling. All measured operations lasted over 15 seconds. These results describe this machine and its local temporary storage.

The table shows medians. “Extra” and “additional” are the median of each pair's on-minus-off difference. The input and submission rows show medians of the per-run 95th percentiles. No off run submitted an animation frame.

| Metric | Compare before | Compare after | Copy before | Copy after |
|---|---:|---:|---:|---:|
| Wall seconds off / on | 18.64 / 18.98 | 18.81 / 19.14 | 26.33 / 27.42 | 25.12 / 22.09 |
| Entries or files per second off / on | 1287711 / 1264511 | 1275746 / 1253965 | 44.61 / 43.65 | 48.62 / 52.45 |
| Paired time overhead | 0.22% | 1.74% | 6.02% | -1.76% |
| Extra CPU seconds | 5.33 | 3.55 | 5.30 | 1.95 |
| Additional managed MiB | 39.07 | 22.82 | 60.88 | 28.22 |
| Additional UI MiB/s | 2.05 | 1.19 | 2.26 | 1.33 |
| Peak working set MiB off / on | 490.2 / 503.1 | 511.3 / 488.5 | 149.1 / 151.7 | 147.2 / 149.9 |
| Input queue p95 ms off / on | 4.79 / 7.35 | 3.80 / 4.68 | 0.20 / 0.26 | 0.20 / 0.23 |
| Frame submission p95 ms | 0.334 | 0.301 | 0.305 | 0.295 |
| Frame rate | 18.6 | 14.0 | 20.3 | 15.3 |
| Frames across six playback runs | 2142 | 1607 | 3251 | 2218 |

### Individual differences in elapsed time (%)

Positive values mean the run with animation took longer. Each row starts with off/on, then alternates order.

| Workload | Pair 1 | Pair 2 | Pair 3 | Pair 4 | Pair 5 | Pair 6 |
|---|---:|---:|---:|---:|---:|---:|
| compare before | -4.24 | 2.32 | 3.14 | -2.24 | -1.87 | 2.70 |
| compare after | 2.52 | 0.87 | 1.77 | 0.07 | 1.70 | 3.10 |
| copy before | 3.02 | -36.65 | 13.83 | 2.66 | 44.44 | 9.01 |
| copy after | 9.93 | 5.44 | 1.56 | -18.90 | -30.76 | -5.08 |

The earlier short comparison estimate of 5% did not repeat consistently. All six optimized comparisons took slightly longer with playback, with four below 2% overhead. The copy differences were dominated by variation in durable storage operations. For example, in baseline copy pair 2, recovery writes and flushes took 29.54 worker seconds with playback off versus 16.62 with playback on. The negative median for the optimized copies does not establish a speedup. Six pairs do not establish a general 2% bound. Peak working set also varied with garbage collection.

### Drawing costs

| Design | Median allocation per draw, bytes before / after | Software raster, ms before / after | Live frames in 15 s before / after | Live UI median, ms before / after |
|---|---:|---:|---:|---:|
| Weave | 115,504 / 88,624 | 17.47 / 18.13 | 223 / 302 | 0.258 / 0.207 |
| Tide | 69,712 / 42,832 | 7.20 / 6.44 | 310 / 302 | 0.198 / 0.145 |
| Bloom | 69,712 / 69,712 | 12.73 / 12.78 | 305 / 303 | 0.188 / 0.191 |

Weave's software raster cost stayed near 18 ms. It still draws the same number of intersecting filaments. Its idle UI allocation rate was 1.68 / 1.75 MiB/s because the original idle trial submitted fewer frames. During copies, the original 2.26 MiB/s of extra UI allocations reproduced the earlier 2.24 MiB/s observation. The optimized build reduced that cost by 41%. Both builds recorded zero frames when paused, stopped, hidden or on the report tab.

The optimized renderer interpolates Weave and Tide with cubic arcs. Bloom retains its denser quadratic paths. An experiment reopening mutable geometries without resubmitting the drawing produced stale window pixels between color updates even though forced bitmap renders looked correct. Resubmitting the entire retained group restored motion but saved little in the live window. The shipped version submits each distinct frame and skips identical layout requests. The software warm-up now moves the paths to exercise that distinction.
