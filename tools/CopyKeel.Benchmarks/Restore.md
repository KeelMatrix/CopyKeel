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
