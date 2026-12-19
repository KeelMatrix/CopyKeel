using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed partial class RestoreViewModel
{
    private readonly HashSet<NodeHandle> expanded = [];
    private RestoreRow[] highlighted = [];
    private string search = "";
    private RestoreChoice filter = All;
    private ResultField sort = ResultField.Name;
    private bool descending;
    private int[] ids = [];
    private int page;
    private long revision = -1;
    private CancellationTokenSource? projection;
    private static readonly RestoreChoice All = new("All items", RestoreFilter.All);
    public RestoreChoice[] Filters { get; } = [All, new("Missing", RestoreFilter.Missing),
        new("Already present", RestoreFilter.Existing), new("Review differences", RestoreFilter.Different),
        new("Destination only", RestoreFilter.DestinationOnly), new("Unchecked contents", RestoreFilter.Unchecked),
        new("Cannot restore", RestoreFilter.Blocked)];
    public RestoreRow[] Rows { get; private set; } = [];
    public bool Empty => Rows.Length == 0;
    public string EmptyTitle => applied ? (Idle ? "Scan again to refresh results" : "Restoring checked items") :
        !HasResults ? "Restore from backup" : projection is not null ? "Finding matches…" :
        HasFilter ? "No matches · Clear the filter to see all items" : "No items found";
    public string Summary
    {
        get
        {
            if (scope is not { } s) return "";
            if (Mode == 0 && s.Complete && s.Blocked == 0 && s.MissingFiles + s.MissingDirectories == 0)
                return $"No missing items found. Kept {s.ExistingFiles:N0} existing files without comparing contents.";
            var parts = new List<string> { $"{s.MissingFiles:N0} missing files", $"{s.MissingDirectories:N0} missing folders" };
            if (s.ExistingFiles > 0) parts.Add($"{s.ExistingFiles:N0} existing files");
            if (s.Blocked > 0) parts.Add($"{s.Blocked:N0} blocked");
            if (s.Unchecked > 0) parts.Add($"{s.Unchecked:N0} unchecked folders");
            if (!s.Complete) parts.Add("Incomplete scan");
            return string.Join("  ·  ", parts);
        }
    }

    public string Selection { get; private set; } = "";
    private int PageCount => (int)((ids.LongLength + Host.Settings.PageSize - 1) / Host.Settings.PageSize);
    public bool HasFilter => !string.IsNullOrWhiteSpace(Search) || Filter != All;
    public string PageLabel => $"{(ids.Length == 0 ? 0 : page + 1):N0} / {PageCount:N0}   ·   {ids.Length:N0} rows" +
        (HasFilter ? " · Flat" : " · Tree");
    public string Search
    {
        get => search;
        set { if (Idle && Set(ref search, value)) _ = Project(delay: true); }
    }
    public RestoreChoice Filter
    {
        get => filter;
        set { if (Idle && value is not null && Set(ref filter, value)) _ = Project(); }
    }

    internal void ClearFilter()
    {
        if (!Idle || !HasResults) return;
        search = "";
        filter = All;
        _ = Project();
    }

    internal void Sort(ResultField field, bool reverse)
    {
        if (!Idle || !Ready) return;
        sort = field;
        descending = reverse;
        _ = Project();
    }

    internal void CancelFilter()
    {
        projection?.Cancel();
        projection = null;
    }

    private async Task Project(bool delay = false, bool keepPage = false)
    {
        CancelFilter();
        if (current is not { } session) return;
        using var request = new CancellationTokenSource();
        projection = request;
        Changed();
        try
        {
            if (delay) await Task.Delay(230, request.Token);
            var query = new ResultQuery(Search.Trim(), null, false, sort, descending) { RestoreFilter = Filter.Filter };
            var open = expanded.Where(session.Contains).Select(h => h.Id).ToHashSet();
            var matches = await Task.Run(() => query.Build(session, open, request.Token));
            if (request.IsCancellationRequested || session != current) return;
            ids = matches;
            page = keepPage ? Math.Clamp(page, 0, Math.Max(0, PageCount - 1)) : 0;
            revision = session.Revision;
            ShowPage(session);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception failure)
        {
            revision = -1;
            Error(failure);
        }
        finally
        {
            if (projection == request)
            {
                projection = null;
                Changed();
            }
        }
    }

    private Task PageBy(int offset)
    {
        page += offset;
        ShowPage(current!);
        return Task.CompletedTask;
    }

    private void ShowPage(ComparisonSession session)
    {
        highlighted = [];
        Rows = ids.Skip(page * Host.Settings.PageSize).Take(Host.Settings.PageSize)
            .Select(id => new RestoreRow(session, id, expanded.Contains(session.Handle(id)), HasFilter,
                (row, check) =>
                {
                    if (Idle && Ready && row is RestoreRow item && Visible(item))
                        _ = Perform(() => Pick([item], check));
                })).ToArray();
        Totals(session);
    }

    private void Totals(ComparisonSession session)
    {
        var totals = session.Selection;
        var hidden = session.SelectedCount - Rows.Count(row => row.Entry.Selected);
        Selection = $"Checked across all pages   {totals.Files:N0} files · {totals.Directories:N0} folders · {Text.Bytes(totals.Bytes)}" +
            (hidden > 0 ? $" · {hidden:N0} hidden" : "");
    }

    internal void Highlight(IEnumerable<RestoreRow> rows)
    {
        highlighted = rows.ToArray();
        Notify(nameof(CanScan));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private bool Visible(RestoreRow row) => current is { } session && session.Identity == row.Session &&
        row.Revision == session.Revision && Rows.Contains(row) && session.Contains(row.Handle);

    internal void ToggleChecks()
    {
        if (!Idle || !Ready) return;
        var pick = highlighted.Where(row => row.ShowCheckbox && Visible(row)).ToArray();
        if (pick.Length > 0)
            _ = Perform(() => Pick(pick, pick.Any(row => row.Picked != true)));
    }

    private Task Pick(RestoreRow[] rows, bool check) => Change(session =>
        session.Select(rows.Select(row => row.Id), check, subtree: true));

    private Task CheckAll(bool check) => Change(session =>
    {
        var missing = new ResultQuery("", null, true, ResultField.Name, false) { RestoreFilter = RestoreFilter.Missing };
        session.SelectAll(check ? missing.MatchingIds(session) : session.Traverse(), check);
    });

    private async Task Change(Action<ComparisonSession> update)
    {
        var session = current!;
        Report = null;
        try
        {
            await Task.Run(() => update(session));
        }
        finally
        {
            revision = session.Revision;
            foreach (var row in Rows)
                row.Refresh(session.Get(row.Id), revision);
            Totals(session);
        }
    }

    private async Task Review(RestoreRow? single)
    {
        var candidates = single is null ? highlighted : [single];
        if (!candidates.All(Visible)) return;
        var pairs = candidates.Where(r => r.Reviewable && !r.Entry.Approved).ToArray();
        if (pairs.Length == 0)
        {
            if (candidates.FirstOrDefault(r => r.Blocked) is { } blocked)
                dialogs.Read("Cannot restore this item", blocked.RestoreDetail);
            return;
        }
        if (dialogs.ReviewRestoreFiles(pairs))
            await Change(session =>
            {
                foreach (var row in pairs)
                    session.ApproveReview(row.Id);
            });
    }

    private async Task Expand(RestoreRow? row)
    {
        if (row is null || !Visible(row) || !row.CanBrowse) return;
        if (expanded.Add(row.Handle))
        {
            if (row.Unscanned)
            {
                await Refresh([row], RefreshKind.Immediate);
                return;
            }
        }
        else expanded.Remove(row.Handle);
        await Project(keepPage: true);
    }

    private async Task Refresh(IEnumerable<RestoreRow> targets, RefreshKind kind)
    {
        var session = current!;
        var handles = targets.Where(Visible).Select(row => row.Handle).ToArray();
        if (handles.Length == 0) return;
        Report = null;
        try
        {
            scope = await Host.Track((op, tracker) =>
            {
                locations!.Validate(session.Original, session.Backup);
                service.Refresh(session, handles, kind, op, tracker);
                return session.Summarize(op.Token);
            }, heading: "Checking selected paths");
        }
        catch
        {
            // A stopped refresh can change the tree before it returns. Drop every stale row and approval.
            Reset();
            throw;
        }
        expanded.RemoveWhere(h => !session.Contains(h));
        if (kind == RefreshKind.Recursive)
            expanded.UnionWith(handles.Where(session.Contains));
        await Project(keepPage: true);
    }
}
