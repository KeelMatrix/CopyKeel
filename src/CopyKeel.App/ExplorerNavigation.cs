using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CopyKeel.App;

internal static class ExplorerNavigation
{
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
