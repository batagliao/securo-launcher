using System.Security.Cryptography;

namespace SecuroLauncher.Core;

public sealed class ManagedDeployment(string directory, HttpClient http)
{
    internal const string ProjectName = "securo-launcher-local";
    internal const string LockFile = "images.lock.yml";
    private const string ComposeFile = "docker-compose.prod.yml";
    private const string Source = "https://raw.githubusercontent.com/securo-finance/securo/98332fb83ba1b7f1cc660542b60c2a01c7012caf/docker-compose.prod.yml";
    private const string SourceHash = "CE3D2FF5EF9598AC2CCBA8E5256CC6B4C64CC9300D8CCB5060231FD81255715F";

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
        var folder = Path.GetFullPath(directory);
        var compose = Path.Combine(folder, ComposeFile);
        var environment = Path.Combine(folder, ".env");
        var imageLock = Path.Combine(folder, LockFile);
        if (!File.Exists(compose) && !allowDownload)
            throw new LauncherException("Click Start Securo to download and prepare the managed deployment.");

        Directory.CreateDirectory(folder);
        if (File.Exists(compose) && !File.Exists(environment))
            throw new LauncherException("The managed Securo .env file is missing. Restore it before using the existing deployment.");

        byte[] source;
        if (File.Exists(compose))
        {
            source = await File.ReadAllBytesAsync(compose, token);
        }
        else
        {
            try
            {
                source = await http.GetByteArrayAsync(Source, token);
            }
            catch (HttpRequestException)
            {
                throw new LauncherException("Could not download Securo's production Compose file from GitHub. Check your connection and retry.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new LauncherException("The GitHub download timed out. Check your connection and retry.");
            }
        }

        if (Convert.ToHexString(SHA256.HashData(source)) != SourceHash)
            throw new LauncherException("The managed Compose file failed verification. Restore the original file before starting Securo.");

        if (!File.Exists(environment))
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await WriteNewAsync(environment, System.Text.Encoding.UTF8.GetBytes(
                $"POSTGRES_PASSWORD={password}\nSECRET_KEY={secret}\n"), token);
        }

        if (!File.Exists(imageLock))
            await WriteNewAsync(imageLock, System.Text.Encoding.UTF8.GetBytes(ImageLock), token);
        if (await File.ReadAllTextAsync(imageLock, token) != ImageLock)
            throw new LauncherException("The managed image lock differs from this release. Restore the original image lock to start Securo.");

        if (!File.Exists(compose))
            await WriteNewAsync(compose, source, token);

        return settings with
        {
            InstallationDirectory = folder,
            ComposeFile = ComposeFile,
            ProjectName = ProjectName,
            UsesManagedCompose = true
        };
    }

    private static async Task WriteNewAsync(string path, byte[] content, CancellationToken token)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, content, token);
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
