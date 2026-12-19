# CopyKeel

CopyKeel is a Windows x64 desktop application for manual Original → Backup synchronization. The backup contains ordinary files and folders. Open it in Explorer without CopyKeel.

## Use CopyKeel

1. Choose existing **Original** and **Backup** folders. Browse, type a path, or drop a folder on either field. Use **Profiles** to save the folders and their settings. CopyKeel identifies the backup volume by its Windows volume ID, serial number, and filesystem. It follows an unambiguous drive-letter change and asks before rebinding a profile. To compare a different folder pair, change the paths and click **Compare**. CopyKeel switches to manual folder selection, keeping the saved profile and its versions. Version preservation for the new pair requires saving a profile for it.
2. Choose a comparison mode, scan depth, and any exclusions. New setups use **Unlimited** scan depth. Depth zero is the root itself. At depth two, a folder discovered at depth two is listed with its contents unscanned.
3. Click **Compare** or press Ctrl+Enter. The result table has a tree and a flat layout, searchable paths, sortable columns, status filters, and folder selection. Ctrl+F focuses search. Space toggles highlighted rows. Enter expands the highlighted folder. Right-click for on-demand scan, integrity, review, or Explorer actions.
4. Select the desired changes. New and ordinary modified entries start selected. Folders select discovered eligible descendants. Use **Prepare entire folder for backup** before approving undiscovered contents. A newer backup or an ambiguous difference needs separate review before it can be selected. CopyKeel blocks type mismatches and name collisions.
5. Use **Dry run** to validate the plan without filesystem writes. **Apply selected changes** opens a confirmation with counts, incoming bytes, estimated permanent growth, peak free-space requirement, verification, and version settings. Ctrl+Shift+Enter opens the same review. Pause, resume, or cancel with the progress controls. Escape requests cancellation.
6. Review the **Session report**. Use **Export** for CSV, JSON, or tab-separated plain text. Reports are generated on demand and use a new filename. Recompare after applying changes to refresh destination metadata. **Retry** prepares a fresh approval limited to failed, skipped, or pending entries from the matching run. If a file changed, recompare before approving it again.

**Compare all** scans saved profiles sequentially and shows per-profile summaries. It keeps one detailed result set in memory. Open and compare another profile to review its individual entries. The **Tools** menu also offers full-profile SHA-256 verification, rename and move candidates, duplicate originals, saved versions, and recovery.

When the comparison asks for review, choose **Show items to review**, select a row, then choose **Review selected item**. The review explains the cause and what to do next. Use the Explorer buttons to inspect either side. For a link, a missing item, or an item Windows will not let CopyKeel inspect, Explorer opens the nearest folder CopyKeel can verify. You can correct names or permissions and compare again, or exclude a path you want to leave out. For differing copies that can be replaced, selecting the original adds it to the backup plan for separate approval.

You can also choose **Review…** directly in a row that needs attention. On local NTFS backup drives CopyKeel copies Windows and WSL symbolic links themselves. A link points to another location. The copy keeps that target path, which may lead outside the backup or require Linux. Matching links are skipped.

**Resolve link** appears when a link needs a name already used by a backup file, folder or different supported link. Choose **Apply selected changes** to review the proposed names. **Keep both and apply changes** saves the existing item beside the new link. **Replace links and delete old items** is useful when Explorer previously copied the contents of links as regular files or folders. It permanently removes the listed old backup items, including their contents, after the links have been installed and verified. This overrides version preservation for those items. CopyKeel never follows links within the old folders during removal. If removal is interrupted or fails, the remaining old data may be found under its saved name, and the installed link is retained. Untick a row to skip it. Junctions and unsupported placeholders in the original still need review. CopyKeel leaves extra links in the backup alone.

