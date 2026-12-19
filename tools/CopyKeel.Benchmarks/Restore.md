# Restore benchmarks

Build once on Windows x64 and run one case per process. Use the same local NTFS temporary drive for comparisons. Only the two commands with `--real --copy` write files. They use a new disposable fixture under the process's temporary directory, a separate state folder and the real SHA-256 restore engine.

```powershell
dotnet build -c Release tools/CopyKeel.Benchmarks
$bench = 'tools/CopyKeel.Benchmarks/bin/Release/net10.0-windows/CopyKeel.Benchmarks.exe'
foreach ($case in 'present','few','photos','tree','wide','deep') {
    & $bench --restore $case
}
& $bench --restore photos --real --copy
& $bench --restore mixed --real --copy
```

| Case | Files in backup | Missing at destination |
|---|---:|---|
| present | 1,000,000 | None |
| few | 1,000,000 | 10,000 |
| photos | 1,000,000 | 37 evenly distributed over the collection |
| tree | 100,000 | One whole tree with 197 folders |
| wide | 500,000 | 500 in one flat directory |
| deep | 90,000 | 90 distributed across 90 levels including the root |
| photos, physical | 10,000 | 37 among existing files up to 8 KiB each |
| mixed, physical | 513 | 512 files from 0 to 256 KiB each and one 64 MiB file |

The synthetic cases feed generated metadata and stable identities to the normal missing-only comparison and plan builder. Hash requests during discovery fail the benchmark. With the exception of **present**, the generator varies the timestamps of existing files. The physical **photos** fixture also varies existing file lengths. Each run checks the initial selection, clears and checks the entire comparison, toggles up to 100 individual files off and on, and checks planned paths against the generated gaps. A replacement or an incorrect total fails the run.

- Discovery includes directory enumeration, comparison and initial selection. The entry rate includes folders.
- The missing filter finds missing files and sorts them by name. Clear and check each traverse the full session. Individual toggles use the IDs returned by the filter.
- Physical restore wall time includes copying, SHA-256 verification, installation and recovery writes. Individual phase timings are cumulative worker times. Fixture creation, cleanup and discovery are outside restore wall time. After measurement the benchmark independently checks the contents and modification times of every file on both sides, including the 9,963 existing photos.
- Allocation covers the managed process during measurement. Peak working set covers the whole process, including startup and fixture preparation.
- The input-priority WPF dispatcher heartbeat reports intervals between callbacks scheduled 16 ms apart during the worker measurement. This captures scheduling delays including timer granularity. Rendered layout and user interaction are exercised separately by the desktop tests.

## Example measurements

These are independent medians from three Release runs per case on Windows 10 x64, .NET 10, 16 logical processors and local NTFS storage. Each run used a new process. No case produced a replacement.

| Case | Discovery (s) | Filter (ms) | Clear (ms) | Check (ms) | Plan (ms) | Peak (MiB) |
|---|---:|---:|---:|---:|---:|---:|
| present | 1.633 | 67.3 | 121.8 | 124.5 | 83.8 | 233.0 |
| few | 1.570 | 118.9 | 121.1 | 112.5 | 116.0 | 237.2 |
| photos | 1.558 | 60.4 | 119.2 | 122.7 | 86.3 | 233.6 |
| tree | 0.281 | 115.6 | 21.4 | 16.7 | 365.0 | 108.5 |
| wide | 1.272 | 79.4 | 54.4 | 53.5 | 77.4 | 209.9 |
| deep | 0.324 | 20.3 | 18.9 | 16.2 | 30.9 | 65.0 |
| photos, physical | 0.120 | 5.4 | 5.2 | 1.9 | 55.6 | 56.3 |
| mixed, physical | 0.041 | 4.1 | 0.6 | 0.1 | 615.6 | 66.2 |

The million-file **photos** run found all 37 missing files. Toggling each off and back on took 2.11 ms in total. Across the eight workloads the median 95th-percentile heartbeat interval ranged from 37.2 to 40.5 ms. For **tree**, sizing the immutable plan builder from the selection reduced measured allocations from 215.6 to 163.8 MiB and peak working set from 137.3 to 108.5 MiB.

| Physical case | Restore wall (s) | Throughput (MiB/s) | Recovery writes (worker s) | Verification (worker s) | Recovery cleanup (worker s) |
|---|---:|---:|---:|---:|---:|
| photos | 1.293 | 0.11 | 0.751 | 0.055 | 0.230 |
| mixed | 17.066 | 7.50 | 7.124 | 3.377 | 3.734 |

The physical **photos** runs restored exactly 37 files totaling 155,634 bytes. All 9,963 existing files retained their expected contents and timestamps. The **mixed** runs restored 134,217,536 bytes in 15.838–18.281 seconds. Planning can include an extra content check for recently created files. Storage latency, especially during recovery writes, can substantially change these results on other drives. Synthetic discovery timings exclude physical filesystem access.
