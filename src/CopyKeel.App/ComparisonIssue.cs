using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed record ComparisonIssue(string Title, string NextStep, bool CanExclude = true)
{
    public static string Explain(string message) => Explain(message, restoring: false);

    public static string Explain(string message, bool restoring)
    {
        if (WindowsFailure(message, restoring) is not { } issue)
            return message;

        // WindowsIOException appends the failed operation and the localized OS error.
        // Messages preceding those details can describe a committed copy and where
        // the old item was saved. Never replace that context with generic advice.
        var end = message.LastIndexOf(" (Windows error ", StringComparison.Ordinal);
        var context = end > 0 ? message[..end] : message;
        return $"{issue.Title} {issue.NextStep}\n{context}";
    }

    private static ComparisonIssue? WindowsFailure(string? message, bool restoring = false)
    {
        const string marker = "(Windows error ";
        if (message is null || !message.EndsWith(").", StringComparison.Ordinal))
            return null;
        var start = message.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0 || !int.TryParse(message.AsSpan()[(start + marker.Length)..^2], out var code))
            return null;
        return code switch
        {
            2 or 3 => new("Windows could not find this item.", "Check the folder locations and compare again."),
            5 => new("Windows denied access to this item.",
                restoring ? "Check that you can read the backup and write to the restore folder. Then compare again." :
                "Check that you can read the original and write to the backup. Ask the folder owner for access if needed, then compare again."),
            32 or 33 => new("Another app is using this item.", "Close the file or the app using it, then compare again."),
            15 or 21 or 55 or 433 or 1006 or 1110 or 1167 => new("The drive is unavailable.",
                "Reconnect the drive, check that it opens in Explorer, then compare again."),
            19 when restoring => new("The restore drive is write-protected.", "Unlock it or choose a different restore folder."),
            39 or 112 when restoring => new("There is too little free space.", "Choose fewer files or another restore drive."),
            19 => new("The backup drive is write-protected.", "Unlock it or choose another backup drive."),
            39 or 112 => new("There is too little free space.", "Free up space on the drive or choose a larger backup drive."),
            206 => new("The full path is too long for this operation.", "Shorten a folder name or choose a location closer to the drive root."),
            _ => null
        };
    }

    public static ComparisonIssue? For(ComparisonEntry item)
    {
        if (!ResultQuery.NeedsAttention(item.Result.Status))
            return null;
        if (item.Result.Status == ComparisonStatus.Error)
        {
            if (WindowsFailure(item.Detail) is { } issue)
                return issue;
            if (item.Detail?.Contains("changed", StringComparison.OrdinalIgnoreCase) == true)
                return new("An item changed or moved during comparison.",
                    "Wait for other apps to finish saving or moving files, then compare again.");
            return new("CopyKeel could not read this item.",
                "Open its location in Explorer and try opening the item there. If it is online-only, download it. If Windows asks for permission, ask the folder owner for access. Then compare again.");
        }
        if (item.Result.Action == ProposedAction.Review)
        {
            var cause = item.Result.Status == ComparisonStatus.Conflict
                ? "The backup file has a newer modification date."
                : "The original and backup files differ, and their dates do not clearly show which copy is newer.";
            return new(cause, "Open both copies and decide which one to keep. If the original is the one you want, select it below. If you want to keep the backup copy, close this window and leave the item unselected.");
        }
        if (Exclusions.IsReservedName(item.Name))
            return new("This name is reserved for CopyKeel’s backup and recovery files.",
                "If you recognize this as your own file or folder, give it a different name in Explorer and compare again. If it belongs to CopyKeel or you are unsure, use Tools → Review interrupted changes before moving anything.",
                CanExclude: false);
        if (item.Detail is { } restriction && (restriction.StartsWith("FAT32 ", StringComparison.Ordinal) ||
            restriction.StartsWith("exFAT ", StringComparison.Ordinal)))
            return new(restriction, item.Result.ReplacementRestricted && item.Result.Verification == VerificationState.Metadata
                ? "Right-click the file and choose Verify highlighted contents. If the files match, no replacement is needed. To replace a different file, use an NTFS backup drive."
                : "Choose an NTFS backup drive and compare again. Or exclude this item to skip it.");
        if (item.Detail == "Names collide under Windows case folding.")
            return NameCollision();
        if (!RelativePath.IsSafeName(item.Name))
            return new("Windows cannot safely use this filename.",
                "Open the containing folder and give the item a simple, unique name. Then compare again.", CanExclude: false);
        if (item.Original?.Link is not null)
        {
            if (item.Backup is { Reparse: true, Link: null })
                return new("The backup already has a special folder or online-only item here.",
                    "Open the backup location in Explorer. Check what the item contains before moving it. Choose another NTFS backup folder to copy the original link separately.");
            return new("This drive cannot store the original link.",
                "The link points to another file or folder. Choose a backup folder on an NTFS drive to keep the link. You can also exclude this path.");
        }
        if (item.Original?.Reparse == false && item.Backup?.Link is not null)
            return new("A link already occupies this name in the backup.",
                "Open the backup location in Explorer. Rename the link itself if you want to keep it, then compare again to copy the original here.");
        if (item.Original?.Reparse == true || item.Backup?.Reparse == true)
        {
            var side = item.Original?.Reparse == true
                ? item.Backup?.Reparse == true ? "Both items are links or placeholders." : "The original item is a link or placeholder."
                : "The backup item is a link or placeholder.";
            return new(side, "Use the Explorer buttons to find the item. For an online-only file, download it or make a local copy. For a link, use an ordinary copy of the file or folder you want to back up. Then compare again. If you intentionally want to skip this path, choose Exclude.");
        }
        if (item.Original is { } original && item.Backup is { } backup && original.IsDirectory != backup.IsDirectory)
            return new("A file and a folder have the same name at this location.",
                "Open both locations and decide which item should keep the name. Rename or move the other item in Explorer, then compare again.");
        return NameCollision();
    }

    private static ComparisonIssue NameCollision() =>
        new("These names collide because Windows usually treats upper- and lowercase letters as the same.",
            "Open both locations and give the items distinct names that differ by more than capitalization. Then compare again.", CanExclude: false);
}
