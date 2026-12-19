using System.Text;
using System.Text.RegularExpressions;

namespace CopyKeel.Core;

public sealed class Exclusions
{
    private readonly Regex[] patterns;
    private readonly HashSet<string> exact = new(StringComparer.OrdinalIgnoreCase);

    public Exclusions(IEnumerable<string> rules)
    {
        var distinct = rules.Select(rule => rule?.Trim() ?? "").Where(rule => rule.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(513).ToArray();
        if (distinct.Length > 512)
            throw new ArgumentException("Use at most 512 distinct exclusion rules.");
        foreach (var rule in distinct.Where(rule => rule.StartsWith('/')))
        {
            var relative = rule[1..].Replace('/', '\\');
            RelativePath.Validate(relative);
            exact.Add(relative);
        }
        patterns = distinct.Where(rule => !rule.StartsWith('/')).Select(Compile).ToArray();
    }

    public static bool IsReservedName(string name) =>
        name.Equals(".CopyKeel", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".copykeel-tmp-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".copykeel-rollback-", StringComparison.OrdinalIgnoreCase);

    // Recovery files have an exact generated suffix. A user file such as
    // ".copykeel-tmp-notes" cannot belong to a transaction.
    public static bool IsPotentialArtifact(string name) =>
        name.Equals(".CopyKeel", StringComparison.OrdinalIgnoreCase) ||
        GeneratedName(name, ".copykeel-tmp-") || GeneratedName(name, ".copykeel-rollback-");

    private static bool GeneratedName(string name, string prefix) =>
        name.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    public bool Matches(string relative, FileAttributes attributes)
    {
        if (exact.Contains(relative.Replace('/', '\\')))
            return true;
        if (patterns.Length == 0)
            return false;
        var normalized = relative.Replace('\\', '/');
        return patterns.Any(pattern => pattern.IsMatch(normalized) ||
            (attributes.HasFlag(FileAttributes.Directory) && pattern.IsMatch(normalized + "/")));
    }

    internal bool Matches(string parent, string name, FileAttributes attributes)
    {
        return (exact.Count > 0 || patterns.Length > 0) && Matches(RelativePath.Join(parent, name), attributes);
    }

    private static Regex Compile(string input)
    {
        var rule = input.Replace('\\', '/');
        if (rule.Length > 300 || rule.StartsWith('/') || rule.Contains("//", StringComparison.Ordinal) ||
            rule.Split('/').Any(part => part is "." or "..") || rule.Any(character => character < 32 || "<>:\"|".Contains(character)))
            throw new ArgumentException($"Invalid exclusion rule: {input}");

        var pattern = new StringBuilder(rule.Contains('/') ? @"\A" : @"(?:\A|/)");
        for (var index = 0; index < rule.Length; index++)
        {
            var character = rule[index];
            if (character == '*' && index + 1 < rule.Length && rule[index + 1] == '*')
            {
                index++;
                if (index + 1 < rule.Length && rule[index + 1] == '/')
                {
                    pattern.Append("(?:.*/)?");
                    index++;
                }
                else
                    pattern.Append(".*");
            }
            else
                pattern.Append(character switch { '*' => "[^/]*", '?' => "[^/]", _ => Regex.Escape(character.ToString()) });
        }
        pattern.Append(@"\z");
        try
        {
            return new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException error)
        {
            throw new ArgumentException($"Exclusion pattern is too complex: {input}", error);
        }
    }
}
