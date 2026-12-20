using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Tests;

// A private Windows desktop keeps native frames, popups and modal dialogs off the
// interactive desktop, including during HWND creation. Never switch the input desktop.
internal sealed class TestDesktop : SafeHandleZeroOrMinusOneIsInvalid
{
    private const uint Access = 0x0001 | 0x0002 | 0x0004 | 0x0040 | 0x0080; // Read, create windows/menus, enumerate, write

    private TestDesktop() : base(true) { }

    internal static TestDesktop Create()
    {
        var desktop = CreateDesktopW($"CopyKeelTests-{Guid.NewGuid():N}", 0, 0, 0, Access, 0);
        if (desktop.IsInvalid) throw new Win32Exception();
        return desktop;
    }

    private delegate uint ThreadEntry(nint parameter);
    private ThreadEntry? entry;
    private SafeWaitHandle? thread;

    internal void Start(Action run, Action<Exception> failed)
    {
        // Managed STA threads already own an OLE window when their delegate starts.
        // Attach a fresh thread first, then initialize its STA and WPF dispatcher.
        entry = _ =>
        {
            try
            {
                if (!SetThreadDesktop(this)) throw new Win32Exception();
                Marshal.ThrowExceptionForHR(OleInitialize(0));
                try { run(); }
                finally { OleUninitialize(); }
            }
            catch (Exception failure) { failed(failure); }
            return 0;
        };
        thread = CreateThread(0, 0, entry, 0, 0, 0);
        if (thread.IsInvalid) throw new Win32Exception();
    }

    internal void Join()
    {
        // CloseDesktop requires every attached thread to have exited.
        if (thread is null || thread.IsInvalid) return;
        if (WaitForSingleObject(thread, 10_000) != 0)
            throw new TimeoutException("The WPF test thread did not exit.");
        GC.KeepAlive(entry);
        thread.Dispose();
    }

    internal bool Contains(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var found = false;
        if (!EnumDesktopWindows(this, (hwnd, _) =>
        {
            found |= hwnd == handle;
            return true;
        }, 0)) throw new Win32Exception();
        return found;
    }

    protected override bool ReleaseHandle() => CloseDesktop(handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateThread(nint security, nuint stackSize, ThreadEntry start, nint argument, uint flags, nint id);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle thread, uint milliseconds);

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    private delegate bool WindowCallback(nint hwnd, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern TestDesktop CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(TestDesktop desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDesktopWindows(TestDesktop desktop, WindowCallback callback, nint data);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
}