For a new copy of a single file or folder, choose **Tools → Fresh backup of a file or folder**. Select the original item and an existing backup parent folder. CopyKeel creates the item with the same name there, including all its subfolders and hidden files, after showing the plan for approval. The fresh backup uses the configured copy verification settings and ignores profile exclusions and scan depth. If the target name already exists, use the regular Compare workflow. The original and backup parent folders must be separate, non-overlapping locations.

## Comparison and exclusions

| Mode | Behavior |
| --- | --- |
| Fast | Compares paths, types, sizes, and UTC modification times without reading file contents. |
| Smart | Hashes same-size pairs with timestamp differences and allows content confirmation for rename candidates. Selected entries can be verified from the results. |
| Strict | Hashes both files for matching same-size pairs. A size mismatch already establishes a difference. |

**Probably identical** means the size and timestamp matched within the configured tolerance. **Content identical** means the SHA-256 digests matched during the comparison. Verification detects changes observed while reading or revalidating files. Fast mode cannot recognize a change that leaves the observed metadata intact.

**Partial** totals cover discovered entries only. Unscanned or failed branches propagate an incomplete state. Expanding an unscanned folder compares its immediate contents. The context menu can extend the discovered boundary by one level, rescan a selection, compare recursively, or exclude a path. Exclusion rules apply to both sides. Examples include '*.tmp', '**/node_modules/**', and 'Temp/**'. A leading slash denotes one exact relative path, such as '/Pictures/cache'. The context menu creates exact rules. The editor tests a rule against a relative file or folder path. Hidden and system exclusions are optional. There are no default broad user exclusions. Proven CopyKeel artifacts are excluded. Unknown reserved names are reported as conflicts.

Comparison results, selections, and hashes live in memory. A new application session starts with fresh enumeration. On-demand refresh verifies the current sides and discards stale descendants at its scan boundary. Directory timestamps are never used to infer descendant changes. The scanner records directory identities from directory handles and checks them during guarded verification and execution. Fast mode still observes file metadata. A same-size, same-timestamp edit or substitution can escape Fast comparison, so use SHA-256 when content equality matters.

## File safety and recovery

- Comparison and integrity actions are read-only. Backup-only files stay in place. Each backup plan is immutable, uses selection from one comparison revision, and requires confirmation.
- CopyKeel pins the approved volume, roots, and parent directories during mutation. Planned children use the actual identity returned by directory creation. Replaced ordinary directories, reparse points, overlapping roots, and unsafe names block writes. Installs use non-overwriting, handle-relative renames.
- Incoming bytes go into a unique temporary file. Source stability and transfer length are mandatory checks. **Size** also inspects the staged file length. **SHA-256** independently rereads the staged file and verifies its digest against the source bytes before committing. Basic and Size replacements calculate a SHA-256 recovery digest during the original transfer. Basic and Size copies to unused names without alternate streams skip hashing. When copying alternate streams, CopyKeel checks their digests independently and records one digest covering the stream names and contents for recovery. CopyKeel applies supported metadata and flushes the staging file before changing the destination name.
- For replacements, the previous backup moves to an owned rollback name or its version directory once the staging file is ready. A separate rename installs the new file. An interruption between those renames can briefly leave the final name absent. Recovery restores the identified old file when the final name is free, or retains it if another file occupies the name. It never resumes an old plan.
- Recovery automatically runs at startup. Bounded active records distinguish staging, preparation, and confirmed installation. Recovery checks identity, file length, and metadata. When a digest is recorded, it independently hashes the installed file before deciding whether rollback cleanup is safe. Recovery restores an identified previous backup into a vacant destination even if a separate temporary artifact still needs inspection. Confirmed installations with cleanup pending stay out of ordinary retries.
- Available space is checked before execution and during large copies. Plan estimates distinguish incoming bytes, permanent growth, and peak space for staging, allocation, concurrent writes, and a reserve. FAT32 files are limited to 4 GiB minus one byte. FAT32 and exFAT allow planned installs at unused names only. Replacements are blocked until recovery identity behavior is verified on those filesystems. [Windows file identity and file times](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/ns-fileapi-by_handle_file_information)
- Timestamps, ordinary attributes, file contents, and empty directories are preserved where the filesystem supports them. Copies to NTFS also preserve file alternate data streams, NTFS compression, and sparse storage. Sparse files still use their logical size for space checks. Comparison and file selection use the main contents and ordinary metadata. A stream-only edit can therefore leave a file marked unchanged.
- New files inherit destination permissions and ownership. Copying an EFS-encrypted file or replacing an encrypted backup requires an EFS-encrypted destination folder. CopyKeel checks that the temporary file inherited encryption before writing data. The destination's EFS settings determine who can decrypt the copy. Hard-linked names are copied as independent files and reported as warnings. CopyKeel blocks replacement of a multiply linked backup and requires version preservation before replacing a backup with named NTFS streams. FAT32 and exFAT copies report which detected properties the destination cannot store.
- Dry run checks current plan, identity, space, and known replacement constraints without creating probe files. Later permission changes, locks, and device errors can still prevent a write.
- Cancellation is cooperative. A blocked Windows storage request may delay it. File flushes and same-volume renames reduce interruption risk. Device firmware, write caching, power loss, and filesystem damage still affect durability.

