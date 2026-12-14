using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

internal static class PlannedPaths
{
    internal static DirectoryIdentity Capture(HandleInfo info) =>
        new(info.Identity.Id, info.Identity.Created);

    internal static DirectoryIdentity Capture(WindowsFileSystem.DirectoryLease lease) =>
        Capture(WindowsNative.Inspect(lease.Handle));

    internal static void Require(WindowsFileSystem.DirectoryLease lease, DirectoryIdentity? expected, string approvedRelativePath)
    {
        if (expected.HasValue)
            Require(WindowsNative.Inspect(lease.Handle), expected, approvedRelativePath);
    }

    internal static void Require(HandleInfo info, DirectoryIdentity? expected, string approvedRelativePath)
    {
        WindowsNative.RequireOrdinary(info, directory: true);
        if (expected.HasValue && Capture(info) != expected.Value)
            throw new SafetyException($"An approved directory was replaced for {approvedRelativePath}. Compare again.");
    }

    internal static void RequireExportOutside(Endpoint destination, Endpoint original)
    {
        if (destination.Volume != original.Volume)
            return;
        if (destination.RootId == original.RootId || original.RelativeRoot.Length == 0 ||
            destination.RelativeRoot.Equals(original.RelativeRoot, StringComparison.OrdinalIgnoreCase) ||
            destination.RelativeRoot.StartsWith(original.RelativeRoot + "\\", StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("Choose an export destination outside original data.");
    }
}
