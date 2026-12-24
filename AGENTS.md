# CopyKeel agent guide

Windows x64 · .NET 10 · WPF · manual backup and selective restore. Users approve one direction and destination per plan.

## Working rules

- Check `git status -sb`. Preserve unrelated changes. Start with the relevant files and tests below. Keep patches scoped.
- Use disposable folders and isolated `LocalState` for tests and benchmarks. Never use personal backups. Launching the real app can run startup recovery.
- Use installed Caveman skills when relevant. Prefer RTK for noisy commands, otherwise limit native output. Redact private paths and logs.

## Repository map

Directories are root-relative. Resolve filenames under each heading.

### Desktop — `src/CopyKeel.App/`

- Shell and themes — `App.xaml.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`.
- Commands, profiles and layout — `MainViewModel.cs`, `MainViewModel.Layout.cs`. Settings and exclusions — `Dialogs.cs`.
- Results and approval — `ComparisonRowsPresenter.cs`, `Presentation.cs`, `ComparisonBanner.cs`, `ComparisonIssue.cs`, `PlanDialog.cs`.
- Restore — `MainViewModel.Restore.cs`, `RestoreWindow.xaml`, `RestoreViewModel.cs`, `RestoreViewModel.Results.cs`, `RestoreViewModel.Execution.cs`.
- Recovery, moves and versions — `RecoveryDialogs.cs`, `RenameDialogs.cs`, `MainViewModel.Versions.cs`.
- ETA display — `CopyProgressDisplay.cs`. Independent artwork — `AmbientOverlay.xaml.cs`, `AmbientPattern.cs`, `AmbientSurface.cs`.

### In-memory rules — `src/CopyKeel.Core/`

- Models and discovery — `Domain.cs`, `ComparisonService.cs`, `ComparisonService.Icons.cs`, `Exclusions.cs`.
- Tree, revisions and selection — `ComparisonSession.cs`. Filtering and projection — `Results.cs`.
- Plans, space, approval and retries — `SyncPlan.cs`, `PlanBuilder.Moves.cs`. Progress and ETA — `Progress.cs`.

### Windows I/O — `src/CopyKeel.Infrastructure/`

- Handles, identities and containment — `WindowsNative.cs`, `WindowsFileSystem.cs`, `PlannedPaths.cs`, `RestoreLocations.cs`.
- Staging and execution — `CopyEngine.cs`, `CopyEngine.Icons.cs`, `NtfsStreams.cs`. Renames — `RenameBackups.cs`, `CopyEngine.Moves.cs`.
- Recovery — `RecoveryStore.cs`, `RecoveryReview.cs`, `RecoveryMoves.cs`. Versions, settings and exports — `VersionVault.cs`, `LocalState.cs`, `ReportWriter.cs`.

### Regression tests — `tests/CopyKeel.Tests/`

- Scan and selection — `ComparisonTests.cs`, `SessionRefreshTests.cs`. Timing — `ProgressTests.cs`.
- Storage — `BackupTests.cs`, `ParentIdentityTests.cs`, `RecoverySafetyTests.cs`, `RestoreIoTests.cs`, `RestoreRetryReportTests.cs`.
- WPF — reuse `DesktopTests.cs` and `TestDesktop.cs` for private-desktop scenarios. Check both themes and compact windows. Set `COPYKEEL_TEST_RENDER` to an empty directory for captures.

## Commands

PowerShell from root. Use the stable SDK specified by `global.json` and a local NTFS temp directory. `Directory.Build.props` treats warnings as errors.

```powershell
# Focused regression example
dotnet test tests/CopyKeel.Tests -c Debug --filter "FullyQualifiedName~SessionRefreshTests"

# Full validation
dotnet restore CopyKeel.slnx
dotnet build CopyKeel.slnx -c Debug --no-restore
dotnet test CopyKeel.slnx -c Debug --no-build
dotnet build CopyKeel.slnx -c Release --no-restore
dotnet test CopyKeel.slnx -c Release --no-build

# Synthetic comparison and ETA, then disposable physical copies
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 200 --real --copy --verification sha256

# Self-contained package
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true -o artifacts/CopyKeel-win-x64
```

## Safety invariants

- Comparison and verification are read-only. Backups protect originals. Restore protects the backup source and known backup locations. Only explicit restore may target an original. Missing-only installs must fail if the name appears. Never mirror deletions.
- Keep partial, excluded and inaccessible results explicit. Only discovered, eligible, checked work enters an immutable plan. Highlighting grants no approval. Preserve unchanged selections across rescans and invalidate stale approvals.
- Pin and revalidate volumes, roots, parents (including created folders), file identities and content evidence. Reject overlap, unsafe names and redirections. Copy supported links without following targets. FAT32/exFAT destinations allow new items only.
- Check free space before approval and during copying. Stage, verify and flush before installation. Protect the previous file through commit. Versions are opt-in.
- Recovery reconciles identified artifacts only. Never resume plans or discard ambiguous files. Confirm manual moves and record intent first. Verify evidence before removing rollback files. Retire records only after accounting for every file.
- Separate installation from cleanup. Retry only eligible unfinished work with fresh approval. Retain unresolved issues and cumulative totals. Keep inventories and reports session-only and active recovery state bounded.

## Delivery

- Reproduce defects and add focused regressions. Keep I/O off the dispatcher. Preserve cancellation, streaming enumeration, iterative traversal, bounded buffers and paged virtualization. Never scan recursively just for counts or ETA.
- Compare equivalent workloads. Report wall time separately from worker durations. Preserve sharing restrictions, identity checks, recovery writes and flushes. See `docs/benchmarks.md`, `tools/CopyKeel.Benchmarks/Restore.md` and `tools/CopyKeel.Benchmarks/Ambient.md`.
- Keep `README.md` brief. Update `docs/guide.md` for behavior changes. See `CONTRIBUTING.md` for device checks and `SECURITY.md` for private reports.
- Commit coherent changes as KeelMatrix (author and committer). Retain configured email. Run `git diff --cached --check`. Push only when requested. Never force-push.
- `.github/workflows/ci.yml` runs both configurations and packages Windows x64 on pushes and pull requests to `main`. Avoid triggering CI without authorization. Report checks actually run and any gaps.