### Review interrupted changes

Open **Tools → Review interrupted changes** after reconnecting the expected volume. Select a record to see the affected path, expected volume, stage, reason, and recorded and observed file evidence. **Open directory in Explorer** opens the confirmed backup directory. Refresh the review after changing files.

**Retry automatic recovery** repeats the checked recovery procedure. On NTFS, **Preserve conflicts** moves the displayed files to separate, unused names in the affected backup directory. **Restore previous backup** is available when the original destination name is vacant and the previous file matches the recorded evidence. If an unexpected file occupies that name, preserve it first. CopyKeel records the intended move before renaming and checks its outcome when review resumes.

Every repair requires confirmation. **Resolve record** removes only the active record once the relevant files are accounted for. Preserved files stay on disk. Unreadable records, a replaced directory, an unavailable volume, or missing evidence can still require manual inspection. FAT32 and exFAT replacement restrictions remain in effect.

### Previous versions

Enable **Preserve previous backup versions** in **Settings** and save a profile. The default is off. CopyKeel prefers a sibling '.CopyKeel\Versions' directory on the backup volume, with an in-backup fallback when permissions prevent that location. Versions include a profile ID, path digest, UTC time, and restorable relative path. **Browse saved versions** can restore to the bound backup, export a copy, or remove an explicitly selected version after confirmation. Restoring over an existing backup preserves the current file as another version.

Versions consume storage for as long as they are kept. CopyKeel never automatically purges versions. A vault with an older or unrecognized ownership marker remains in place and requires inspection before reuse. Writable version storage is not ransomware-proof.

## Progress and ETA

Discovery and comparison show exact discovered and compared counts with unknown total work. The backup heading stays steady through setup, copying, verification, and commit. A separate line shows the approximate remaining time and updates at most every five seconds of active work. It recalculates when the measured pace changes substantially. Expand **Progress details** for live file totals, the current path, pending work, byte counts, write and committed backup rates, and elapsed and paused times. The panel refreshes approximately eight times a second and maintains a fixed height. Transferred bytes can exceed planned main-file bytes after retries or when copying alternate streams. Sparse holes advance file progress without adding to bytes written.

ETA estimates setup, data movement, verification reads, metadata, flushes, prior-file handling, commits, durable recovery-record cleanup, and directory work separately. Eight non-overlapping size buckets cover empty files through files above 1 GiB. When a size class has little history, transfer time is estimated as fixed per-file overhead plus bytes multiplied by an observed cost per byte. Overall completed-file timings calibrate that estimate for waiting files, separately for new and replacement files. Sustained speeds from comparable files also adjust the forecast for files waiting to copy. Live measurements account for partially transferred files, sparse files, and the longest remaining file under parallel copying. A time-weighted average and a rolling robust sample window adapt to measured changes. Intentional pauses are excluded from active time. The progress bar uses weighted completed work and stays below 100% until finalization ends. No historical ETA data is persisted.

