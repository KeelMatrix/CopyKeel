<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/branding/header-dark.png">
    <img src="docs/branding/header-light.png" alt="CopyKeel by KeelMatrix — Manual backup and restore for Windows">
  </picture>
</h1>

**Back up only what changed. Restore only what’s missing.** CopyKeel compares folders on Windows and shows you exactly what it plans to copy. Your backup stays readable in File Explorer, even on a new PC.

**[Get started on Windows x64](docs/guide.md#get-started)** · [User guide](docs/guide.md) · [Recover files](docs/guide.md#restore-from-backup)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/comparison-dark.png">
  <img src="docs/screenshots/comparison-light.png" alt="CopyKeel comparing two photo folders. Six new or modified files and one folder are checked. Jetty.jpg exists only in the backup and will be kept.">
</picture>

*Six photos and one folder are checked. Jetty.jpg exists only on the backup drive, so it stays there.*

### Back up a folder

Choose your original and backup folders, then select **Compare**. Check the changes you want and choose **Review and copy**. You decide when to run each backup. [Previous versions](docs/guide.md#previous-versions) are optional and off by default.

### Get deleted files back

Missing 37 photos across hundreds of folders? Open **Tools → Restore from backup** and choose **Find missing items**. The default mode finds missing files by name and location, leaving your existing edits untouched.

---

[Storage limits](docs/guide.md#storage-and-metadata-limits) · [Benchmarks](docs/benchmarks.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [MIT license](LICENSE) © KeelMatrix
