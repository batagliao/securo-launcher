using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed record LauncherSettings
{
    public string InstallationDirectory { get; init; } = "";
    public string ComposeFile { get; init; } = "docker-compose.prod.yml";
    public string ProjectName { get; init; } = "";
    public string ApplicationUrl { get; init; } = "";
    public bool AutoStart { get; init; } = true;
    public bool OpenBrowser { get; init; } = true;
    public bool StopOnClose { get; init; } = true;
    public bool StopDesktop { get; init; }
    public bool DarkTheme { get; init; }
    public int StartupSeconds { get; init; } = 600;
    public int ShutdownSeconds { get; init; } = 90;
    [JsonIgnore]
    public bool IsManaged => InstallationDirectory.Length == 0;
    internal string? ManagedComposeDirectory { get; init; }
    internal string? ManagedDatabaseVolume { get; init; }
    internal bool UsesManagedCompose => ManagedComposeDirectory is not null;
    internal string ComposePath => Path.Combine(ManagedComposeDirectory ?? InstallationDirectory, ComposeFile);

    public LauncherSettings Validate()
    {
        if (!IsManaged && ProjectName.Length > 0 && !Regex.IsMatch(ProjectName, @"\A[a-z0-9][a-z0-9_-]*\z"))
            throw new LauncherException("Use lowercase letters, digits, hyphens or underscores for the project name. Start with a letter or digit.");
        if (ApplicationUrl.Length > 0 && (!Uri.TryCreate(ApplicationUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != "http" || uri.Host is not ("localhost" or "127.0.0.1") ||
            uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0))
            throw new LauncherException("Enter a local HTTP origin, such as http://localhost:3000, or leave it blank to detect it.");
        if (StartupSeconds is < 15 or > 3600 || ShutdownSeconds is < 15 or > 3600)
            throw new LauncherException("Use a timeout between 15 and 3600 seconds.");
        if (IsManaged)
            return this;
        if (!Directory.Exists(InstallationDirectory))
            throw new LauncherException("Select an existing Securo installation folder or leave the folder blank to run the managed deployment.");
        if (string.IsNullOrWhiteSpace(ComposeFile) ||
            ComposeFile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !File.Exists(ComposePath))
            throw new LauncherException("Enter the filename of the production Compose file in that folder.");
        return this with { InstallationDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(InstallationDirectory)) };
    }
}

public sealed class LauncherException(string message) : Exception(message);

public sealed class SettingsStore(string directory)
{
    private string FileName => Path.Combine(directory, "settings.json");

    public async Task<LauncherSettings> LoadAsync()
    {
        if (!File.Exists(FileName))
            return new LauncherSettings();

        await using var stream = File.OpenRead(FileName);
        return await JsonSerializer.DeserializeAsync<LauncherSettings>(stream,
            new JsonSerializerOptions { RespectNullableAnnotations = true }) ?? new LauncherSettings();
    }

    public async Task SaveAsync(LauncherSettings settings)
    {
        Directory.CreateDirectory(directory);
        var temporary = FileName + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary,
                JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FileName, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
