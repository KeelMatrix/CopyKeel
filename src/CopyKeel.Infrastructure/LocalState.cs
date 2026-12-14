using System.Text.Json;
using System.Text.Json.Serialization;
using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);
public sealed record AppSettings
{
    public AppTheme Theme { get; init; }
    public WindowPlacement? Window { get; init; }
    public string[] HiddenColumns { get; init; } = [];
    public bool FlatResults { get; init; }
    public int PageSize { get; init; } = 500;

    public void Validate()
    {
        if (!Enum.IsDefined(Theme) || PageSize is < 100 or > 2000 || HiddenColumns is null ||
            HiddenColumns.Length > 30 || HiddenColumns.Any(value => value is null || value.Length > 80))
            throw new ArgumentException("Invalid display settings.");
        if (Window is { } window && (!double.IsFinite(window.Left) || !double.IsFinite(window.Top) ||
            !double.IsFinite(window.Width) || !double.IsFinite(window.Height) ||
            window.Width is < 700 or > 32_000 || window.Height is < 500 or > 32_000))
            throw new ArgumentException("Invalid saved window bounds.");
    }
}

public sealed record StateRead<T>(T Value, string? Warning);

public sealed class LocalState
{
    private sealed record ProfileDocument(int Schema, Profile[] Profiles);
    private sealed record SettingsDocument(int Schema, AppSettings Settings);
    private sealed record ProfileFile(int Schema, Profile Profile);
    private const int Schema = 1;
    private const int MaxProfiles = 250;
    private const long SmallDocumentLimit = 2L << 20;
    private readonly System.Threading.Lock sync = new();

    internal static JsonSerializerOptions Json { get; } = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public LocalState(string? directory = null)
    {
        DirectoryPath = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopyKeel");
        Directory.CreateDirectory(DirectoryPath);
        Recovery = new RecoveryStore(Path.Combine(DirectoryPath, "Active"));
    }

    public string DirectoryPath { get; }
    public RecoveryStore Recovery { get; }

    public StateRead<Profile[]> LoadProfiles() => ReadSafe("profiles.json", Array.Empty<Profile>(), () =>
    {
        var document = ReadJson<ProfileDocument>(Path.Combine(DirectoryPath, "profiles.json"));
        ValidateSchema(document.Schema);
        ValidateProfiles(document.Profiles);
        return document.Profiles;
    });

    public StateRead<AppSettings> LoadSettings() => ReadSafe("settings.json", new AppSettings(), () =>
    {
        var document = ReadJson<SettingsDocument>(Path.Combine(DirectoryPath, "settings.json"));
        ValidateSchema(document.Schema);
        if (document.Settings is null)
            throw new ArgumentException("Settings are missing.");
        document.Settings.Validate();
        return document.Settings;
    });

    public void SaveProfiles(IEnumerable<Profile> profiles)
    {
        var snapshot = profiles.Take(MaxProfiles + 1).ToArray();
        ValidateProfiles(snapshot);
        lock (sync)
            WriteAtomic(Path.Combine(DirectoryPath, "profiles.json"), new ProfileDocument(Schema, snapshot));
    }

    public void SaveSettings(AppSettings settings)
    {
        settings.Validate();
        lock (sync)
            WriteAtomic(Path.Combine(DirectoryPath, "settings.json"), new SettingsDocument(Schema, settings));
    }

    public static Profile Import(string path)
    {
        var document = ReadJson<ProfileFile>(path);
        ValidateSchema(document.Schema);
        if (document.Profile is null)
            throw new ArgumentException("The imported profile is missing.");
        var imported = document.Profile with { Id = Guid.NewGuid(), LastCompared = null, LastSynchronized = null };
        imported.Validate();
        return imported;
    }

    public static void Export(string path, Profile profile)
    {
        var file = Path.GetFullPath(path);
        var folder = new WindowsFileSystem().Identify(Path.GetDirectoryName(file)!);
        ReportWriter.Profile(folder, Path.GetFileName(file), profile);
    }

    public void Log(string message)
    {
        lock (sync)
        {
            var path = Path.Combine(DirectoryPath, "diagnostic.log");
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 128_000)
                    File.Move(path, path + ".1", overwrite: true);
                var limited = message.Length > 1200 ? message[..1200] : message;
                File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {limited.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"CopyKeel diagnostic log unavailable. {error.Message}");
            }
        }
    }

    internal static T ReadJson<T>(string path, long limit = SmallDocumentLimit)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > limit)
            throw new ArgumentException("The configuration document exceeds its size limit.");
        return JsonSerializer.Deserialize<T>(input, Json) ?? throw new JsonException("The configuration is empty.");
    }

    internal static void WriteAtomic<T>(string path, T value, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temporary = Path.Combine(directory, $".copykeel-tmp-{Guid.NewGuid():N}");
        var created = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(output, value, Json);
                if (output.Length > SmallDocumentLimit)
                    throw new ArgumentException("The configuration exceeds its size limit.");
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (created && File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private StateRead<T> ReadSafe<T>(string name, T fallback, Func<T> read)
    {
        lock (sync)
        {
            try
            {
                return new(read(), null);
            }
            catch (FileNotFoundException)
            {
                return new(fallback, null);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                var warning = $"{name} could not be loaded. {failure.Message}";
                Log(warning);
                return new(fallback, warning);
            }
        }
    }

    private static void ValidateProfiles(Profile[] profiles)
    {
        if (profiles is null || profiles.Length > MaxProfiles || profiles.Any(profile => profile is null) ||
            profiles.Select(profile => profile.Id).Distinct().Count() != profiles.Length)
            throw new ArgumentException("Invalid or duplicate profiles, or too many profiles (limit 250).");
        foreach (var profile in profiles)
            profile.Validate();
    }

    private static void ValidateSchema(int version)
    {
        if (version != Schema)
            throw new ArgumentException("Unsupported CopyKeel configuration schema.");
    }
}
