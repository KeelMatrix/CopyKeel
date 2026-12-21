using CopyKeel.Core;

namespace CopyKeel.App;

// The shared comparison model calls the read side Original and the write side Backup.
// Translate at the presentation boundary, including accessibility and hover text.
internal sealed class RestoreRow(ComparisonSession session, int id, bool expanded, bool flat,
    Action<ResultRow, bool> change)
    : ResultRow(session.Get(id), session.GetPath(id), session.Identity, session.Handle(id), session.Revision,
        expanded, flat, change)
{
    public bool Reviewable => Entry.Result.Action == ProposedAction.Review;
    public bool Blocked => Entry.Result.Action is ProposedAction.Block or ProposedAction.Report;
    public bool CanBrowse => CanExpand && Entry.Original?.IsDirectory == true && !Blocked;
    public bool ShowReview => Blocked || (Reviewable && !Entry.Approved);
    public bool NeedsScan => !Blocked && Entry.Original?.IsDirectory == true &&
        Entry.Scan is ScanState.Partial or ScanState.Unscanned;

    private bool TypeConflict => Entry is { Original: { Reparse: false } source, Backup: { Reparse: false } target }
        && source.IsDirectory != target.IsDirectory;

    public string RestoreStatus => Entry switch
    {
        _ when TypeConflict => "Type conflict",
        _ when Blocked => "Cannot restore",
        { Result.Status: ComparisonStatus.BackupOnly } => "Destination only",
        { Scan: ScanState.Excluded } => "Excluded",
        _ when Unscanned => "Unchecked contents",
        { Backup: null } => "Missing",
        { Result.Verification: VerificationState.FolderIconMatch } => "Icon settings match",
        { Result.Status: ComparisonStatus.ContentIdentical } => "Identical",
        _ when Reviewable => Entry.Backup?.LastWriteTicks > Entry.Original?.LastWriteTicks
            ? "Destination newer" : "Different",
        _ => "Already exists"
    };

    public string RestoreAction => Entry switch
    {
        _ when Blocked => "Cannot restore",
        { Approved: true, Selected: true } => "Replace",
        { Selected: true, IsDirectory: true } => "Create folder",
        { Selected: true } => "Restore",
        _ when NeedsScan => "Scan folder",
        { Backup: not null } => "Keep",
        _ => "Skip"
    };

    public string RestoreHelp => Entry switch
    {
        _ when TypeConflict => "A file and a folder share this path. Restore elsewhere, or move the destination item and scan again.",
        { Original.Reparse: true } or { Backup.Reparse: true } when Blocked =>
            "This path uses a link or placeholder. Choose a regular folder or download the original file first. CopyKeel will not follow the link.",
        _ when Blocked => ComparisonIssue.Explain(Entry.Detail ?? "Check access to both folders, then rescan this item.", restoring: true),
        { Result.Status: ComparisonStatus.BackupOnly } => "Only in the destination. This item and its contents will stay in place.",
        { Scan: ScanState.Excluded } => "CopyKeel storage stays out of the restore.",
        _ when NeedsScan => "Some contents are unchecked. Highlight this folder and choose Scan folder to discover its entire subtree.",
        _ when Reviewable => Entry.Approved
            ? "Checked for replacement. Uncheck to keep the destination file and remove your approval."
            : "Keep the existing file, or review both copies before selecting a replacement.",
        { IsDirectory: true } => "Check to include missing items below this folder, including other pages. A dash means some are checked.",
        { Backup: null } => "Check to restore this file. Required folders will be created automatically.",
        { Result.Verification: VerificationState.FolderIconMatch } => "The settings use a portable path to the same folder icon.",
        { Result.Status: ComparisonStatus.ContentIdentical } => "SHA-256 confirmed matching file contents.",
        _ => "Kept without reading its contents. Choose Review all items to compare the files."
    };

    public string RestoreDetail => $"{Kind} · {RelativePath}\n{RestoreStatus} · {RestoreHelp}" +
        (Entry.IsDirectory ? "" : $"\nBackup   {OriginalSize}  {OriginalTime}\nDestination   {BackupSize}  {BackupTime}");
}
