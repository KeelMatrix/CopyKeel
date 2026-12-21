using System.Security.Cryptography;

namespace CopyKeel.Core;

public sealed partial class ComparisonService
{
    private PairResult? InspectFolderIcon(ComparisonSession session, int parent, string path,
        FileStamp? original, FileStamp? backup, ComparisonResult classified, long tolerance,
        OperationControl control, ProgressTracker progress)
    {
        if (original is not { IsDirectory: false, Reparse: false } sourceStamp ||
            backup is { IsDirectory: true } or { Reparse: true } ||
            (classified.Action == ProposedAction.Block && !classified.ReplacementRestricted) ||
            classified.Status == ComparisonStatus.Excluded ||
            session.Restore == RestoreMode.MissingOnly && backup.HasValue)
            return null;

        try
        {
            var parents = session.DirectoryIdentities(parent);
            var source = fileSystem.ReadFolderIconFile(session.Original, path, sourceStamp, parents.Original, control);
            if (source is null || (source.ParentAttributes & FolderIcons.FolderFlags) == 0 ||
                FolderIcons.Project(source.Contents, session.Original, path, session.FreshScope) is not { } projected)
                return null; // Ordinary desktop.ini files and unsupported encodings retain ordinary copy semantics.

            var sourceDigest = FileDigest.From(SHA256.HashData(source.Contents));
            var outputDigest = projected.Relocated ? FileDigest.From(SHA256.HashData(projected.Contents)) : sourceDigest;
            var icon = new FolderIconEvidence(sourceDigest, outputDigest, projected.Contents.Length,
                source.ParentAttributes & FolderIcons.FolderFlags, sourceStamp.Attributes & FolderIcons.IniFlags,
                session.FreshScope, projected.Relocated, projected.External, projected.References, Observe(source.Observation));
            const string portable = "The folder icon points to an image inside the selected folders. Its backup copy uses a relative path so it can work on another drive.";
            var detail = projected.Relocated ? portable : null;
            if (projected.External)
                detail = (detail is null ? "" : detail + " ") + "The icon references a location outside the selected folders. That location will stay as written.";

            if (backup is not { } backupStamp)
                return new(classified, detail, new ComparisonDigests(sourceDigest, default) { Icon = icon });

            var destination = fileSystem.ReadFolderIconFile(session.Backup, path, backupStamp, parents.Backup, control);
            var observed = destination is null
                ? fileSystem.HashObserved(session.Backup, path, backupStamp, parents.Backup, control, progress.AddVerified)
                : new ObservedHash(SHA256.HashData(destination.Contents), destination.Observation);
            var targetDigest = FileDigest.From(observed.Digest);
            icon = icon with { Target = Observe(observed.Observation) };
            if (outputDigest == targetDigest)
            {
                if (session.Restore is null && destination is not null &&
                    ((destination.ParentAttributes & icon.FolderFlags) != icon.FolderFlags ||
                     (backupStamp.Attributes & icon.IniFlags) != icon.IniFlags))
                {
                    // The bytes already match. Repair only the attributes used by Explorer, retaining the file.
                    return new(new(ComparisonStatus.Modified, ProposedAction.Update),
                        "Repair the folder icon's Windows attributes. The existing settings file and folder contents will be kept.",
                        new ComparisonDigests(sourceDigest, targetDigest) { Icon = icon with { MetadataOnly = true } });
                }
                return new(sourceDigest == targetDigest
                    ? new(ComparisonStatus.ContentIdentical, ProposedAction.Skip, VerificationState.Sha256Match)
                    : new(ComparisonStatus.MatchingFolderIcon, ProposedAction.Skip, VerificationState.FolderIconMatch),
                    sourceDigest == targetDigest ? detail : "The portable folder icon settings already match the backup.");
            }

            // A previously copied, byte-identical absolute path needs the portable form as well.
            var verification = projected.Relocated ? VerificationState.FolderIconDifferent : VerificationState.Sha256Different;
            var result = sourceDigest == targetDigest
                ? new ComparisonResult(ComparisonStatus.Modified, ProposedAction.Update, verification)
                : ComparisonResult.Classify(sourceStamp with { Size = projected.Contents.Length }, backupStamp, tolerance, false)
                    with { Verification = verification };
            if (Restriction(session, original, backup, result) is { } reason)
                return new(Blocked(session, original, backup, result), reason);

            RestoreEvidence? restoration = null;
            if (session.Restore == RestoreMode.ReviewAll)
            {
                result = new(ComparisonStatus.Different, ProposedAction.Review, verification);
                restoration = new(icon.Source, icon.Target);
            }
            return new(result, detail, new ComparisonDigests(sourceDigest, targetDigest, restoration) { Icon = icon });
        }
        catch (Exception failure) when (IsFileError(failure))
        {
            return new(new(ComparisonStatus.Error, ProposedAction.Report, VerificationState.Revalidate), failure.Message);
        }

        static RestoreFile Observe(PathObservation observed) => observed is { Identity: { } identity, Changed: { } changed }
            ? new(identity, changed) : throw new StaleDataException("The folder settings changed. Compare again.");
    }
}
