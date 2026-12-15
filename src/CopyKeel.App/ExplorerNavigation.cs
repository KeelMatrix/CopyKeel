using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal readonly record struct ExplorerTarget(string Path, bool SelectFile, ExplorerEntry? StoppedAt = null);

internal static class ExplorerNavigation
{
    public static ExplorerTarget Locate(string root, string relative, Func<string, ExplorerEntry> inspect)
    {
        var parent = "";
        foreach (var name in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = RelativePath.Join(parent, name);
            var entry = RelativePath.IsSafeName(name) ? inspect(candidate) : ExplorerEntry.Unavailable;
            if (candidate == relative && entry is ExplorerEntry.File or ExplorerEntry.Folder)
                return new(Path.Combine(root, candidate), entry == ExplorerEntry.File);
            if (entry != ExplorerEntry.Folder)
                return new(Path.Combine(root, parent), false, entry == ExplorerEntry.File ? ExplorerEntry.Unavailable : entry);
            parent = candidate;
        }
        return new(root, false);
    }

    public static void Open(string path, bool selectFile)
    {
        if (!selectFile)
        {
            using var folder = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "explore" });
            return;
        }

        // Pass the file's Shell identifier to Explorer instead of a command-line switch.
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, 0, out var item, 0, out _));
        try
        {
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, 0, 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint item, uint requested, out uint attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint itemCount, nint items, uint flags);
}
