using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace CopyKeel.Core;

public sealed record FolderIconFile(byte[] Contents, FileAttributes ParentAttributes, PathObservation Observation);

internal sealed record FolderIconEvidence(FileDigest SourceDigest, FileDigest OutputDigest, int OutputLength,
    FileAttributes FolderFlags, FileAttributes IniFlags, string? FreshScope, bool Relocated,
    bool ExternalReference, ImmutableArray<string> References, RestoreFile Source,
    RestoreFile? Target = null, bool MetadataOnly = false);

internal static class FolderIcons
{
    // Explorer's customization files are small. Never read arbitrary large .ini files into memory.
    internal const int MaximumBytes = 256 * 1024;
    internal const FileAttributes FolderFlags = FileAttributes.ReadOnly | FileAttributes.System;
    internal const FileAttributes IniFlags = FileAttributes.Hidden | FileAttributes.System;

    internal static bool IsSettings(string name) => name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    internal sealed record Projection(byte[] Contents, bool Relocated, bool External, ImmutableArray<string> References);

    internal static Projection? Project(byte[] bytes, Endpoint source, string settingsPath, string? freshScope)
    {
        if (!TryDecode(bytes, out var text, out var encoding, out var bom))
            return null;
        var references = ImmutableArray.CreateBuilder<string>();
        var external = false;
        var relocated = false;
        var found = false;
        var section = false;
        var output = new StringBuilder(text.Length);
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = newline < 0 ? text.Length : start + newline;
            var line = text[start..end];
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                section = trimmed.Equals("[.ShellClassInfo]", StringComparison.OrdinalIgnoreCase);
            if (section && trimmed.Length > 0 && trimmed[0] != ';' && trimmed[0] != '#')
            {
                var equal = line.IndexOf('=');
                if (equal >= 0)
                {
                    var key = line[..equal].Trim();
                    var resource = key.Equals("IconResource", StringComparison.OrdinalIgnoreCase);
                    if (resource || key.Equals("IconFile", StringComparison.OrdinalIgnoreCase))
                    {
                        var value = line[(equal + 1)..];
                        var path = value;
                        var suffix = "";
                        if (resource)
                        {
                            var comma = value.LastIndexOf(',');
                            if (comma >= 0 && int.TryParse(value.AsSpan(comma + 1).Trim(), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out _))
                            {
                                path = value[..comma];
                                suffix = value[comma..];
                            }
                        }
                        var name = path.Trim();
                        var quoted = name.Length >= 2 && name[0] == '"' && name[^1] == '"';
                        if (quoted) name = name[1..^1];
                        if (name.Length > 0)
                        {
                            found = true;
                            if (Resolve(source, settingsPath, freshScope, name) is { } reference)
                            {
                                if (references.Count < 64 && !references.Contains(reference.Relative, StringComparer.OrdinalIgnoreCase))
                                    references.Add(reference.Relative);
                                if (reference.Portable is { } portable)
                                {
                                    var left = path.Length - path.TrimStart().Length;
                                    var right = path.Length - path.TrimEnd().Length;
                                    var replacement = quoted ? "\"" + portable + "\"" : portable;
                                    line = line[..(equal + 1)] + path[..left] + replacement +
                                        (right == 0 ? "" : path[^right..]) + suffix;
                                    relocated = true;
                                }
                            }
                            else
                                external = true;
                        }
                    }
                }
            }
            output.Append(line);
            if (newline < 0) break;
            var next = end + 1;
            if (text[end] == '\r' && next < text.Length && text[next] == '\n') next++;
            output.Append(text.AsSpan(end, next - end));
            start = next;
        }
        if (!found) return null;
        if (!relocated) return new(bytes, false, external, references.ToImmutable());
        try
        {
            var body = encoding.GetBytes(output.ToString());
            var rewritten = new byte[bom.Length + body.Length];
            bom.CopyTo(rewritten, 0);
            body.CopyTo(rewritten, bom.Length);
            if (rewritten.Length > MaximumBytes)
                return new(bytes, false, true, references.ToImmutable());
            return new(rewritten, true, external, references.ToImmutable());
        }
        catch (EncoderFallbackException)
        {
            return new(bytes, false, true, references.ToImmutable());
        }
    }

    private static (string Relative, string? Portable)? Resolve(Endpoint source, string settingsPath,
        string? scope, string value)
    {
        try
        {
            var path = Environment.ExpandEnvironmentVariables(value).Replace('/', '\\');
            if (path.StartsWith("\\\\?\\", StringComparison.Ordinal) && path.Length > 6 && path[5] == ':')
                path = path[4..]; // Extended-length DOS path.
            if (path.Contains('%') || path.StartsWith(@"\\") && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return null;
            var root = source.DisplayPath;
            var folder = Path.Combine(root, RelativePath.Parent(settingsPath));
            var absolute = Path.IsPathRooted(path);
            string full;
            if (Path.IsPathFullyQualified(path))
                full = Path.GetFullPath(path);
            else if (path.StartsWith('\\') && !path.StartsWith(@"\\"))
                full = Path.GetFullPath(Path.Combine(Path.GetPathRoot(root)!, path.TrimStart('\\')));
            else if (Path.IsPathRooted(path))
                return null; // Drive-relative C:filename is ambiguous.
            else
                full = Path.GetFullPath(path, folder);
            var relative = Path.GetRelativePath(root, full);
            if (Outside(relative))
                relative = Path.GetRelativePath(Path.Combine(Path.GetPathRoot(root)!, source.RelativeRoot), full);
            // Volume-GUID paths can also be written by shell/customization tools.
            if (Outside(relative))
                relative = Path.GetRelativePath(source.CanonicalPath, full);
            RelativePath.Validate(relative);
            if (relative.Split('\\').Any(Exclusions.IsReservedName) ||
                scope is not null && !relative.StartsWith(scope + "\\", StringComparison.OrdinalIgnoreCase))
                return null;
            var portable = absolute ? Path.GetRelativePath(RelativePath.Parent(settingsPath).Length == 0
                ? root : Path.Combine(root, RelativePath.Parent(settingsPath)), Path.Combine(root, relative)) : null;
            return (relative, portable);
        }
        catch (Exception failure) when (failure is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }

        static bool Outside(string relative) => Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(@"..\");
    }

    private static bool TryDecode(byte[] bytes, out string text, out Encoding encoding, out byte[] bom)
    {
        // Preserve the exact source encoding and BOM, including Windows ANSI desktop.ini files.
        encoding = new UTF8Encoding(false, true);
        bom = [];
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }))
        {
            encoding = new UnicodeEncoding(false, false, true);
            bom = [0xff, 0xfe];
        }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff }))
        {
            encoding = new UnicodeEncoding(true, false, true);
            bom = [0xfe, 0xff];
        }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            bom = [0xef, 0xbb, 0xbf];
        try
        {
            text = encoding.GetString(bytes, bom.Length, bytes.Length - bom.Length);
        }
        catch (DecoderFallbackException) when (bom.Length == 0)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                encoding = Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                text = encoding.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                text = "";
                return false;
            }
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
        try
        {
            return !text.Contains('\0') && encoding.GetBytes(text).AsSpan().SequenceEqual(bytes.AsSpan(bom.Length));
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
