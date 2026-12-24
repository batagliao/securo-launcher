using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SecuroLauncher.Core;

public sealed partial class ManagedDeployment(string directory, HttpClient http)
{
    internal const string ProjectName = "securo-launcher-local";
    internal const string LockFile = "images.lock.yml";
    private const string ComposeFile = "docker-compose.prod.yml";
    private const string StateFile = "release.json";
    private const string BackendDigest = "sha256:aab0ed21019ef0f1f3da1b8557f27a9ea13dba440e828b754d17238862bfcb6a";
    private const string FrontendDigest = "sha256:526b6a7fbe5bdc3861335ad3f62f909f12a3a286a804192dfc58d337d875b443";
    private static readonly DeploymentRelease Legacy = new("v0.28.0",
        "CE3D2FF5EF9598AC2CCBA8E5256CC6B4C64CC9300D8CCB5060231FD81255715F", BackendDigest, FrontendDigest);
    private readonly ReleaseRegistry registry = new(http);
    private string Root => Path.GetFullPath(directory);

    private const string ImageLock = """
        services:
          db:
            image: docker.io/pgvector/pgvector@sha256:e6d8e5e37ceb25639628e11ca011b90ff6f2b7beb9c2698b2575f3b0038a4c30
          redis:
            image: docker.io/library/redis@sha256:7c001f908c1ff6b7cb87fabf75dce17abea4de0f4a4a1e26d94a43a7c2a4ddb2
          frontend:
            image: ghcr.io/securo-finance/securo-frontend@sha256:526b6a7fbe5bdc3861335ad3f62f909f12a3a286a804192dfc58d337d875b443
            environment:
              FRONTEND_URL: ${FRONTEND_URL:-http://localhost:3000}
          backend:
            <<: &securo-backend
              image: ghcr.io/securo-finance/securo-backend@sha256:aab0ed21019ef0f1f3da1b8557f27a9ea13dba440e828b754d17238862bfcb6a
            ports: !reset []
          migrate: *securo-backend
          celery-worker: *securo-backend
          celery-beat: *securo-backend
          mcp-server: *securo-backend
          plugins-runner: *securo-backend
          plugins-egress: *securo-backend
        """;

    internal async Task<LauncherSettings> PrepareAsync(LauncherSettings settings,
        bool allowDownload, CancellationToken token)
    {
        var state = await ReadStateAsync(token);
        var environment = Path.Combine(Root, ".env");
        if (state is { Initializing: false } && !File.Exists(environment))
            throw new LauncherException("The managed Securo .env file is missing. Restore it before using the existing deployment.");
        if (state is null)
        {
            if (!allowDownload)
                throw new LauncherException("Click Start Securo to download and prepare the managed deployment.");
            if (File.Exists(environment))
                throw new LauncherException("The managed release metadata is missing. Restore release.json before starting the existing deployment.");
            try
            {
                var release = await StageAsync(await registry.LatestTagAsync(token), token);
                state = new DeploymentState(release, Initializing: true);
                await SaveStateAsync(state, token);
            }
            catch (HttpRequestException)
            {
                throw new LauncherException("Could not download the latest Securo release or resolve its images. Check GitHub and retry.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new LauncherException("The Securo release request timed out. Check your connection and retry.");
            }
            catch (JsonException)
            {
                throw new LauncherException("GitHub returned an invalid Securo release response. Try again later.");
            }
        }

        if (state.Initializing)
        {
            if (!allowDownload)
                throw new LauncherException("Click Start Securo to finish preparing the managed deployment.");
            if (!File.Exists(environment))
            {
                var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                await WriteAsync(environment, Encoding.UTF8.GetBytes(
                    $"POSTGRES_PASSWORD={password}\nSECRET_KEY={secret}\n"), replace: false, token);
            }
            state = state with { Initializing = false };
            await SaveStateAsync(state, token);
        }

        if (allowDownload && state.PendingBackup is not null)
            throw new LauncherException($"A Securo update did not finish. Startup is paused. Database backup: {state.PendingBackup}");
        return await ResolveFilesAsync(settings, state.Release, state.Legacy, token, state.DatabaseVolume);
    }

    internal async Task<SecuroUpdate?> FindUpdateAsync(CancellationToken token)
    {
        var state = await ReadStateAsync(token);
        if (state is null || state.Initializing || state.PendingBackup is not null)
            return null;
        var tag = await registry.LatestTagAsync(token);
        return ReleaseRegistry.ParseVersion(tag) > ReleaseRegistry.ParseVersion(state.Release.Tag)
            ? new SecuroUpdate(state.Release.Tag, tag) : null;
    }

    internal async Task<DeploymentRelease> StageAsync(string tag, CancellationToken token)
    {
        var (compose, backend, frontend) = await registry.DownloadAsync(tag, token);
        var release = new DeploymentRelease(tag, Convert.ToHexString(SHA256.HashData(compose)), backend, frontend);
        var folder = ReleaseFolder(tag);
        Directory.CreateDirectory(folder);
        await WriteAsync(Path.Combine(folder, ComposeFile), compose, replace: false, token);
        await WriteAsync(Path.Combine(folder, LockFile), Encoding.UTF8.GetBytes(Lock(release)), replace: false, token);
        return release;
    }

    internal async Task<LauncherSettings> ResolveFilesAsync(LauncherSettings settings,
        DeploymentRelease release, bool legacy, CancellationToken token, string? databaseVolume = null)
    {
        if (databaseVolume is not null && !IsRecoveryVolume(databaseVolume))
            throw new LauncherException("The managed database volume name is invalid.");
        var folder = legacy ? Root : ReleaseFolder(release.Tag);
        var compose = Path.Combine(folder, ComposeFile);
        var imageLock = Path.Combine(folder, LockFile);
        if (!File.Exists(compose) || !File.Exists(imageLock) ||
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(compose, token))) != release.ComposeHash ||
            NormalizeLineEndings(await File.ReadAllTextAsync(imageLock, token)) != Lock(release))
            throw new LauncherException("The cached Securo release failed verification. Restore its original Compose and image lock files.");

