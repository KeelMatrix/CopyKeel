using System.Windows;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class MainViewModel
{
    private bool restoreOpen;

    private Task OpenRestore(Window owner)
    {
        restoreOpen = true;
        var ambient = (owner as MainWindow)?.Ambient;
        try
        {
            if (ambient is not null)
                ambient.Visibility = Visibility.Hidden;
            new RestoreWindow(owner, this, store).ShowDialog();
        }
        finally
        {
            if (ambient is not null)
                ambient.Visibility = Visibility.Visible;
            restoreOpen = false;
            CommandManager.InvalidateRequerySuggested();
        }
        return Task.CompletedTask;
    }

    internal IEnumerable<VolumeBinding> KnownBackups()
    {
        foreach (var profile in Profiles)
            if (profile.Destination is { } saved)
                yield return saved;
        if (session is not null)
            yield return session.Backup.Binding;
        if (lastReport is { Plan.IsArchiveTransfer: false })
            yield return lastReport.Plan.Backup.Binding;
    }

    internal void InvalidateAfterRestore(Endpoint destination)
    {
        if (session is not { } current ||
            (!destination.Overlaps(current.Original) && !destination.Overlaps(current.Backup)))
            return;
        ClearSession();
        Status = "The restore folder overlaps this comparison. Compare again before backing up.";
        NotifyLayout();
    }
}
