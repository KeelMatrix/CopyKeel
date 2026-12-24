# CopyKeel benchmarks

[Overview](../README.md) · [Build and test](../CONTRIBUTING.md) · [Restore](../tools/CopyKeel.Benchmarks/Restore.md) · [Ambient artwork](../tools/CopyKeel.Benchmarks/Ambient.md)

Run from the repository root on Windows x64 with the .NET 10 SDK. Start with the first command for a small synthetic comparison. Physical tests generate disposable data on the temporary drive. Allow space for the original, backup and temporary copies.

## Commands

~~~powershell
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 100000 --shape deep
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape mixed
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape wide
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 6000 --real --payload-kib 2 --large-mib 128 --copy
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 200 --real --copy --copy-kind verified --shape wide --changed 100 --payload-kib 256 --verification sha256
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 200 --real --copy --copy-kind replace --changed 100 --payload-kib 2 --verification size --versions --workers 2
~~~

See [restore benchmark commands and measurements](../tools/CopyKeel.Benchmarks/Restore.md) for million-entry discovery, selection, memory, dispatcher timing and verified physical restores.

For the separate live-window benchmark, see [measuring ambient animation costs](../tools/CopyKeel.Benchmarks/Ambient.md). It records paired playback-on and playback-off runs, actual WPF drawing submissions, CPU time, allocations, memory and input queue delays.

In the comparison commands above, `--real` generates a physical dataset. It creates and removes its own temporary directories. `--copy` runs a backup into that fixture and defaults to SHA-256 copy verification. The benchmark reports comparison throughput, first-page projection, filtering, selection, process peak memory, allocation, cancellation, progress-counter overhead, and a WPF dispatcher heartbeat. The heartbeat is a dispatch-latency measure. It uses no rendering or human input. The ETA simulations measure warm-up, adaptation to sustained slowdowns, changes in tiny-file sizes, jumps between copying and verification, and time without a displayed estimate. Midpoint error and range coverage describe the underlying forecast. The uncertainty range is only used for diagnostics.

## Remaining time simulations