        return settings with
        {
            InstallationDirectory = Root,
            ComposeFile = ComposeFile,
            ProjectName = ProjectName,
            ManagedComposeDirectory = folder,
            ManagedDatabaseVolume = databaseVolume
        };
    }

    internal async Task<DeploymentState?> ReadStateAsync(CancellationToken token)
    {
        var file = Path.Combine(Root, StateFile);
        if (!File.Exists(file))
            return File.Exists(Path.Combine(Root, ComposeFile)) ? new DeploymentState(Legacy, Legacy: true) : null;
        var state = JsonSerializer.Deserialize<DeploymentState>(await File.ReadAllBytesAsync(file, token));
        if (state is null || state.Release is null || ReleaseRegistry.ParseVersion(state.Release.Tag) is null ||
            !ReleaseRegistry.IsDigest(state.Release.Backend) || !ReleaseRegistry.IsDigest(state.Release.Frontend))
            throw new LauncherException("The cached Securo release metadata is invalid.");
        return state;
    }

    internal Task SaveStateAsync(DeploymentState state, CancellationToken token) =>
        WriteAsync(Path.Combine(Root, StateFile), JsonSerializer.SerializeToUtf8Bytes(state), replace: true, token);

    internal string BackupFolder => Path.Combine(Root, "upgrade-backups");

    private string ReleaseFolder(string tag) => Path.Combine(Root, "releases", tag);

    private static string Lock(DeploymentRelease release) =>
        NormalizeLineEndings(ImageLock).Replace(BackendDigest, release.Backend, StringComparison.Ordinal)
            .Replace(FrontendDigest, release.Frontend, StringComparison.Ordinal);

    private static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static async Task WriteAsync(string path, byte[] content, bool replace, CancellationToken token)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, content, token);
            try { File.Move(temporary, path, overwrite: replace); }
            catch (IOException) when (!replace && File.Exists(path)) { }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal sealed record DeploymentRelease(string Tag, string ComposeHash, string Backend, string Frontend);
    internal sealed record DeploymentState(DeploymentRelease Release, bool Legacy = false, string? PendingBackup = null,
        bool Initializing = false, string? DatabaseVolume = null, string? PreviousDatabaseVolume = null,
        DeploymentRelease? RecoveryRelease = null, bool RecoveryLegacy = false);
}
