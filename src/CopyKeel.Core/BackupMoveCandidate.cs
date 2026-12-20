namespace CopyKeel.Core;

// Main-file evidence from the read-only advisory pass. Only a single candidate
// on each side of a fully checked hash group can become an approved move.
internal sealed record RenameMatch(NodeHandle Original, NodeHandle Previous,
    RestoreFile OriginalFile, RestoreFile PreviousFile, FileDigest Digest);

internal sealed record BackupMoveEvidence(string PreviousPath, DirectoryIdentity PreviousParent,
    FileStamp PreviousStamp, RestoreFile OriginalFile, RestoreFile PreviousFile, FileDigest Digest,
    string? StreamsSha256);

// Created only by the read-only rename analysis after checking the candidate.
// Session and generation binding prevent reusing a match after a refresh.
public sealed class BackupMoveCandidate
{
    internal BackupMoveCandidate(Guid sessionId, long revision, RenameMatch match, string newPath,
        FileStamp original, BackupMoveEvidence evidence)
    {
        SessionId = sessionId;
        Revision = revision;
        Match = match;
        NewPath = newPath;
        Original = original;
        Evidence = evidence;
    }

    public string PreviousPath => Evidence.PreviousPath;
    public string NewPath { get; }
    public long Size => Original.Size;
    internal Guid SessionId { get; }
    internal long Revision { get; }
    internal RenameMatch Match { get; }
    internal FileStamp Original { get; }
    internal BackupMoveEvidence Evidence { get; }
}
