<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/branding/header-dark.png">
    <img src="docs/branding/header-light.png" alt="CopyKeel by KeelMatrix — Manual backup and restore for Windows">
  </picture>
</h1>

[![Windows CI](https://github.com/KeelMatrix/CopyKeel/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/KeelMatrix/CopyKeel/actions/workflows/ci.yml)

**Back up only what changed. Restore only what’s missing.**

CopyKeel compares two folders on Windows and shows you what would change before you copy anything. You decide when to run a backup and which files to include. The result is a folder of ordinary files you can open in File Explorer.

**[Get started on Windows x64](docs/guide.md#get-started)** · [User guide](docs/guide.md) · [Recover files](docs/guide.md#restore-from-backup)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/comparison-dark.png">
  <img src="docs/screenshots/comparison-light.png" alt="CopyKeel comparing two photo folders. Six new or modified files and one folder are checked. Jetty.jpg exists only in the backup and will be kept.">
</picture>

*Six photos and one folder are checked. Jetty.jpg exists only on the backup drive, so it stays there.*

## Your first backup

1. **Choose two folders.** For example, back up `C:\Pictures\Coast` to an empty `E:\Photos\Coast` folder on an external drive.
2. **Select Compare.** CopyKeel checks subfolders by default. New files and ordinary updates start checked. Files that exist only in the backup stay there.
3. **Review the checked items.** Search or filter to inspect changes. The totals include checked items on other pages and behind filters. **Dry run** checks your plan without copying.
4. **Choose Review and copy.** Confirm the destination, replacements and required space. After copying, open **Session report** to see what finished and what needs attention.

> [!TIP]
> Save a [profile](docs/guide.md#profiles-and-settings) to reuse the same folders and settings, even if Windows assigns the backup drive a different letter. To keep older copies when files are replaced, turn on [previous versions](docs/guide.md#previous-versions) before updating the backup. They’re off by default.

## Recover deleted files

Suppose you deleted 37 photos scattered across hundreds of folders. You don’t need to know their names.

Open **Tools → Restore from backup**. Choose the backup drive’s photo folder as **From** and your current collection as **To**. Leave **Restore missing items** and **Unlimited** selected, then choose **Find missing items**.

If those 37 photos are the only missing files, the review should show **37 files and zero replacements**. Uncheck anything you deleted intentionally. Existing files, including newer edits, stay untouched.

On a new PC, choose an empty destination to recover the whole collection. All you need is CopyKeel and the backup folder. No saved profile or catalog is required.

## When you need a closer look

| Goal | What to use |
| --- | --- |
| Check a large collection quickly | **Fast** compares sizes and modification times. **Strict** checks file contents with SHA-256 when sizes match. [Compare modes](docs/guide.md#comparison-and-exclusions) |
| Avoid copying a renamed file again | [Find moves](docs/guide.md#reuse-renamed-and-moved-files) can reuse a verified copy on an NTFS backup drive after you approve the new name. |
| Check a file that still exists but might be damaged | [Review all items](docs/guide.md#reviewing-and-replacing-files) compares contents and lets you approve individual replacements. |
| Recover after a drive disconnects | Reconnect the drive and open [Review interrupted changes](docs/guide.md#review-interrupted-changes) before removing any temporary files. |

## System requirements

CopyKeel targets **Windows 10 and 11 x64** with directly attached drives. Choose **NTFS** for a backup you plan to update. FAT32 and exFAT destinations accept new items only.

[Download a Windows test build](docs/guide.md#download-a-windows-test-build) from a successful run on `main` or [build from source](docs/guide.md#build-and-run) with the .NET 10 SDK. The portable build includes the runtime. Keep the extracted folder together.

---

[Storage limits](docs/guide.md#storage-and-metadata-limits) · [Benchmarks](docs/benchmarks.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) © KeelMatrix
