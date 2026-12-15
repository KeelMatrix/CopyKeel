using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed record ComparisonIssue(string Title, string NextStep, bool CanExclude = true)
{
    public static ComparisonIssue? For(ComparisonEntry item)
    {
        if (!ResultQuery.NeedsAttention(item.Result.Status))
            return null;
        if (item.Result.Status == ComparisonStatus.Error)
        {
            if (item.Detail?.Contains("(Windows error 5)", StringComparison.Ordinal) == true)
                return new("Windows denied CopyKeel access to this item.",
                    "Open its location in Explorer. Ask the folder owner for permission to read the item, then compare again.");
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
        if (item.Detail == "Names collide under Windows case folding.")
            return NameCollision();
        if (!RelativePath.IsSafeName(item.Name))
            return new("Windows cannot safely use this filename.",
                "Open the containing folder and give the item a simple, unique name. Then compare again.", CanExclude: false);
        if (item.Original?.Link is { } link)
        {
            var kind = link.Tag == SymbolicLinkStamp.WslTag ? "Linux (WSL) symbolic link" : "Windows symbolic link";
            return item.Backup.HasValue
                ? new($"The original is a {kind}, and the backup name is already in use.",
                    "Use Show backup in Explorer to find the existing item. If you want to keep it, rename or move it to another folder. Then compare again to copy the link. Choose Exclude to leave the path out.")
                : new($"The original is a {kind}. This backup drive cannot store it.",
                    "Choose a local NTFS backup folder and compare again. For a Python virtual environment, you can also exclude the environment and recreate it later.");
        }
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
