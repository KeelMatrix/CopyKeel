# Contributing to CopyKeel

[User guide](docs/guide.md) · [Benchmarks](docs/benchmarks.md) · [License](LICENSE)

CopyKeel is a manual backup and restore app for Windows. A small, reproducible example is particularly valuable when reporting data handling problems.

## Report a problem

- Include the CopyKeel version or commit, Windows version, filesystem on each side, operation and relevant settings.
- Use a few invented names and disposable files to describe the folder layout, what you did, what you expected and what happened. Say whether a drive was removed or a copy was interrupted.
- Remove personal information. Reports, paths, screenshots, profile exports and diagnostics can expose private data. Keep recovery records intact on the affected computer.
- Report suspected vulnerabilities privately using the [security policy](SECURITY.md).

## Build and test

Use Windows x64, the stable [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and a local NTFS temporary directory. Check [global.json](global.json) for SDK selection. Run these commands from the repository root.

```powershell
dotnet build CopyKeel.slnx -c Debug
dotnet test CopyKeel.slnx -c Debug --no-build
dotnet build CopyKeel.slnx -c Release
dotnet test CopyKeel.slnx -c Release --no-build
```

[Windows CI](https://github.com/KeelMatrix/CopyKeel/actions/workflows/ci.yml) runs both configurations on pushes and pull requests to `main`. It saves TRX test reports for seven days. After both pass, it publishes and checks the self-contained Windows x64 build. The `CopyKeel-win-x64` artifact is available for 14 days for testing.

Desktop tests use real WPF windows on a private desktop. To inspect the rendered layouts, set `COPYKEEL_TEST_RENDER` to an existing, empty output directory before running the tests. Review captures for machine-specific details before sharing them.

| Project | Responsibility |
| --- | --- |
| CopyKeel.App | WPF views, commands, view models, themes, and review dialogs |
| CopyKeel.Core | Comparison, compact sessions, selection, plans, progress, and ETA |
| CopyKeel.Infrastructure | Windows paths and storage, staged copy, version and recovery records, settings, and reports |
| CopyKeel.Tests | xUnit unit, isolated NTFS integration, ETA, and desktop workflow and rendered layout tests |
| CopyKeel.Benchmarks | Synthetic workloads, explicitly generated disk workloads, and ETA simulations |

## Send a change

- Keep each change focused. Describe the user-visible effect and any new failure modes.
- For a bug fix, include a regression test that fails on the old behavior. Use disposable fixtures for every test and benchmark. Never point a test at personal data or a real backup.
- Keep comparison read-only and execution tied to the plan the user approved. Keep backup sources protected. Only an explicit restore can target an original folder. Preserve file identity checks, staging, verification, recovery and cancellation boundaries.
- Describe the tests you ran and any environment limits. For UI changes, check both themes and compact windows. For performance changes, report the workload, configuration and before-and-after results.
- Update the [guide](docs/guide.md) when behavior changes.

## Package a local build

```powershell
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true -o artifacts/CopyKeel-win-x64
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained false -o artifacts/CopyKeel-win-x64-framework
```

Keep each publish folder together, including `LICENSE`. Only the framework-dependent build requires the .NET 10 Windows Desktop Runtime on the target machine.

## Manual testing

Windows 10 22H2 x64 on NTFS was used for development testing. Windows 11, physical removable-drive behavior, exFAT, FAT32 and power-loss recovery still need device testing. Rendering at 96, 144 and 192 DPI does not cover all monitor changes. Check high contrast and actual monitor transitions separately.

### Disposable-device checklist

- Create separate original and backup fixture folders on disposable storage. Keep a known-good copy elsewhere and record expected hashes for representative files.
- On NTFS, run a dry run followed by Basic, Size, and SHA-256 copies. Check empty directories, Unicode and long names, mixed sizes, destination-only files, and rejection of a directory swapped after comparison.
- With version preservation on, replace a fixture file, browse and export the old version, then restore it to the backup. Compare hashes and verify that the original stayed intact.
- On a prepared exFAT and FAT32 device, test new-file copies, timestamp rounding, and conservative rejection of unsupported replacement behavior. For FAT32, dry-run a fixture above the 4 GiB minus one byte limit.
- With CopyKeel idle, change a disposable drive's letter. Reopen the profile, check that it resolves to the same volume, and verify that a different device at the previous letter is rejected.
- During a large copy, pause and resume, then cancel. Check acknowledged pause timing, intact previous backups, and the session report. Repeat with mixed empty, small, and large fixtures.
- Disconnect only a disposable backup drive during a copy. Reconnect it, review the recovery record, and check the final and previous contents. Repeat recovery to confirm idempotence.
- Restore a few missing files into a second fixture. Include existing edits and destination-only files. Verify their contents remain unchanged and verify the backup hashes again.
