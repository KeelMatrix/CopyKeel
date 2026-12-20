using System.Globalization;
using System.Text;
using System.Text.Json;
using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

public enum ReportFormat { Csv, Json, Text }

public static class ReportWriter
{
    public static void Comparison(Endpoint folder, string name, ReportFormat format, ComparisonSession session, CancellationToken token)
    {
        PlannedPaths.RequireExportOutside(folder, session.Original);
        WriteNew(folder, name, output => WriteRows(output, format,
            ["Path", "Status", "Scan", "Action", "Verification", "Original bytes", "Backup bytes", "Original UTC", "Backup UTC", "Detail"],
            session.Traverse().Select(id =>
            {
                var item = session.Get(id);
                return new string?[]
                {
                    session.GetPath(id), item.Result.Status.ToString(), item.Scan.ToString(), item.Result.Action.ToString(),
                    item.Result.Verification.ToString(), Number(item.Original?.Size), Number(item.Backup?.Size),
                    Time(item.Original), Time(item.Backup), item.Detail
                };
            }), session.Summarize().Complete ? "Complete comparison" : "Partial comparison", token));
    }

    public static void Run(Endpoint folder, string name, ReportFormat format, RunReport report, CancellationToken token)
    {
        if (!report.Plan.IsArchiveTransfer)
            PlannedPaths.RequireExportOutside(folder, report.Plan.Original);
        if (report.Plan.Restore.HasValue)
            PlannedPaths.RequireExportOutside(folder, report.Plan.Backup);
        var moves = report.Plan.Summary.Moves > 0;
        var run = report.Plan.Restore.HasValue ? (report.DryRun ? "Restore dry run" : "Restore") :
            moves ? (report.DryRun ? "Move dry run" : "Backup moves") :
            report.DryRun ? "Dry run" : report.Plan.IsArchiveTransfer ? "Saved version transfer" : "Backup run";
        var issueMap = report.Issues.ToLookup(issue => issue.Path, StringComparer.Ordinal);
        string Detail(string path, RunStatus status)
        {
            var issues = issueMap[path];
            var text = string.Join(" | ", issues.Select(issue => issue.Message));
            if (status == RunStatus.Completed || issues.Any(issue => !issue.Warning)) return text;
            return text.Length == 0 ? RunReport.Guidance(status) : $"{text} | {RunReport.Guidance(status)}";
        }

        var description = $"{run} · {report.Outcome} · {report.ErrorCount:N0} errors";
        if (moves)
        {
            long completed = 0, reused = 0;
            for (var index = 0; index < report.Results.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (report.Results[index] != RunStatus.Completed || report.Plan.Operations[index].Type != OperationType.MoveFile)
                    continue;
                completed++;
                reused += report.Plan.Operations[index].Size;
            }
            description += report.DryRun
                ? $" · {completed:N0} of {report.Plan.Summary.Moves:N0} moves validated"
                : $" · {completed:N0} of {report.Plan.Summary.Moves:N0} files moved · {reused:N0} bytes reused";
        }
        if (report.OmittedIssues > 0)
            description += $" · {report.OmittedIssues:N0} additional messages omitted";
        var headings = moves ? new[] { "Path", "Previous path", "Action", "Result", "Bytes", "Detail", "Run" } :
            ["Path", "Action", "Result", "Bytes", "Detail", "Run"];
        WriteNew(folder, name, output => WriteRows(output, format, headings,
            report.Plan.Operations.Select((operation, index) => Row(operation.RelativePath, operation.PreviousPath,
                operation.Type.ToString(), report.Results[index].ToString(), Number(operation.Size),
                Detail(operation.RelativePath, report.Results[index])))
                .Concat(issueMap[""].Select(issue => Row("", null, "", "Run issue", "", issue.Message))),
            description, token));

        string?[] Row(string path, string? previous, string action, string status, string? bytes, string detail) =>
            moves ? [path, previous, action, status, bytes, detail, run] : [path, action, status, bytes, detail, run];
    }

    public static void Profile(Endpoint folder, string name, Profile profile)
    {
        profile.Validate();
        PlannedPaths.RequireExportOutside(folder, new WindowsFileSystem().Identify(profile.OriginalPath));
        WriteNew(folder, name, output => JsonSerializer.Serialize(output, new { Schema = 1, Profile = profile }, LocalState.Json));
    }

    internal static void WriteNew(Endpoint folder, string name, Action<Stream> write)
    {
        if (!RelativePath.IsSafeName(name) || Exclusions.IsReservedName(name))
            throw new SafetyException("Choose a regular report filename.");
        using var destination = WindowsFileSystem.Pin(folder);
        var temporary = $".copykeel-tmp-{Guid.NewGuid():N}";
        using var file = WindowsFileSystem.OpenFile(destination, temporary,
            WindowsNative.GenericWrite | WindowsNative.Delete, FileShare.Read, WindowsNative.CreateNew) ??
            throw new IOException("Cannot create the report.");
        using var stream = new FileStream(file, FileAccess.Write, 65536);
        try
        {
            write(stream);
            stream.Flush(flushToDisk: true);
            WindowsFileSystem.CheckCase(destination, name);
            WindowsNative.Rename(file, destination.Handle, name);
        }
        catch
        {
            WindowsNative.DeleteOwned(file);
            throw;
        }
    }

    private static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);
    private static string? Time(FileStamp? value) => value?.LastWriteUtc.ToString("O", CultureInfo.InvariantCulture);

    private static void WriteRows(Stream output, ReportFormat format, string[] headings, IEnumerable<string?[]> rows,
        string description, CancellationToken token)
    {
        if (format == ReportFormat.Json)
        {
            using var json = new Utf8JsonWriter(output);
            json.WriteStartObject();
            json.WriteString("summary", description);
            json.WriteStartArray("entries");
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                json.WriteStartObject();
                for (var index = 0; index < headings.Length; index++)
                    json.WriteString(headings[index], row[index]);
                json.WriteEndObject();
                if (json.BytesPending > 65_536)
                    json.Flush();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65_536, leaveOpen: true);
        if (format == ReportFormat.Text)
            writer.WriteLine(description);
        writer.WriteLine(string.Join(format == ReportFormat.Csv ? "," : "\t", headings));
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            writer.WriteLine(format == ReportFormat.Csv ? string.Join(",", row.Select(EscapeCsv)) :
                string.Join("\t", row.Select(value => value?.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '))));
        }
    }

    internal static string EscapeCsv(string? field)
    {
        field ??= "";
        var trimmed = field.AsSpan().TrimStart();
        if ((trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@') ||
            (field.Length > 0 && field[0] is '\r' or '\n' or '\t'))
            field = "'" + field;
        return "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
