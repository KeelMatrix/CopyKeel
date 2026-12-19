using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class ExcludeBatchTests
{
    [Theory]
    [InlineData("CON", 0, typeof(ArgumentException))]
    [InlineData("bad.", 0, typeof(ArgumentException))]
    [InlineData(".CopyKeel", 0, typeof(SafetyException))]
    [InlineData("second", 511, typeof(ArgumentException))]
    public void Rejection_does_not_change_any_rows_rules_or_revision(string name, int count, Type error)
    {
        var (session, parent, child, other) = Fixture(name, count);
        var options = session.Options;
        var revision = session.Revision;
        var rows = session.Traverse().Select(session.Get).ToArray();
        var selection = session.Selection;
        Assert.Throws(error, () => session.Exclude([other, child]));
        Assert.Same(options, session.Options);
        Assert.Equal(revision, session.Revision);
        Assert.Equal(rows, session.Traverse().Select(session.Get));
        Assert.Equal(selection, session.Selection);
        Assert.True(session.Contains(parent));
    }

    [Fact]
    public void Overlapping_paths_take_one_slot_and_refresh_the_session_once()
    {
        var (session, parent, child, other) = Fixture("nested", 511);
        var revision = session.Revision;
        session.Exclude([child, parent, child]);
        Assert.Equal(512, session.Options.Exclusions.Length);
        Assert.Equal("/folder", session.Options.Exclusions[^1]);
        Assert.Equal(revision + 1, session.Revision);
        Assert.False(session.Contains(child));
        Assert.Equal(ScanState.Excluded, session.Get(parent.Id).Scan);
        Assert.True(session.Get(other.Id).Selected);
        Assert.Equal(new SelectionTotals(1, 0, 17), session.Selection);
        Assert.Equal(1, session.Summarize()[ComparisonStatus.Excluded]);
        Assert.Throws<StaleDataException>(() => session.Exclude([other, child]));
        Assert.True(session.Get(other.Id).Selected);
    }

    private static (ComparisonSession Session, NodeHandle Parent, NodeHandle Child, NodeHandle Other) Fixture(string name, int count)
    {
        var session = new ComparisonSession(new("source", "source", new("a", 1, "NTFS"), "", 1),
            new("backup", "backup", new("b", 2, "NTFS"), "", 1),
            new() { Exclusions = Enumerable.Range(0, count).Select(i => $"/skip{i}").ToArray() });
        var parent = session.Upsert(-1, 0, "folder", new(0, 1, FileAttributes.Directory), null,
            new(ComparisonStatus.NewDirectory, ProposedAction.Prepare), ScanState.Complete);
        var child = Add(parent, name);
        var other = Add(0, "other");
        session.ReplaceChildren(0, [parent, other]);
        session.ReplaceChildren(parent, [child]);
        session.Changed(0);
        session.Select([child], false);
        return (session, session.Handle(parent), session.Handle(child), session.Handle(other));

        int Add(int folder, string path) => session.Upsert(-1, folder, path, new(17, 1, FileAttributes.Normal), null,
            new(ComparisonStatus.New, ProposedAction.Copy), ScanState.Complete);
    }
}
