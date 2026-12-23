# CopyKeel

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/branding/header-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/branding/header-light.png">
  <img alt="CopyKeel by KeelMatrix — Safe passage for your files. Manual backup and restore for Windows." src="docs/branding/header-light.png">
</picture>

CopyKeel is a Windows x64 desktop application for manual backups and selective restores. The backup contains ordinary files and folders. Open it in Explorer without CopyKeel.

## Back up files

1. Choose existing **From · Original folder** and **To · Backup folder** locations. Browse, type, or drop a folder. Hover over a path for the full location and over the drive details for the volume ID and serial number. CopyKeel checks for missing, inaccessible and overlapping folders. Backup commands never write to the original. To recover files, use [Restore from backup](#restore-from-backup).
2. Choose a comparison mode, scan depth and exclusions. **Unlimited** checks all included folders. With a depth of two, CopyKeel lists a folder such as `Photos\Trips` but leaves its contents unchecked.
3. Choose **Compare** (Ctrl+Enter). The banner describes the result. **Show issues** lists items needing a decision. Other eligible files can still be backed up. Green applies to the checked scope only. Yellow can mean changes, partial results or a required rescan. Red means an error or a decision needs attention.
4. **Check** the changes you want. Highlighting a row alone does not include it. New and ordinary modified entries start checked. Use **Dry run** to validate the selection without writing to the backup.
5. Choose **Review and copy** (Ctrl+Shift+Enter). Check both paths, new files, replacements, folders, incoming data, peak space, available space, verification and version settings. Reviewed conflicts count toward total replacements. Only explicit approval starts copying.
6. Read **Session report**. Select an issue for its path, guidance and original technical message. **Export** writes only the active tab to a new CSV, JSON or tab-separated text file. Comparison exports cover the full discovered comparison, including filtered-out rows. A CSV run report identifies dry runs separately from actual copies.

When free space is short, review shows required and available space and disables copying. Dry runs and execution independently check the current free space. After copying, compare again before making another plan. Checking a folder or verifying a file cannot refresh the whole backup. **Retry unfinished changes** requires a matching comparison and original plan settings. It opens a fresh approval for eligible failed, skipped or unfinished operations. Installed items, unfinished cleanup and incomplete folder metadata stay out of retries. When recovery is required, review the interruption first.

### Finding and selecting changes

- Search paths with Ctrl+F. A search or status filter shows a flat list. Clear both with the clear button or Escape in search. Use **Columns** to show extra timestamps, scan or verification information. Alt+Page Up and Alt+Page Down move between pages.
- Space toggles highlighted rows. Enter opens a folder in the tree or reviews a problem. Right-click a row to verify, rescan, exclude or open its location in Explorer. A missing item or a link opens the nearest folder CopyKeel can safely identify.
- Checking a folder includes eligible **discovered** descendants, even on other pages or behind a filter. A dash indicates a partial selection. CopyKeel creates any missing parents needed by checked items. **Create empty** means the contents are still unscanned. Highlight the folder and use **Scan and select** to include its contents.
- **Checks** distinguishes matching entries across pages from highlighted rows and their discovered subtrees. Filtering does not uncheck hidden items. Look at the all-pages totals before approving.
- For a newer or ambiguous backup, choose **Review** to compare sizes, dates and verification evidence. **Select original** includes a replacement for approval. To keep the backup copy, leave the change unchecked. Bulk review lists the individual affected paths.

### Custom folder icons

Windows folder icons use a `desktop.ini` settings file, an icon resource such as an `.ico` image, and special folder attributes. CopyKeel includes these files in fresh backups and ordinary comparisons by default. If a customization refers to an image inside the selected source, its backup or restore copy uses a relative path so that the icon can still work when the original drive is disconnected or a drive letter changes. Other settings, the file's encoding and the original file are preserved. CopyKeel verifies the resulting settings with SHA-256, even if Basic or Size copy verification is selected. Subsequent comparisons recognize the portable settings as matching.

If an existing backup has matching settings but lacks the Windows attributes used to display the icon, compare again and approve the proposed folder icon repair. The repair retains the existing settings file and its contents. CopyKeel asks Explorer to refresh the customized folders after the operation.

Folder icon settings use the ordinary copy and repair workflow so the containing folder receives the required attributes. Rename-aware backup analysis leaves `desktop.ini` out of file move proposals.

Keep the referenced icon images inside the selected source and include them in the backup for independent, portable icons. Explicit exclusions, including Hidden or System, and limited or unchecked selections can leave these images or their settings out. References to resources outside the selected folders, such as Windows system icons or an image stored elsewhere on the computer, stay as written. Review warns about external or missing dependencies. CopyKeel handles active Windows folder customizations in settings files up to 256 KiB and copies unsupported settings files according to the ordinary file rules. See [Windows folder customization](https://learn.microsoft.com/en-us/windows/win32/shell/how-to-customize-folders-with-desktop-ini).

### Profiles and settings

Use **Save as new profile** to keep a separate setup or **Update current profile** to save edits to the selected profile. **Use folders without profile** retains the paths and switches to manual setup. Comparing a different pair also switches to manual setup and leaves the saved profile and its versions intact. Version preservation for that pair requires a saved profile.

Use **Rebind backup location** to change just the saved destination. Enter a different location or pick one even when the old drive is unavailable. Check the old and new folder and drive details before confirming. Other edits stay unsaved. If saving, importing or deleting a profile fails, the saved list, active selection and current edits stay in place.

CopyKeel identifies a backup drive by volume ID, serial number and filesystem. It follows an unambiguous drive-letter change and asks before rebinding a profile. **Compare all** checks saved profiles sequentially. If the active profile has unsaved changes, cancel to save them first or confirm using the saved setup. The profile results identify the one detailed comparison kept in memory. Its saved settings and resolved folders are loaded together.

In **Settings**, theme and page size are application preferences. Comparison and copy settings affect the current setup. **Apply** keeps the dialog open. Update the profile to reuse edited settings later. Saving unchanged settings or exclusions retains the results. Advanced options cover timestamp tolerance, workers and retries.

**Tools** includes **Restore from backup…**, full-depth SHA-256 comparison, duplicate detection, renamed and moved file analysis, saved versions and recovery.

### Reuse renamed and moved files

If you rename `Photos\2010\IMG_0123.jpg` to `Photos\Trips\Paris.jpg` in the original, a normal comparison shows a new file and a backup-only file. CopyKeel can reuse the existing backup file without writing another copy of its contents.

1. Compare the folders. Choose **Find moves…** above the results when available, or **Tools → Find renamed or moved files…**.
2. Choose **Check with SHA-256**. Size-only analysis is read-only and cannot authorize a move. SHA-256 checks equal-sized new and backup-only files on both sides.
3. Check the verified matches you want to move. Matching content suggests a possible rename. Review both paths before choosing. **Other matches and issues** explains ambiguous or unsuitable candidates.
4. Choose **Review selected moves…**. The approval lists the previous and new backup names, files to move, folders to create, data to reuse and required space. **Move selected files** starts only that approved plan. Neither highlighting a match nor checking other backup results authorizes these moves.
5. The old backup name disappears when the file moves to the new one. Original files, existing destination items and unchecked files stay untouched. Old folders remain in place, even when empty. Relative directory structure is preserved. Compare again, then use **Review and copy** for remaining changes.

Moves are supported for one-to-one, scanned ordinary files on NTFS backup volumes with matching main contents, modification times, attributes and additional data streams. Files with multiple hard links, encryption, special paths, conflicting names, differing file details or ambiguous matches remain available for ordinary copying where supported. Case-only renames and automatic whole-folder deletion are outside this workflow. FAT32 and exFAT retain ordinary new-file copying. Limited-depth and excluded entries are not silently scanned. Analysis retains at most 10,000 matching groups and reports omissions.

The move keeps the existing backup file's ID, contents, permissions, ownership and file details. NTFS can adjust creation time at a recently used destination name, which is reported if detected. The new folder's creation and metadata use the existing approved directory-creation rules. Version preservation does not create an additional version of a file being moved. CopyKeel revalidates both pinned files, their parent directories, their SHA-256 digests and any matching additional data streams before using one non-overwriting, same-volume rename. Existing file data needs no new storage allocation. Verification still reads both files during analysis and execution, so elapsed time depends on storage speed and caching.

Interrupted moves record both names before changing them. Automatic recovery only identifies the verified file at one of those names and keeps it there. It never resumes a move or removes an unrelated item. If the file or folders changed, check **Tools → Review interrupted changes** before continuing. Session reports summarize completed moves and show both backup names for affected issues. Exports list both names and the result for every planned move, including cumulative results across retries.

### Links and fresh backups

CopyKeel copies supported Windows and WSL symbolic links themselves to NTFS. Links keep their target paths, which may lead outside the backup or require Linux. **Matching link** means the links match. It says nothing about their target contents. Junctions and unsupported placeholders in the original still require review. Extra links in the backup stay in place.

**Resolve link** means a backup file, folder or different supported link already uses the name. Review the listed paths. **Keep both and copy** saves each existing item beside the new link. **Delete old items…** requires a separate confirmation. It permanently removes the listed items and their contents only after the links are installed and verified, even with version preservation on. CopyKeel never follows links inside old folders during removal. Interrupted cleanup can leave data under the saved name. The installed link stays in place. Retrying a failed install requires a new decision about deleting the old item.

For a new copy of one item, choose **Tools → Fresh backup of a file or folder**. Choose the original and an existing, separate backup parent. Check the exact resulting path. The name must be unused. CopyKeel includes the entire item, including hidden files, ignoring depth and exclusions. The configured copy verification still applies. If preparation fails, correct the paths in the same form.

## Restore from backup

Use **Tools → Restore from backup…** to recover files from an ordinary folder. You can use a new computer and a backup drive alone. You do not need a profile, catalog or earlier installation of CopyKeel.

1. Set **From · Backup folder** to the folder holding your copies. Set **To · Restore folder** to the corresponding folder on this computer. Browse, type or drop either folder. Restore copies the contents, so choose matching levels such as `E:\Photos` and `D:\Photos`.
2. Leave **Restore missing items** and **Unlimited** selected. Choose **Find missing items**. CopyKeel looks through the backup, automatically checks missing files and folders, and keeps existing files without reading their contents. It skips the contents of destination-only folders. Backup exclusions, including hidden and system filters, do not apply.
3. Check the missing paths and the totals across all pages. **Dry run** checks the plan without writing files. Choose **Review and restore…** to see both locations, new files, folders, replacements, incoming bytes, peak space and available space. **Restore** starts the approved work.
4. Pause, resume or cancel as needed. Completed files stay in place. The report shows transferred data, verified files and any failures. **Retry unfinished items…** prepares a new approval for eligible work. Check **View issues…** or scan again for changed items. Export the report before closing or starting another scan if you want to keep it.

**Example — 37 missing photos in a large collection.** Scan the whole backup with the default mode. If 37 photos are missing and all their folders still exist, the plan should show 37 missing files, zero new folders and zero replacements. The transfer writes only those photos. An existing photo stays untouched even if it is smaller, older, newer or damaged. Missing-only discovery cannot detect corruption or distinguish an accidental deletion from an intentional one.

**Recover everything or just one folder.** For a new computer, select an empty destination or choose **New folder…** and confirm its name under an existing parent. The app never silently recreates a missing original path. To recover just part of the collection, use **Clear checks**, choose **All items**, then check the folder or files you want. Required parents are created automatically. Checking a folder includes eligible discovered descendants. A dash indicates a partial selection. Highlighting alone never checks a file.

**Using a profile.** Selecting a saved profile resolves the backup by volume, even after a drive-letter change. Its original path is a suggestion. Check the current restore drive and folder before confirming, because a drive letter can be reassigned. If the original drive is missing, pick another destination. Restore never updates the profile. Main-window edits stay in place. Starting a restore clears a main comparison that overlaps its destination.

### Reviewing and replacing files

- **Review all items** compares existing regular files by SHA-256. This can take much longer on a large drive. Missing items start checked. Existing files start unchecked. Matching contents refer to the main file data.
- Filter by **Review differences** or select individual **Review…** buttons. Highlight multiple files with Ctrl or Shift to review them together. Check the paths, sizes, dates, newer side and verification evidence. **Keep existing file** is the default. **Replace with backup file** selects a replacement for the final review. Unchecking it withdraws approval. The final **Restore** button requires a separate confirmation for replacements. Replacement discards the current destination contents after a successful install. Restore never saves them to the backup's version vault.
- Search with Ctrl+F. Search and filters show a flat list. **Clear** returns to the tree. Filters and pages can hide checked items. **Check all missing** applies across pages and filters. Space toggles highlighted eligible items. Alt+Page Up and Alt+Page Down move between pages.
- A depth of 1 lists top-level items and leaves the contents of folders unchecked. Expand a folder in the tree to see one more level. **Scan folder** discovers its whole subtree. **Rescan** rechecks highlighted items. Unscanned missing folders cannot silently enter the plan as empty folders. A partially checked parent can be created for a specific discovered child. Look for unchecked or blocked items before assuming recovery is complete.

### Restore safeguards and limits

The backup source is read-only. Ordinary backup commands retain original-folder protection. Only an explicit restore authorizes copying into a chosen original folder. Restore refuses overlapping roots, unsafe redirections, known backup destinations and CopyKeel-managed storage. It never removes destination-only items. It restores ordinary files and directories. For links, placeholders and conflicting file/folder types, use ordinary files in the backup or choose a separate destination. Identified internal artifacts stay out of the plan. Uncertain reserved transaction names are blocked for review. Similar ordinary names such as `.copykeel-tmp-notes` remain eligible.

The plan pins source and destination identities and checks available space. Planning may also hash a selected missing source file when change times are coarse, unavailable or very recent. Restore independently checks staged data against the backup transfer with SHA-256. A new file is installed only if its name is still free. Reviewed replacements recheck both digests and identities. Changes can require another scan. Restore applies metadata to new folders and leaves existing folder settings alone. Windows can update a folder's timestamps when items are added.

The filesystem limits below still apply. FAT32 and exFAT destinations allow new items only. On NTFS, an existing file with multiple hard links or extra streams cannot be replaced by Restore. Use another folder to keep both copies. For interrupted work, reconnect the restore drive and use **Tools → Review interrupted changes**. Recovery checks the approved destination and its recorded files. It can work without the source drive and never resumes an old plan.

## Comparison and exclusions

| Mode | Behavior |
| --- | --- |
| Fast | Compares paths, types, sizes, and UTC modification times without reading file contents. |
| Smart | Hashes same-size pairs with timestamp differences and allows content confirmation for rename candidates. Selected entries can be verified from the results. |
| Strict | Hashes both files for matching same-size pairs. A size mismatch already establishes a difference. |

**Probably identical** means the size and timestamp matched within the configured tolerance. **Content identical** means the SHA-256 digests matched during the comparison. **Sizes differ** establishes a difference without claiming any hash was calculated. Verifying a folder checks each eligible same-size pair once per scan. Rescanning files in one directory shares its listing. Verification detects changes observed while reading or revalidating files. Fast mode cannot recognize a change that leaves the observed metadata intact.

**Partial** totals cover discovered entries only. Unscanned or failed branches propagate an incomplete state. Expanding an unscanned folder compares its immediate contents. The context menu can extend the discovered boundary by one level, rescan a selection, compare recursively, or exclude a path. Exclusion rules apply to both sides. Examples include '*.tmp', '**/node_modules/**', and 'Temp/**'. A leading slash denotes one exact relative path, such as '/Pictures/cache'. The context menu creates exact rules. A multi-item exclusion counts a selected folder and its descendants as one path. CopyKeel validates all selected paths and the 512-rule limit before changing any rows. The editor tests a rule against a relative file or folder path. Hidden and system exclusions are optional. There are no default broad user exclusions. Proven CopyKeel artifacts are excluded. Unknown reserved names are reported as conflicts.

Comparison results, selections, and hashes live in memory. A new application session starts with fresh enumeration. On-demand refresh verifies the current sides and discards stale descendants at its scan boundary. Rescanning a file preserves checked and unchecked choices on unchanged siblings when a folder timestamp changes. Replacing a folder invalidates its old children. Directory timestamps are never used to infer descendant changes. The scanner records directory identities from directory handles and checks them during guarded verification and execution. Fast mode still observes file metadata. A same-size, same-timestamp edit or substitution can escape Fast comparison, so use SHA-256 when content equality matters.

Cancelling verification of an individual file clears its approval and removes it from the plan. Verify it again to finish checking it. Other checked files can still be copied. For a regular file pair blocked only by the FAT32 or exFAT replacement restriction, **Verify highlighted contents** can confirm a match without writing. A difference still cannot be replaced on those filesystems.

## File safety and recovery

- Comparison and integrity actions are read-only. Backup-only files stay in place during ordinary copying. Explicitly approved moves only change the matching backup names. Each backup plan is immutable, uses selection from one comparison revision, and requires confirmation.
- CopyKeel pins the approved volume, roots, and parent directories during mutation. Planned children use the actual identity returned by directory creation. Replaced ordinary directories, reparse points, overlapping roots, and unsafe names block writes. Installs use non-overwriting, handle-relative renames.
- Incoming bytes go into a unique temporary file. Source stability and transfer length are mandatory checks. **Size** also inspects the staged file length. **SHA-256** independently rereads the staged file and verifies its digest against the source bytes before committing. Basic and Size replacements calculate a SHA-256 recovery digest during the original transfer. Basic and Size copies to unused names without alternate streams ordinarily skip hashing. Portable folder icon settings bind the original and resulting digests to the plan and verify the staged contents against the resulting digest. When copying alternate streams, CopyKeel checks their digests independently and records one digest covering the stream names and contents for recovery. CopyKeel applies supported metadata and flushes the staging file before changing the destination name.
- When comparison hashes a pair of files and finds different main contents, CopyKeel retains both SHA-256 digests for that replacement in memory. The immutable plan and its retries use the same evidence. CopyKeel checks the old backup through the handle held for replacement and checks the original using its transfer hash. A same-size edit that kept the timestamp stops the replacement and requires a new comparison. Equal file pairs retain only their match status, with evidence also retained for pending folder icon attribute repairs. Fast comparisons without a content check retain their metadata-only behavior.
- For replacements, the previous backup moves to an owned rollback name or its version directory once the staging file is ready. A separate rename installs the new file. An interruption between those renames can briefly leave the final name absent. Recovery restores the identified old file when the final name is free, or retains it if another file occupies the name. It never resumes an old plan.
- Recovery automatically runs at startup. Bounded active records distinguish staging, preparation, and confirmed installation. Recovery checks identity, file length, and metadata. When a digest is recorded, it independently hashes the installed file before deciding whether rollback cleanup is safe. Recovery restores an identified previous backup into a vacant destination even if a separate temporary artifact still needs inspection. Confirmed installations with cleanup pending stay out of ordinary retries. On NTFS, an interrupted versioned replacement can inherit the old name’s creation time. Recovery recognizes that exact recorded time only when the saved version is identified and retained and the new file passes the file ID, metadata and digest checks.
- Available space is checked before execution and during large copies. Plan estimates distinguish incoming bytes, permanent growth, and peak space for staging, allocation, concurrent writes, and a reserve. FAT32 files are limited to 4 GiB minus one byte. FAT32 and exFAT allow planned installs at unused names only. Replacements are blocked until recovery identity behavior is verified on those filesystems. [Windows file identity and file times](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/ns-fileapi-by_handle_file_information)
- Timestamps, ordinary attributes, file contents, and empty directories are preserved where the filesystem supports them. Copies to NTFS also preserve file alternate data streams, NTFS compression, and sparse storage. Sparse files still use their logical size for space checks. Comparison and file selection use the main contents and ordinary metadata. A stream-only edit can therefore leave a file marked unchanged.
- New files inherit destination permissions and ownership. Copying an EFS-encrypted file or replacing an encrypted backup requires an EFS-encrypted destination folder. CopyKeel checks that the temporary file inherited encryption before writing data. The destination's EFS settings determine who can decrypt the copy. Hard-linked names are copied as independent files and reported as warnings. CopyKeel blocks replacement of a multiply linked backup and requires version preservation before replacing a backup with named NTFS streams. FAT32 and exFAT copies report which detected properties the destination cannot store.
- Dry run checks current plan, identity, space, and known replacement constraints without creating probe files. Later permission changes, locks, and device errors can still prevent a write.
- Cancellation is cooperative. A blocked Windows storage request may delay it. File flushes and same-volume renames reduce interruption risk. Device firmware, write caching, power loss, and filesystem damage still affect durability.

### Review interrupted changes

Open **Tools → Review interrupted changes** after reconnecting the expected destination volume. Select a record to see the affected path, expected volume, stage, reason, and recorded and observed file evidence. **Open directory in Explorer** opens the confirmed destination directory. Refresh the review after changing files.

**Retry automatic recovery** repeats the checked recovery procedure. On NTFS, **Preserve conflicts** moves the displayed files to separate, unused names in the affected destination directory. **Restore previous…** is available when the original destination name is vacant and the previous file matches the recorded evidence. If an unexpected file occupies that name, preserve it first. CopyKeel records the intended move before renaming and checks its outcome when review resumes.

For an interrupted backup move the review shows the previous and new names instead of staging and rollback files. Retry checks the evidence without changing either location. Mark resolved requires checking both locations and accounting for the moved file.

Every repair requires confirmation. **Mark resolved** removes only the active record once the relevant files are accounted for. Preserved files stay on disk. Unreadable records, a replaced directory, an unavailable volume, or missing evidence can still require manual inspection. FAT32 and exFAT replacement restrictions remain in effect.

### Previous versions

Enable **Preserve previous backup versions** in **Settings** and save a profile. The default is off. CopyKeel prefers a sibling '.CopyKeel\Versions' directory on the backup volume, with an in-backup fallback when permissions prevent that location. Versions include a profile ID, path digest, UTC time, and restorable relative path. In **Browse saved versions**, select a version before choosing **Restore to backup**, **Export** or **Delete version**. Review the saved time, exact destination and any replacement before proceeding. Restoring over an existing backup preserves the current file as another version.

The saved-version browser uses the bound backup drive and its verified vault even when the original is missing or disconnected. Export to an unused filename is available when CopyKeel can prove that the destination lies outside every protected original. A missing folder on a connected drive can still be checked through its existing parent folders. Reconnect a missing original drive if CopyKeel cannot establish separation. Restoring a saved version to its backup and deleting a saved version require the original and backup to be identified.

Versions consume storage for as long as they are kept. CopyKeel never automatically purges versions. A vault with an older or unrecognized ownership marker remains in place and requires inspection before reuse. Writable version storage is not ransomware-proof.

## Progress and ETA

Discovery shows discovered and compared counts. A dry run shows plan entries checked. During copying the main panel shows completed files, committed bytes, average throughput and remaining time. The heading stays steady during ordinary copy steps. Detailed counters and the current path update about eight times per second within a fixed area. Hover for the complete path.

Backups, restores, verified moves and saved version transfers show one rounded estimate, such as **About 25m remaining**. It appears after several measurements of active work. CopyKeel checks recent predicted finish times and updates the displayed time at most once every five active seconds. Brief slowdowns and routine recalculations leave the estimate visible. Sustained speed changes can take several updates to show in full. During a storage stall the panel shows what it is waiting for. During approved cleanup of a displaced folder it counts removed items because the amount of work is unknown without a preliminary scan.

Move progress counts verified files moved and bytes checked, with no file payload bytes written. The estimated work includes both main-file verification reads and the namespace and recovery work.

Pause waits for workers to reach safe boundaries. Escape requests cancellation. Closing during work asks before requesting cancellation and keeps the app open to show the outcome. Transferred bytes can exceed planned main-file bytes after retries or when copying alternate streams. Sparse holes advance file progress without adding to bytes written.

The estimate uses the approved plan and timings from the current operation. Eight size groups cover empty files through files above 1 GiB. CopyKeel separates the fixed cost of handling each file from the time spent transferring bytes. It retains separate copy and verification speeds across phase changes. Folder creation has its own timing and does not predict file speed. Recent groups of completed files help distinguish one unusually slow flush from a lasting slowdown, separately for new files and replacements. The estimate includes routine metadata, flush, version and recovery work. Removing a displaced folder counts toward active and elapsed time but does not affect ordinary file costs.

Live measurements account for partial transfers, sparse files and concurrent workers. Transfer counters measure bytes accepted by Windows. Flush and commit are separate work, and storage firmware controls persistence. The progress bar stays below 100% until finalization ends. A pause request remains active time until all participating workers acknowledge it or finish. Paused time is excluded. Timing freezes at the terminal outcome. No ETA history is saved.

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
| CopyKeel.Tests | xUnit unit, isolated NTFS integration, ETA, and desktop workflow and rendered layout tests |
| CopyKeel.Benchmarks | Synthetic workloads, explicitly generated disk workloads, and ETA simulations |

Small JSON settings and profiles, current recovery records, and rotated diagnostics live in '%LOCALAPPDATA%\CopyKeel'. Comparison inventories and completed operation reports are never written there. Profile deletion leaves backup data and versions on disk.

## Benchmarks

~~~powershell
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 100000 --shape deep
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape mixed
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 1000000 --shape wide
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 6000 --real --payload-kib 2 --large-mib 128 --copy
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 200 --real --copy --copy-kind verified --shape wide --changed 100 --payload-kib 256 --verification sha256
dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 200 --real --copy --copy-kind replace --changed 100 --payload-kib 2 --verification size --versions --workers 2
~~~

See [restore benchmark commands and measurements](tools/CopyKeel.Benchmarks/Restore.md) for million-entry discovery, selection, memory, dispatcher timing and verified physical restores.

For the separate live-window benchmark, see [measuring ambient animation costs](tools/CopyKeel.Benchmarks/Ambient.md). It records paired playback-on and playback-off runs, actual WPF drawing submissions, CPU time, allocations, memory and input queue delays.

Only '--real' generates a physical dataset. It creates and removes its own temporary directories. '--copy' runs a backup into that fixture and defaults to SHA-256 copy verification. The benchmark reports comparison throughput, first-page projection, filtering, selection, process peak memory, allocation, cancellation, progress-counter overhead, and a WPF dispatcher heartbeat. The heartbeat is a dispatch-latency measure. It uses no rendering or human input. The ETA simulations measure warm-up, adaptation to sustained slowdowns, changes in tiny-file sizes, jumps between copying and verification, and time without a displayed estimate. Midpoint error and range coverage describe the underlying forecast. The uncertainty range is only used for diagnostics.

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

At the end of the desktop review, the cache slowdown simulation still took 24.7 seconds to stabilize, above the 15-second target, with 5.9% median midpoint error. For the slowdown within a large file after 24 fast files, stabilization took 5 seconds, with 0.4% error at 10 seconds and 95.9% range coverage. Estimates for short physical copies can be less reliable.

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

Use '--copy-kind new', '--copy-kind replace', '--copy-kind verified' or '--copy-kind mixed' with '--verification basic', '--verification size', or '--verification sha256'. For verified replacements, use a positive '--payload-kib' value and omit '--large-mib'. This fixture changes one byte in each affected backup and uses Strict comparison. '--versions' enables preservation and '--workers' sets copying concurrency. Benchmarks retain sequential copying as the default. Worker durations can overlap when measured with multiple workers.

The recovery digest change was measured separately with one generated 512 MiB NTFS replacement and one worker. Three runs per mode alternated before and after builds. Median transfer time went from 423 to 655 ms in Basic mode and 847 to 1,006 ms in Size mode. Median whole-copy time went from 0.66 to 0.86 s in Basic and 1.65 to 1.74 s in Size. Individual measurements varied with storage and caching. Basic performed no staged verification reads, and Size checked staged length only.

## Disposable-device checklist

- Create separate original and backup fixture folders on disposable storage. Keep a known-good copy elsewhere and record expected hashes for representative files.
- On NTFS, run a dry run followed by Basic, Size, and SHA-256 copies. Check empty directories, Unicode and long names, mixed sizes, destination-only files, and rejection of a directory swapped after comparison.
- With version preservation on, replace a fixture file, browse and export the old version, then restore it to the backup. Compare hashes and verify that the original stayed intact.
- On a prepared exFAT and FAT32 device, test new-file copies, timestamp rounding, and conservative rejection of unsupported replacement behavior. For FAT32, dry-run a fixture above the 4 GiB minus one byte limit.
- With CopyKeel idle, change a disposable drive's letter. Reopen the profile, check that it resolves to the same volume, and verify that a different device at the previous letter is rejected.
- During a large copy, pause and resume, then cancel. Check acknowledged pause timing, intact previous backups, and the session report. Repeat with mixed empty, small, and large fixtures.
- Disconnect only a disposable backup drive during a copy. Reconnect it, review the recovery record, and check the final and previous contents. Repeat recovery to confirm idempotence.