The first command above runs these deterministic scenarios. Results below use [`68b7d44`](https://github.com/KeelMatrix/CopyKeel/commit/68b7d44284682cfdde2e5fdabafcd8ee03100753). Times are simulated. The [progress panel](guide.md#progress-and-eta) shows a rounded estimate, so its visible changes can lag the underlying forecast.

| Scenario | Observed result |
| --- | --- |
| Cache slowdown across mixed files | 8.7 s to stabilize, 0.7% median absolute midpoint error across 148 observations |
| Slowdown during a large file | 5 s to stabilize, 0.4% error after 10 s |
| Alternating writes and verification after a slowdown | 7.5% worst forecast error after the initial adjustment, 1.08× largest consecutive forecast ratio, no gaps in the displayed estimate |
| Shift from one-byte files to 4 KiB files | 0.1% forecast error |

These exercises test how the estimator responds to controlled changes. Actual drive timing depends on the workload and storage device.

## Historical measurements

The tables below describe development runs from different revisions. Use them as examples of the workloads and tradeoffs. Disk cache, hardware, file mix, available memory and other activity can change the results substantially. Compare like workloads on the same machine. Worker durations can overlap and should not be added to elapsed time.

### Rename-aware backup benchmark

Run `dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --moves 8 64 3` to alternate three paired runs of ordinary SHA-256 copies and verified moves with eight distinct, same-sized 64 MiB files on disposable storage. The benchmark warms up both paths and separates detection and execution. Fixture setup and final checks are outside the measured time.

| 512 MiB fixture, NTFS, 1 worker | Ordinary copy | Verified moves |
| --- | ---: | ---: |
| Median detection time | — | 0.74 s |
| Median execution time | 1.74 s | 0.89 s |
| Median total time | 1.74 s | 1.65 s |
| File payload written | 512 MiB | 0 B |
| Estimated peak additional space | 528 MiB | 16 MiB |

These are warm-cache measurements on the development machine. Verified moves read both existing files twice, once during discovery and once before execution, while ordinary SHA-256 copies verify the staged data. Elapsed-time savings depend on drive performance. Reduced writes and additional storage requirements are the consistent benefits. The existing synthetic million-entry mixed and wide comparison cases also completed in 1.33 s and 1.84 s respectively, with both deterministic ETA scenarios stabilizing within 15 simulated seconds.

### Reliability measurements

Paired Release runs compared the reliability changes with commit `6132d55`. Fixtures, workload sizes and ETA sampling intervals were identical on both builds. Timings depend on storage and process load.

The deterministic 12,000-file cache slowdown reached three consecutive midpoint errors below 20% in **8.7 simulated seconds**, down from 24.7. The first estimate still appeared at 1.8 seconds. Median error went from 5.9% to 0.6% and range coverage from 79.7% to 87.8% across the same 148 observations. The in-file slowdown after 24 fast files stayed at 5 seconds to stabilize, 0.4% error at 10 seconds and 95.9% coverage.

Seven paired in-memory trials with tiered compilation disabled used simulated storage and 32-byte stub hashes. Extending 10,000 folders took 16.1 → 15.6 ms. Rescanning 2,000 files together took 1.00 → 1.06 ms with two listings. Verifying 10,000 Strict pairs took 15.2 → 16.5 ms with 20,000 hashes. A file rescan also checks the identities of previously scanned sibling folders, including empty ones. It does not enumerate their contents.

| 100,000 pairs | Median comparison before → after | Retained session memory before → after |
| --- | ---: | ---: |
| Fast, no hashes | 107.7 → 103.9 ms | 17.1 → 17.1 MiB |
| Strict, identical | 169.9 → 177.6 ms | 17.1 → 17.1 MiB |
| Strict, all replacements | 171.7 → 199.8 ms | 17.1 → 28.9 MiB |

The all-replacement case pays for storing and indexing two digests per mismatch, about 124 bytes per pair in this fixture. An immutable 100,000-operation plan used 20.60 → 21.36 MiB in addition to the session. Each operation holds a reference, sharing any existing evidence with the session and retries.

For one million Fast originals (20% changed), mixed comparison took 1.43 → 1.43 s and wide took 1.96 → 1.95 s. Filtering and sorting 100,000 matches took 218.9 → 202.1 ms mixed and 285.4 → 276.7 ms wide. Bulk inversion took 73.4 → 76.3 ms mixed and 68.6 → 68.9 ms wide. Mixed medians use three pairs. A large apparent wide memory difference in the first three pairs prompted four additional pairs. Both builds peaked at 642–750 MiB across the seven pairs, with medians of 650.7 → 650.8 MiB.

The disposable NTFS benchmarks below use the same fixture generator on both builds. Times are independent medians. Wall time covers copy and durable installation. Worker seconds can overlap when multiple workers run. All runs finished without copy errors.

| Fixture | Wall seconds before → after | Recovery write worker seconds | Recovery cleanup worker seconds |
| --- | ---: | ---: | ---: |
| 6,000 originals, 1,201 copies, SHA-256, one worker | 50.58 → 49.25 | 31.80 → 30.38 | 7.27 → 6.96 |
| 200 same-size Strict replacements, SHA-256, one worker | 6.43 → 6.56 | 2.94 → 2.90 | 1.21 → 1.21 |
| 200 small replacements, Size, versions on, two workers | 7.24 → 7.10 | 8.78 → 8.42 | 1.31 → 1.62 |

The mixed fixture used 2 KiB payloads and a 128 MiB file. The Strict fixture used 256 KiB payloads and changed one byte per backup. It now performs 200 prior-backup reads plus 200 staged verification reads. Verification took 1.23 → 1.27 worker seconds. The original used the transfer digest. The first two rows use three pairs, with versions off.

For the two-worker versioned fixture, the medians of the first three pairs were 4.21 → 4.71 s. Repeating the test showed substantial variation in durable recovery writes on both builds. The table reports all seven pairs. Individual wall times ranged from 4.14 to 9.04 s. These timings do not establish a storage speedup. Recovery checks and flushes remain enabled.

### Desktop and performance review

The following are Release medians of three paired runs on the same Windows host, compared with commit 6fd7479. Each synthetic shape used one million original entries and 20% changed. Filter time includes sorting 100,000 matches by original size. Process peak includes filtering and a second scan cancelled at first results.

| Workload | Comparison before → after | Filter and sort before → after | Peak working set before → after |
| --- | ---: | ---: | ---: |
| Mixed | 1.37 → 1.33 s | 305.9 → 203.1 ms | 238 → 234 MiB |
| Wide | 1.91 → 1.91 s | 380.6 → 254.6 ms | 753 → 651 MiB |

First results took about 39 ms mixed and 1.68 s wide after the changes. Wide bulk inversion took 66.2 ms compared with 60.7 ms previously. Peak memory and timing vary with process load and garbage collection. For isolated in-memory comparisons, extending 10,000 sibling folders took 434.5 → 42.0 ms and rescanning 2,000 files in a single directory took 1,389.3 → 4.0 ms. The latter now performs two directory listings instead of 4,000. Verifying 10,000 Strict pairs required 20,000 hash calls, down from 40,000. Those fixtures used simulated storage and stub hashes.

The generated NTFS mixed copy fixture used 6,000 originals, 2 KiB small payloads and a 128 MiB large file, SHA-256, one worker and versions off. All 1,201 files copied without errors. Three runs before and after the copy changes took 29.54 and 24.13 seconds median wall time respectively. Individual runs varied from 22.85 to 49.73 seconds, so the measurements do not establish a storage speedup. A final repeat took 27.03 seconds, including 12.46 worker seconds writing recovery records and 7.89 worker seconds cleaning them up. A separate Size run with two workers and versions on replaced 200 small files in 4.03 seconds wall time, with 4.31 worker seconds writing recovery records and 1.50 worker seconds cleaning them up. Worker times can overlap.

Before the [later reliability improvements](#reliability-measurements), the cache slowdown simulation still took 24.7 seconds to stabilize, above the 15-second target, with 5.9% median midpoint error. For the slowdown within a large file after 24 fast files, stabilization took 5 seconds, with 0.4% error at 10 seconds and 95.9% range coverage. Estimates for short physical copies can be less reliable.

Desktop tests run real WPF windows using isolated settings and files. They exercise keyboard input, scrolling, filtering, approval, cancellation and retry. Layout checks include 740 × 460, 960 × 620 and 1280 × 800 windows with light and dark themes and rendering at 96, 144 and 192 DPI. Rendering at different resolutions does not simulate every effect of changing monitor scaling. High contrast and physical monitor changes still need a manual check.

### Earlier storage measurements

An earlier safety review ran a separate copy fixture on NTFS. The matching 2,001-file SHA-256 run took 30.04 seconds before and 44.60–51.10 seconds in two runs with stronger recovery evidence. Recovery record writes took 21.18–23.23 worker seconds and cleanup took 12.55–15.37 worker seconds. Parent, volume, and space validation took 1.88–2.08 worker seconds. The reviewed copy path reuses the pinned parent during a file's commit and avoids re-querying allocation geometry for free-space checks. The extra durable recovery work remains enabled.

| Generated NTFS copy fixture | Verification | Workers | Versions | Wall time |
| --- | --- | ---: | --- | ---: |
| 100 new empty files | Basic | 1 | Off | 1.99 s |
| 100 small replacements | Size | 1 | On | 3.64 s |
| 100 small replacements | SHA-256 | 1 | Off | 2.25 s |
| 100 small replacements | SHA-256 | 4 | Off | 1.39 s |
| One new 256 MiB file | SHA-256 | 1 | Off | 0.71 s |

Use `--copy-kind new`, `--copy-kind replace`, `--copy-kind verified` or `--copy-kind mixed` with `--verification basic`, `--verification size`, or `--verification sha256`. For verified replacements, use a positive `--payload-kib` value and omit `--large-mib`. This fixture changes one byte in each affected backup and uses Strict comparison. `--versions` enables preservation and `--workers` sets copying concurrency. Benchmarks retain sequential copying as the default. Worker durations can overlap when measured with multiple workers.

The recovery digest change was measured separately with one generated 512 MiB NTFS replacement and one worker. Three runs per mode alternated before and after builds. Median transfer time went from 423 to 655 ms in Basic mode and 847 to 1,006 ms in Size mode. Median whole-copy time went from 0.66 to 0.86 s in Basic and 1.65 to 1.74 s in Size. Individual measurements varied with storage and caching. Basic performed no staged verification reads, and Size checked staged length only.