Copy and verification readings are modeled separately. Transfer counters measure bytes accepted by Windows. Flush and commit are separate work, and storage firmware controls persistence. A pause request remains active time until all participating workers acknowledge it or finish. Timing freezes at the terminal outcome.

## Development and distribution

Use the .NET 10 SDK on Windows x64. Build from the repository root.

~~~powershell
dotnet build CopyKeel.slnx -c Debug
dotnet build CopyKeel.slnx -c Release
dotnet test CopyKeel.slnx -c Release

dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained false -o artifacts/CopyKeel-win-x64-framework
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true -o artifacts/CopyKeel-win-x64
~~~

Run 'CopyKeel.exe' from the output folder. The framework-dependent build requires the .NET 10 Windows Desktop Runtime. Keep the complete output folder with either executable. The application runs as the current user and ships with long-path and per-monitor DPI manifests. Microsoft ties supported Windows 10 and 11 editions to the .NET and Windows servicing lifecycles. [Microsoft .NET support on Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions)

Debug and Release builds, WPF command binding, and filesystem tests were exercised on Windows 10 22H2 x64 on NTFS. FAT32 and exFAT device execution, physical USB removal, Windows 11, and hardware power-loss recovery still need device testing. CopyKeel targets directly mounted local drive paths. Network shares, junctions, symbolic links, substituted drives, and mounted subdirectory aliases are excluded from backup roots and traversal. A single huge directory needs memory for its two immediate listings and can delay first results; tree navigation creates rows only for the active page.

| Project | Responsibility |
| --- | --- |
| CopyKeel.App | WPF views, commands, view models, themes, and review dialogs |
| CopyKeel.Core | Comparison, compact sessions, selection, plans, progress, and ETA |
| CopyKeel.Infrastructure | Windows paths and storage, staged copy, version and recovery records, settings, and reports |
| CopyKeel.Tests | xUnit unit, isolated NTFS integration, ETA, and desktop smoke tests |
| CopyKeel.Benchmarks | Synthetic workloads, explicitly generated disk workloads, and ETA simulations |

Small JSON settings and profiles, current recovery records, and rotated diagnostics live in '%LOCALAPPDATA%\CopyKeel'. Comparison inventories and completed operation reports are never written there. Profile deletion leaves backup data and versions on disk.

## Benchmarks

~~~powershell
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 100000 --shape deep
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape mixed
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape wide --changed 10
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000 --real --payload-kib 2 --large-mib 64 --copy
~~~

Only '--real' generates a physical dataset. It creates and removes its own temporary directories. '--copy' runs a SHA-256 verified backup into that fixture. The benchmark reports comparison throughput, first-page projection, filtering, selection, process peak memory, allocation, cancellation, progress-counter overhead, and a WPF dispatcher heartbeat. The heartbeat is a dispatch-latency measure. It uses no rendering or human input. The ETA simulation reports warm-up, stabilization after a sustained slowdown, midpoint error, and range coverage.

One Release run on the development machine produced the following results. Mixed and wide rows are synthetic. Peak memory includes the initial scan, filtering, and a second scan cancelled at first results.

| Workload | Comparison | First result sample | Process peak |
| --- | ---: | ---: | ---: |
| 10,000 mixed | 0.06 s | 28 ms | 44 MiB |
| 100,000 mixed | 0.23 s | 28 ms | 68 MiB |
| 1,000,000 mixed | 1.20 s | 30 ms | 219 MiB |
| 1,000,000 wide | 1.64 s | 1.51 s | 568 MiB |
| 10,000 files on NTFS | 0.09 s | 30 ms | 63 MiB |

