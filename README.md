<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/branding/header-dark.png">
    <img src="docs/branding/header-light.png" alt="CopyKeel by KeelMatrix — Manual backup and restore for Windows">
  </picture>
</h1>

**CopyKeel** compares two folders and lets you choose which changes to copy to a backup drive. Your files stay accessible in Explorer. On a new PC, you can restore from the drive without the old computer, a saved profile or a backup catalog.

[Get started](#get-started) · [Back up files](#back-up-files) · [Restore from backup](#restore-from-backup) · [User guide](docs/guide.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/comparison-dark.png">
  <img src="docs/screenshots/comparison-light.png" alt="CopyKeel comparing two photo folders. Six new or modified files and one folder are checked. Jetty.jpg exists only in the backup and will be kept.">
</picture>

*Six photos and one folder are checked. Jetty.jpg stays in the backup even though it is missing from the original.*

## Get started

CopyKeel is a **Windows 10/11 x64** desktop app built with .NET 10 and WPF. Use directly attached drives. **NTFS** is recommended for a backup you plan to update. FAT32 and exFAT destinations accept new items only.

### Build and run

Install the [.NET 10 SDK for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). Clone this repository or extract its source ZIP. In PowerShell, open the folder containing `CopyKeel.slnx` and run the following commands.

```powershell
dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true -o artifacts/CopyKeel-win-x64
.\artifacts\CopyKeel-win-x64\CopyKeel.exe
```

To run this build on another Windows x64 PC, copy the **entire** `CopyKeel-win-x64` folder. It includes the runtime.

## Back up files

1. Set **From · Original folder** and **To · Backup folder** to separate, existing folders. For example, use `C:\Pictures\Coast` and `E:\Photos\Coast`. An empty backup folder works for a first backup.
2. Choose **Compare**. The default **Unlimited** depth includes subfolders. Comparing leaves both folders untouched.
3. Review the **checked** items. New files and ordinary updates start checked. Search and filters can hide checked items, so check the totals across all pages. Use **Dry run** to check the plan without copying.
4. Choose **Review and copy…**. Check both locations, replacements and required space before choosing **Copy now**. Read **Session report** when the copy finishes.

Ordinary backups leave the original alone and keep files found only in the backup. Nothing runs on a schedule.

> [!IMPORTANT]
> [Previous versions](docs/guide.md#previous-versions) are off by default. To keep older copies of files you replace, enable **Preserve previous backup versions** in **Settings** and save a profile before updating the backup.

## Restore from backup

Suppose you accidentally deleted 37 photos scattered across hundreds of folders. You can find them without knowing their names.

1. Open **Tools → Restore from backup…**. Choose the backup as **From** and the photo collection on your PC as **To**.
2. Keep **Restore missing items** and **Unlimited**, then choose **Find missing items**.
3. Review the missing paths. Uncheck anything you deleted intentionally. If only those 37 photos are missing, **Review and restore…** should show **37 files and zero replacements**. Choose **Restore** to proceed.

Missing-only restore leaves existing files untouched, including newer edits. It cannot detect damage to a file that still exists. Use [Review all items](docs/guide.md#reviewing-and-replacing-files) for content checks and individually approved replacements.

## Choose the right check

| Goal | Use |
| --- | --- |
| Quickly find ordinary changes | **Fast** compares size and modification time. It can miss edits that preserve both. |
| Check whether a timestamp change matters | **Smart** also reads equal-size files whose timestamps differ beyond the tolerance. |
| Check existing file contents | **Strict** compares equal-size files using SHA-256. Different sizes already establish a difference. |
| Verify newly copied data | Set **Settings → Check copied files** to **SHA-256** to read back the new copy. The default **Size** checks its length. |

## Know the limits

- A comparison covers only the items scanned. Review exclusions, unreadable folders and incomplete results before relying on a backup.
- Network shares and redirected folder roots are unsupported. A copied symbolic link can still point outside the backup. [Link handling](docs/guide.md#links-and-fresh-backups) and [filesystem limits](docs/guide.md#storage-and-metadata-limits) explain what transfers.
- After a disconnection, reconnect the destination drive and open **Tools → Review interrupted changes**. [Review the recovery record](docs/guide.md#review-interrupted-changes) before moving or deleting temporary files.

## More resources

- [User guide](docs/guide.md) · [Profiles and drive letters](docs/guide.md#profiles-and-settings) · [Exclusions](docs/guide.md#exclude-files-or-folders)
- [Reuse renamed files](docs/guide.md#reuse-renamed-and-moved-files) · [Custom folder icons](docs/guide.md#custom-folder-icons) · [Local data and privacy](docs/guide.md#local-data-and-privacy)
- [Report a problem or contribute](CONTRIBUTING.md) · [Test coverage and device checks](CONTRIBUTING.md#manual-testing) · [Benchmarks](docs/benchmarks.md)

## License

[MIT](LICENSE) © 2026 KeelMatrix.
