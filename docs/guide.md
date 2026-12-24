# CopyKeel user guide

[Overview](../README.md) · [Get started](#get-started) · [Backup](#back-up-files) · [Restore](#restore-from-backup) · [Comparison](#comparison-and-exclusions) · [Recovery](#review-interrupted-changes)

| What you want to do | Where to start |
| --- | --- |
| Update a backup or make the first copy into an empty folder | [Compare two folders](#back-up-files) |
| Copy one entire folder or file under its own name | [Fresh backup](#links-and-fresh-backups) |
| Get back deleted files without overwriting edits | [Restore missing items](#restore-from-backup) |
| Check existing files for damage | [Strict comparison](#comparison-and-exclusions) or [Review all items](#reviewing-and-replacing-files) |
| Save a setup for a removable drive | [Profiles and settings](#profiles-and-settings) |
| Avoid copying a file again after a rename | [Find moves](#reuse-renamed-and-moved-files) |
| Fix missing Explorer folder icons | [Custom folder icons](#custom-folder-icons) |
| Understand the time estimate | [Progress and ETA](#progress-and-eta) |
| Retrieve an older copy saved by a profile | [Previous versions](#previous-versions) |
| Respond to a disconnected drive or interrupted operation | [Review interrupted changes](#review-interrupted-changes) |

## Get started

CopyKeel is a **Windows 10/11 x64** desktop app built with .NET 10 and WPF. Use directly attached drives. **NTFS** is recommended for a backup you plan to update. FAT32 and exFAT destinations accept new items only.

### Download a Windows test build

1. Sign in to GitHub and open [Windows CI on main](https://github.com/KeelMatrix/CopyKeel/actions/workflows/ci.yml?query=branch%3Amain+event%3Apush).
2. Choose a successful **push** run for `main`. Under **Artifacts**, download **CopyKeel-win-x64**. The two `tests-` downloads contain test reports.
3. Extract the entire ZIP, then open `CopyKeel.exe` inside the extracted folder. The .NET runtime is included.

These are test builds from individual commits. They expire after 14 days. If no build is available, follow the source instructions below. GitHub’s **Code → Download ZIP** contains source files only.

### Build and run

Install the [.NET 10 SDK for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). Clone this repository or extract its source ZIP. In PowerShell, open the folder containing `CopyKeel.slnx` and run the following commands.

```powershell
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true -o artifacts/CopyKeel-win-x64
.\artifacts\CopyKeel-win-x64\CopyKeel.exe
```

To run this build on another Windows x64 PC, copy the **entire** `CopyKeel-win-x64` folder. It includes the runtime.

### Choose your folders

Network shares and redirected folder roots are unsupported. A copied symbolic link can still point outside the backup. See [link handling](#links-and-fresh-backups) and [filesystem limits](#storage-and-metadata-limits).

For a first backup, choose an empty destination at the same folder level as the original. For example, pair `C:\Pictures\Coast` with `E:\Photos\Coast`. You start each backup manually.

> [!IMPORTANT]
> [Previous versions](#previous-versions) are off by default. To keep older copies of files you replace, enable **Preserve previous backup versions** in **Settings** and save a profile before updating the backup.

## Back up files

1. Choose existing **From · Original folder** and **To · Backup folder** locations. Browse, type, or drop a folder. Hover over a path for the full location and over the drive details for the volume ID and serial number. CopyKeel checks for missing, inaccessible and overlapping folders. Backup commands never write to the original. To recover files, use [Restore from backup](#restore-from-backup).
2. Choose a comparison mode, scan depth and exclusions. **Unlimited** checks all included folders. With a depth of two, CopyKeel lists a folder such as `Photos\Trips` but leaves its contents unchecked.
3. Choose **Compare** (Ctrl+Enter). The banner describes the result. **Show issues** lists items needing a decision. Other eligible files can still be backed up. Green applies only to the items compared. Yellow can mean changes, partial results or a required rescan. Red means an error or a decision needs attention.
4. **Check** the changes you want. Highlighting a row alone does not include it. New and ordinary modified entries start checked. Use **Dry run** to validate the selection without writing to the backup.
5. Choose **Review and copy** (Ctrl+Shift+Enter). Check both paths, new files, replacements, folders, incoming data, peak space, available space, verification and version settings. Reviewed conflicts count toward total replacements. Choose **Copy now** to approve an ordinary backup.
6. Read **Session report**. Select an issue for its path, guidance and original technical message. **Export** writes only the active tab to a new CSV, JSON or tab-separated text file. Comparison exports cover the full discovered comparison, including filtered-out rows. A CSV run report identifies dry runs separately from actual copies.

When free space is short, review shows required and available space and disables copying. Dry runs and execution independently check the current free space. After copying, compare again before making another plan. Checking a folder or verifying a file cannot refresh the whole backup. **Retry unfinished changes** requires a matching comparison and original plan settings. It opens a fresh approval for eligible failed, skipped or unfinished operations. Installed items, unfinished cleanup and incomplete folder metadata stay out of retries. When recovery is required, review the interruption first.

### Read the report after a retry

Backup and restore reports count each planned item once across attempts. **Retry succeeded** means the retried items finished. Other items from the original plan can still need attention.

For example, if one file was locked and another changed after approval, a retry can finish the locked file. The changed file still needs a new comparison. Check **Session report** for backups or **View issues…** for restores. The exported report also includes outstanding issues. If cleanup is pending, [review interrupted changes](#review-interrupted-changes) before copying again.

### Finding and selecting changes

- Search paths with Ctrl+F. A search or status filter shows a flat list. Clear both with the clear button or Escape in search. Use **Columns** to show extra timestamps, scan or verification information. Alt+Page Up and Alt+Page Down move between pages.
- Space toggles highlighted rows. Enter opens a folder in the tree or reviews a problem. Right-click a row to verify, rescan, exclude or open its location in Explorer. A missing item or a link opens the nearest folder CopyKeel can safely identify.
- Checking a folder includes eligible **discovered** descendants, even on other pages or behind a filter. A dash indicates a partial selection. CopyKeel creates any missing parents needed by checked items. **Create empty** means the contents are still unscanned. Highlight the folder and use **Scan and select** to include its contents.
- **Checks** distinguishes matching entries across pages from highlighted rows and their discovered subtrees. Filtering does not uncheck hidden items. Look at the all-pages totals before approving.
- For a newer or ambiguous backup, choose **Review** to compare sizes, dates and verification evidence. **Select original** includes a replacement for approval. To keep the backup copy, leave the change unchecked. Bulk review lists the individual affected paths.

### Profiles and settings

Use **Save as new profile** to keep a separate setup or **Update current profile** to save edits to the selected profile. **Use folders without profile** retains the paths and switches to manual setup. Comparing a different pair also switches to manual setup and leaves the saved profile and its versions intact. Version preservation for that pair requires a saved profile.

Use **Rebind backup location** to change just the saved destination. Enter a different location or pick one even when the old drive is unavailable. Check the old and new folder and drive details before confirming. Other edits stay unsaved. If saving, importing or deleting a profile fails, the saved list, active selection and current edits stay in place.

CopyKeel identifies a backup drive by volume ID, serial number and filesystem. It follows an unambiguous drive-letter change and asks before rebinding a profile. **Compare all** checks saved profiles sequentially. If the active profile has unsaved changes, cancel to save them first or confirm using the saved setup. The profile results identify the one detailed comparison kept in memory. Its saved settings and resolved folders are loaded together.

In **Settings**, theme and page size are application preferences. Comparison and copy settings affect the current setup. **Apply** keeps the dialog open. Update the profile to reuse edited settings later. Saving unchanged settings or exclusions retains the results. Advanced options cover timestamp tolerance, workers and retries.

**Tools** includes **Restore from backup…**, full-depth SHA-256 comparison, duplicate detection, renamed and moved file analysis, saved versions and recovery.

### Links and fresh backups

CopyKeel copies supported Windows and WSL symbolic links themselves to NTFS. Links keep their target paths, which may lead outside the backup or require Linux. **Matching link** means the links match. It says nothing about their target contents. Junctions and unsupported placeholders in the original still require review. Extra links in the backup stay in place.

**Resolve link** means a backup file, folder or different supported link already uses the name. Review the listed paths. **Keep both and copy** saves each existing item beside the new link. **Delete old items…** requires a separate confirmation. It permanently removes the listed items and their contents only after the links are installed and verified, even with version preservation on. CopyKeel never follows links inside old folders during removal. Interrupted cleanup can leave data under the saved name. The installed link stays in place. Retrying a failed install requires a new decision about deleting the old item.

For a new copy of one item, choose **Tools → Fresh backup of a file or folder**. Choose the original and an existing, separate backup parent. Check the exact resulting path. The name must be unused. CopyKeel includes the entire item, including hidden files, ignoring depth and exclusions. The configured copy verification still applies. If preparation fails, correct the paths in the same form.

### Reuse renamed and moved files

If you rename `Photos\2010\IMG_0123.jpg` to `Photos\Trips\Paris.jpg` in the original, a normal comparison shows a new file and a backup-only file. CopyKeel can reuse the existing backup file without writing another copy of its contents.

1. Compare the folders. Choose **Find moves…** above the results when available, or **Tools → Find renamed or moved files…**.
2. Choose **Check with SHA-256**. Size-only analysis is read-only and cannot authorize a move. CopyKeel checks equal-sized candidates in the original and backup.
3. Check the verified matches you want to move. Matching content suggests a possible rename. Review both paths before choosing. **Other matches and issues** explains ambiguous or unsuitable candidates.
4. Choose **Review selected moves…**. The approval lists the previous and new backup names, files to move, folders to create, data to reuse and required space. **Move selected files** starts only that approved plan. Neither highlighting a match nor checking other backup results authorizes these moves.
5. The old backup name disappears when the file moves to the new one. Original files, existing destination items and unchecked files stay untouched. Old folders remain in place, even when empty. Relative directory structure is preserved. Compare again, then use **Review and copy** for remaining changes.

Moves are supported for one-to-one, scanned ordinary files on NTFS backup volumes with matching main contents, modification times, attributes and additional data streams. Files with multiple hard links, encryption, special paths, conflicting names, differing file details or ambiguous matches remain available for ordinary copying where supported. Case-only renames and automatic whole-folder deletion are outside this workflow. FAT32 and exFAT retain ordinary new-file copying. Limited-depth and excluded entries are not silently scanned. Analysis retains at most 10,000 matching groups and reports omissions.

The move keeps the existing backup file's ID, contents, permissions, ownership and file details. NTFS can adjust creation time at a recently used destination name, which is reported if detected. The new folder's creation and metadata use the existing approved directory-creation rules. Version preservation does not create an additional version of a file being moved. CopyKeel revalidates both pinned files, their parent directories, their SHA-256 digests and any matching additional data streams before using one non-overwriting, same-volume rename. Existing file data needs no new storage allocation. Verification still reads both files during analysis and execution, so elapsed time depends on storage speed and caching.

Interrupted moves record both names before changing them. Automatic recovery only identifies the verified file at one of those names and keeps it there. It never resumes a move or removes an unrelated item. If the file or folders changed, check **Tools → Review interrupted changes** before continuing. Session reports summarize completed moves and show both backup names for affected issues. Exports list both names and the result for every planned move, including cumulative results across retries.

### Custom folder icons

Windows folder icons use a `desktop.ini` settings file, an icon resource such as an `.ico` image, and special folder attributes. CopyKeel includes these files in fresh backups and ordinary comparisons by default. If a customization refers to an image inside the selected source, its backup or restore copy uses a relative path so that the icon can still work when the original drive is disconnected or a drive letter changes. Other settings, the file's encoding and the original file are preserved. CopyKeel verifies the resulting settings with SHA-256, even if Basic or Size copy verification is selected. Subsequent comparisons recognize the portable settings as matching.

If an existing backup has matching settings but lacks the Windows attributes used to display the icon, compare again and approve the proposed folder icon repair. The repair retains the existing settings file and its contents. CopyKeel asks Explorer to refresh the customized folders after the operation.

Folder icon settings use the ordinary copy and repair workflow so the containing folder receives the required attributes. Rename-aware backup analysis leaves `desktop.ini` out of file move proposals.

Keep the referenced icon images inside the selected source and include them in the backup for independent, portable icons. Explicit exclusions, including Hidden or System, and limited or unchecked selections can leave these images or their settings out. References to resources outside the selected folders, such as Windows system icons or an image stored elsewhere on the computer, stay as written. Review warns about external or missing dependencies. CopyKeel handles active Windows folder customizations in settings files up to 256 KiB and copies unsupported settings files according to the ordinary file rules. See [Windows folder customization](https://learn.microsoft.com/en-us/windows/win32/shell/how-to-customize-folders-with-desktop-ini).

## Restore from backup

Use **Tools → Restore from backup…** to recover files from an ordinary folder. You can use a new computer and a backup drive alone. You do not need a profile, catalog or earlier installation of CopyKeel.

1. Set **From · Backup folder** to the folder holding your copies. Set **To · Restore folder** to the corresponding folder on this computer. Browse, type or drop either folder. Restore copies the contents, so choose matching levels such as `E:\Photos` and `D:\Photos`.
2. Leave **Restore missing items** and **Unlimited** selected. Choose **Find missing items**. CopyKeel looks through the backup, automatically checks missing files and folders, and keeps existing files without reading their contents. It skips the contents of destination-only folders. Backup exclusions, including hidden and system filters, do not apply.
3. Check the missing paths and totals across all pages. Uncheck anything you deleted intentionally. **Dry run** checks the plan without writing files. Choose **Review and restore…** to see both locations, new files, folders, replacements, incoming bytes, peak space and available space. **Restore** starts the approved work.
4. Pause, resume or cancel as needed. Completed files stay in place. **Retry unfinished items…** prepares a new approval for eligible work. [Review the cumulative report](#read-the-report-after-a-retry) and export it before closing or starting another scan if you want to keep it.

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

The [storage limits](#storage-and-metadata-limits) still apply. FAT32 and exFAT destinations allow new items only. On NTFS, an existing file with multiple hard links or extra streams cannot be replaced by Restore. Use another folder to keep both copies. For interrupted work, reconnect the restore drive and use **Tools → Review interrupted changes**. Recovery checks the approved destination and its recorded files. It can work without the source drive and never resumes an old plan.

## Comparison and exclusions

| Mode | Behavior |
| --- | --- |
| Fast | Checks paths, types, sizes and modification times. Ordinary file contents are skipped. CopyKeel can read folder icon settings to check portability. |
| Smart | Hashes same-size pairs with timestamp differences and allows content confirmation for rename candidates. Selected entries can be verified from the results. |
| Strict | Hashes both files for matching same-size pairs. A size mismatch already establishes a difference. |

**Probably identical** means the size and timestamp matched within the configured tolerance. **Content identical** means the SHA-256 digests matched during the comparison. **Sizes differ** establishes a difference without claiming any hash was calculated. Verifying a folder checks each eligible same-size pair once per scan. Rescanning files in one directory shares its listing. Verification detects changes observed while reading or revalidating files. Fast mode cannot recognize a change that leaves the observed metadata intact.

### Exclude files or folders

Choose **Exclusions…** and enter one rule per line. Rules apply to both sides of a backup comparison. Test the rule against an example path relative to the folder you selected.

| Rule | Example it skips |
| --- | --- |
| `*.tmp` | `Photos/cache.tmp` |
| `**/node_modules/**` | `Projects/demo/node_modules/library/index.js` |
| `/Pictures/cache` | The exact path `Pictures/cache` and its contents if it is a folder |

Right-click to exclude specific paths. Selecting a folder and its descendants creates one rule. CopyKeel checks the entire selection against the 512-rule limit before changing any rows. **Settings** can also skip hidden or system items. Both options start off.

CopyKeel skips its own identified working files and flags uncertain reserved names for review. **Fresh backup** and **Restore from backup** ignore the comparison exclusions.

### Partial results and rescans

**Partial** totals cover discovered entries only. Expand an unchecked folder to compare its immediate contents. Right-click a folder to extend the scan by one level or compare recursively. If a branch could not be read, resolve its issue and scan again.

Comparison results, selections, and hashes live in memory. A new application session starts with fresh enumeration. On-demand refresh verifies the current sides and discards stale descendants at its scan boundary. Rescanning a file preserves checked and unchecked choices on unchanged siblings when a folder timestamp changes. Replacing a folder invalidates its old children. Directory timestamps are never used to infer descendant changes. The scanner records directory identities from directory handles and checks them during guarded verification and execution. Fast mode still observes file metadata. A same-size, same-timestamp edit or substitution can escape Fast comparison, so use SHA-256 when content equality matters.

Cancelling verification of an individual file clears its approval and removes it from the plan. Verify it again to finish checking it. Other checked files can still be copied. For a regular file pair blocked only by the FAT32 or exFAT replacement restriction, **Verify highlighted contents** can confirm a match without writing. A difference still cannot be replaced on those filesystems.

## File safety and recovery

- Comparison and integrity actions are read-only. Backup-only files stay in place during ordinary copying. Explicitly approved moves only change the matching backup names. Each backup plan is immutable, uses selection from one comparison revision, and requires confirmation.
- CopyKeel pins the approved volume, roots, and parent directories during mutation. Planned children use the actual identity returned by directory creation. Replaced ordinary directories, reparse points, overlapping roots, and unsafe names block writes. Installs use non-overwriting, handle-relative renames.

### What verification checks

Choose **Settings → Check copied files** to set the verification method for backups.

| Copy verification | What happens before installation |
| --- | --- |
| Basic | Check that the source stayed stable and the expected amount of data was transferred. |
| Size (default) | Also check the length of the temporary file on the destination. |
| SHA-256 | Read back the temporary file and compare its content digest with the transferred data. Restore uses this check. |

Comparison decides **which files need work**. Verification checks **the new copy**. Choosing SHA-256 copy verification does not recheck files skipped by a Fast comparison.

<details>
<summary>How CopyKeel protects replacements and recovers interrupted writes</summary>

- Incoming bytes go into a unique temporary file. Source stability and transfer length are mandatory checks. **Size** also inspects the staged file length. **SHA-256** independently rereads the staged file and verifies its digest against the source bytes before committing. Basic and Size replacements calculate a SHA-256 recovery digest during the original transfer. Basic and Size copies to unused names without alternate streams ordinarily skip hashing. Portable folder icon settings bind the original and resulting digests to the plan and verify the staged contents against the resulting digest. When copying alternate streams, CopyKeel checks their digests independently and records one digest covering the stream names and contents for recovery. CopyKeel applies supported metadata and flushes the staging file before changing the destination name.
- When comparison hashes a pair of files and finds different main contents, CopyKeel retains both SHA-256 digests for that replacement in memory. The immutable plan and its retries use the same evidence. CopyKeel checks the old backup through the handle held for replacement and checks the original using its transfer hash. A same-size edit that kept the timestamp stops the replacement and requires a new comparison. Equal file pairs retain only their match status, with evidence also retained for pending folder icon attribute repairs. Fast comparisons without a content check retain their metadata-only behavior.
- For replacements, the previous backup moves to an owned rollback name or its version directory once the staging file is ready. A separate rename installs the new file. An interruption between those renames can briefly leave the final name absent. Recovery restores the identified old file when the final name is free, or retains it if another file occupies the name. It never resumes an old plan.
- Recovery automatically runs at startup. Bounded active records distinguish staging, preparation, and confirmed installation. Recovery checks identity, file length, and metadata. When a digest is recorded, it independently hashes the installed file before deciding whether rollback cleanup is safe. Recovery restores an identified previous backup into a vacant destination even if a separate temporary artifact still needs inspection. Confirmed installations with cleanup pending stay out of ordinary retries. On NTFS, an interrupted versioned replacement can inherit the old name’s creation time. Recovery recognizes that exact recorded time only when the saved version is identified and retained and the new file passes the file ID, metadata and digest checks.

</details>

### Storage and metadata limits

- Available space is checked before execution and during large copies. Plan estimates distinguish incoming bytes, permanent growth, and peak space for staging, allocation, concurrent writes, and a reserve. FAT32 files are limited to 4 GiB minus one byte. FAT32 and exFAT allow planned installs at unused names only. Replacements are blocked until recovery identity behavior is verified on those filesystems. [Windows file identity and file times](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/ns-fileapi-by_handle_file_information)
- Timestamps, ordinary attributes, file contents, and empty directories are preserved where the filesystem supports them. Copies to NTFS also preserve file alternate data streams, NTFS compression, and sparse storage. Sparse files still use their logical size for space checks. Comparison and file selection use the main contents and ordinary metadata. A stream-only edit can therefore leave a file marked unchanged.
- New files inherit destination permissions and ownership. Copying an EFS-encrypted file or replacing an encrypted backup requires an EFS-encrypted destination folder. CopyKeel checks that the temporary file inherited encryption before writing data. The destination's EFS settings determine who can decrypt the copy. Hard-linked names are copied as independent files and reported as warnings. CopyKeel blocks replacement of a multiply linked backup and requires version preservation before replacing a backup with named NTFS streams. FAT32 and exFAT copies report which detected properties the destination cannot store.
- Dry run checks current plan, identity, space, and known replacement constraints without creating probe files. Later permission changes, locks, and device errors can still prevent a write.
- Cancellation is cooperative. A blocked Windows storage request may delay it. File flushes and same-volume renames reduce interruption risk. Device firmware, write caching, power loss, and filesystem damage still affect durability.

### Review interrupted changes

After a disconnection, reconnect the destination drive and review the recovery record before moving or deleting any temporary files.

Open **Tools → Review interrupted changes** after reconnecting the expected destination volume. Select a record to see the affected path, expected volume, stage, reason, and recorded and observed file evidence. **Open directory in Explorer** opens the confirmed destination directory. Refresh the review after changing files.

**Retry automatic recovery** repeats the checked recovery procedure. On NTFS, **Preserve conflicts** moves the displayed files to separate, unused names in the affected destination directory. **Restore previous…** is available when the original destination name is vacant and the previous file matches the recorded evidence. If an unexpected file occupies that name, preserve it first. CopyKeel records the intended move before renaming and checks its outcome when review resumes.

For an interrupted backup move the review shows the previous and new names instead of staging and rollback files. Retry checks the evidence without changing either location. Mark resolved requires checking both locations and accounting for the moved file.

Every repair requires confirmation. **Mark resolved** removes only the active record once the relevant files are accounted for. Preserved files stay on disk. Unreadable records, a replaced directory, an unavailable volume, or missing evidence can still require manual inspection. FAT32 and exFAT replacement restrictions remain in effect.

### Previous versions

Enable **Preserve previous backup versions** in **Settings** and save a profile. The default is off. CopyKeel prefers a sibling `.CopyKeel\Versions` directory on the backup volume, with an in-backup fallback when permissions prevent that location. Versions include a profile ID, path digest, UTC time, and restorable relative path. In **Browse saved versions**, select a version before choosing **Restore to backup**, **Export** or **Delete version**. Review the saved time, exact destination and any replacement before proceeding. Restoring over an existing backup preserves the current file as another version.

The saved-version browser uses the bound backup drive and its verified vault even when the original is missing or disconnected. Export to an unused filename is available when CopyKeel can prove that the destination lies outside every protected original. A missing folder on a connected drive can still be checked through its existing parent folders. Reconnect a missing original drive if CopyKeel cannot establish separation. Restoring a saved version to its backup and deleting a saved version require the original and backup to be identified.

Versions consume storage for as long as they are kept. CopyKeel never automatically purges versions. A vault with an older or unrecognized ownership marker remains in place and requires inspection before reuse. Writable version storage is not ransomware-proof.

## Progress and ETA

Discovery shows discovered and compared counts. A dry run shows plan entries checked. During copying the main panel shows completed files, committed bytes, average throughput and remaining time. The heading stays steady during ordinary copy steps. Detailed counters and the current path update about eight times per second within a fixed area. Hover for the complete path.

Backups, restores, verified moves and saved version transfers show one rounded estimate, such as **About 25m remaining**. It appears after several measurements of active work. CopyKeel checks recent predicted finish times and updates the displayed time at most once every five active seconds. Brief slowdowns and routine recalculations leave the estimate visible. Sustained speed changes can take several updates to show in full. During a storage stall the panel shows what it is waiting for. During approved cleanup of a displaced folder it counts removed items because the amount of work is unknown without a preliminary scan.

Move progress counts verified files moved and bytes checked, with no file payload bytes written. The estimated work includes both main-file verification reads and the namespace and recovery work.

Pause waits for workers to reach safe boundaries. Escape requests cancellation. Closing during work asks before requesting cancellation and keeps the app open to show the outcome. Transferred bytes can exceed planned main-file bytes after retries or when copying alternate streams. Sparse holes advance file progress without adding to bytes written.

The estimate uses the approved plan and timings from the current operation. Eight size groups cover empty files through files above 1 GiB. CopyKeel separates the fixed cost of handling each file from the time spent transferring bytes. It retains separate copy and verification speeds across phase changes. Folder creation has its own timing and does not predict file speed. Recent groups of completed files help distinguish one unusually slow flush from a lasting slowdown, separately for new files and replacements. The estimate includes routine metadata, flush, version and recovery work. Removing a displaced folder counts toward active and elapsed time but does not affect ordinary file costs.

Live measurements account for partial transfers, sparse files and concurrent workers. Transfer counters measure bytes accepted by Windows. Flush and commit are separate work, and storage firmware controls persistence. The progress bar stays below 100% until finalization ends. A pause request remains active time until all participating workers acknowledge it or finish. Paused time is excluded. Timing freezes at the terminal outcome. No ETA history is saved.

The artwork in unused comparison space has its own pause, stop and next buttons. They only control the animation. Use **Pause** or **Cancel** in the progress panel to control a transfer.

## Local data and privacy

CopyKeel stores settings, profiles, rotating diagnostics and active recovery records under `%LOCALAPPDATA%\CopyKeel`. Leave the `Active` folder intact if work was interrupted. Use the recovery dialog to review outstanding files.

Comparison results and completed reports stay in memory unless you export them. Exports, profiles, diagnostics and screenshots may contain private filenames, paths and drive details. Remove sensitive information before sharing. Deleting a profile leaves its backups and saved versions on disk.