The NTFS fixture installed 2,001 files and 69.2 MB in 29.76 seconds with SHA-256 and zero copy errors. The simulated cache slowdown stabilized in 6.7 seconds. Median absolute ETA midpoint error was 0.6%, with 87.8% of sampled outcomes inside the displayed range. These figures describe the measured fixtures. Hardware, size distributions, cache behavior, and contention affect other workloads.

Regression targets on the same development machine are under 3 seconds and 350 MiB peak for the million-entry mixed scenario, first-page projection under 500 ms on that shape, and no premature 100% progress. The deterministic slowdown trace targets a midpoint within 20% of the known remainder for three consecutive samples within 15 simulated seconds of the slowdown.

The review added a separate deterministic in-flight slowdown trace. After 24 fast files, a large file drops from 500 MB/s to 80 MB/s. The baseline still underestimated time remaining by 83.6% ten seconds after the slowdown. The revised estimator stabilized in five simulated seconds, with 0.4% error at ten seconds and 95.9% range coverage across sampled results. These errors are for the defined trace.

The safety review also reran the copy fixture against the baseline and instrumented build on the same NTFS host. The matching 2,001-file SHA-256 run took 30.04 seconds before and 44.60–51.10 seconds in two runs with stronger recovery evidence. Recovery record writes took 21.18–23.23 worker seconds and cleanup took 12.55–15.37 worker seconds. Parent, volume, and space validation took 1.88–2.08 worker seconds. The reviewed copy path reuses the pinned parent during a file's commit and avoids re-querying allocation geometry for free-space checks. The extra durable recovery work remains enabled.

| Generated NTFS copy fixture | Verification | Workers | Versions | Wall time |
| --- | --- | ---: | --- | ---: |
| 100 new empty files | Basic | 1 | Off | 1.99 s |
| 100 small replacements | Size | 1 | On | 3.64 s |
| 100 small replacements | SHA-256 | 1 | Off | 2.25 s |
| 100 small replacements | SHA-256 | 4 | Off | 1.39 s |
| One new 256 MiB file | SHA-256 | 1 | Off | 0.71 s |

Use '--copy-kind new', '--copy-kind replace', or '--copy-kind mixed' with '--verification basic', '--verification size', or '--verification sha256'. '--versions' enables preservation and '--workers' sets copying concurrency. Benchmarks retain sequential copying as the default. Worker durations can overlap when measured with multiple workers.

The recovery digest change was measured separately with one generated 512 MiB NTFS replacement and one worker. Three runs per mode alternated before and after builds. Median transfer time went from 423 to 655 ms in Basic mode and 847 to 1,006 ms in Size mode. Median whole-copy time went from 0.66 to 0.86 s in Basic and 1.65 to 1.74 s in Size. Individual measurements varied with storage and caching. Basic performed no staged verification reads, and Size checked staged length only.

## Disposable-device checklist

- Create separate original and backup fixture folders on disposable storage. Keep a known-good copy elsewhere and record expected hashes for representative files.
- On NTFS, run a dry run followed by Basic, Size, and SHA-256 copies. Check empty directories, Unicode and long names, mixed sizes, destination-only files, and rejection of a directory swapped after comparison.
- With version preservation on, replace a fixture file, browse and export the old version, then restore it to the backup. Compare hashes and verify that the original stayed intact.
- On a prepared exFAT and FAT32 device, test new-file copies, timestamp rounding, and conservative rejection of unsupported replacement behavior. For FAT32, dry-run a fixture above the 4 GiB minus one byte limit.
- With CopyKeel idle, change a disposable drive's letter. Reopen the profile, check that it resolves to the same volume, and verify that a different device at the previous letter is rejected.
- During a large copy, pause and resume, then cancel. Check acknowledged pause timing, intact previous backups, and the session report. Repeat with mixed empty, small, and large fixtures.
- Disconnect only a disposable backup drive during a copy. Reconnect it, review the recovery record, and check the final and previous contents. Repeat recovery to confirm idempotence.
