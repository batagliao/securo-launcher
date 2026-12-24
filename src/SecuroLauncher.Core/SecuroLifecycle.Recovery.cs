using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed record DatabaseRecoveryInfo(string? SuggestedBackup, VerifiedDatabaseRestore? VerifiedRestore);
public sealed record DatabaseActivation(string ActiveVolume, string PreviousVolume);

public sealed partial class SecuroLifecycle
{
    private const string RecoveryLabel = "io.securo.launcher.recovery";
    private const string RecoveryArchive = "/tmp/securo-restore.dump";

    public async Task<DatabaseRecoveryInfo> GetRecoveryInfoAsync(LauncherSettings settings, CancellationToken token)
    {
        if (!settings.IsManaged || managedDeployment is null)
            return new DatabaseRecoveryInfo(null, null);
        var state = await managedDeployment.ReadStateAsync(token);
        var saved = await managedDeployment.ReadRecoveryAsync(token);
        return new DatabaseRecoveryInfo(state?.PendingBackup, saved?.Restore);
    }

    public async Task<VerifiedDatabaseRestore> RestoreDatabaseAsync(LauncherSettings settings, string backupPath,
        IProgress<string> progress, CancellationToken token)
    {
        var deployment = RequireManagedRecovery(settings);
        backupPath = Path.GetFullPath(backupPath);
        await using (var file = File.OpenRead(backupPath))
        {
            var header = new byte[5];
            if (await file.ReadAsync(header, token) != header.Length || !header.AsSpan().SequenceEqual("PGDMP"u8))
                throw new LauncherException("Select a PostgreSQL custom-format backup (.dump).");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.StartupSeconds + 600));
        var ct = deadline.Token;
        var current = await deployment.ReadStateAsync(ct);
        if (current is null || current.Initializing)
            throw new LauncherException("Start the managed Securo deployment before using database recovery.");

        var environmentHash = await deployment.EnvironmentHashAsync(ct);
        var (release, legacy) = deployment.RecoveryTarget(current);
        var resolved = await deployment.ResolveFilesAsync(settings, release, legacy, ct);
        var project = await ReadProjectAsync(resolved, forStartup: true, ct);
        using var model = await EffectiveComposeAsync(project, ct);
        var services = model.RootElement.GetProperty("services");
        var database = GetRecoveryDatabase(services);
        var databasePassword = database.GetProperty("environment").TryGetProperty("POSTGRES_PASSWORD", out var password)
            ? password.GetString() : null;
        if (string.IsNullOrWhiteSpace(databasePassword))
            throw new LauncherException("The managed database password is unavailable.");

        var requiredServices = new[] { "db", "redis", "backend", "frontend" };
        if (requiredServices.Any(name => !services.TryGetProperty(name, out _)))
            throw new LauncherException("The managed release is missing a service required to verify the restored database.");
        var images = requiredServices.ToDictionary(name => name, name => services.GetProperty(name).GetProperty("image").GetString()!);

        progress.Report($"Preparing an isolated restore for Securo {release.Tag}…");
        await CheckPrerequisitesAsync(ct);
        await EnsureEngineAsync(progress, ct);
        if (await deployment.ReadAttemptAsync(ct) is { } interrupted)
        {
            if (!await CleanRecoveryAsync(interrupted))
                throw new LauncherException("Could not stop containers from the previous restore attempt. Check Docker Desktop and retry.");
            deployment.ClearAttempt();
        }

        foreach (var image in images.Values.Distinct())
        {
            var cached = await RunAsync(Engine("image", "inspect", "--format", "{{.Id}}", image), ct);
            if (cached.ExitCode != 0)
                await RequireAsync(Engine("pull", image), "Could not fetch the pinned image needed for recovery.", ct);
        }

        var volume = "securo-launcher-recovery-" + Guid.NewGuid().ToString("N");
        var db = volume + "-db";
        await deployment.SaveAttemptAsync(volume, ct);
        try
        {
            await RequireAsync(Engine("network", "create", "--internal", "--label", RecoveryLabel + "=" + volume, volume),
                "Could not create the private restore network.", ct);
            await RequireAsync(Engine("volume", "create", "--label", RecoveryLabel + "=" + volume, volume),
                "Could not create the new database volume.", ct);
            await CheckRecoveryVolumeAsync(volume, ct);

            progress.Report("Restoring the backup into the new volume…");
            await RunRecoveryContainerAsync(volume, "db", images["db"], [
                "--mount", $"type=volume,source={volume},target=/var/lib/postgresql/data",
                "--env", "POSTGRES_USER=postgres", "--env", "POSTGRES_DB=securo", "--env", "POSTGRES_PASSWORD"
            ], [], new Dictionary<string, string?> { ["POSTGRES_PASSWORD"] = databasePassword }, ct);
            await WaitForRecoveryProbeAsync(db, ["pg_isready", "--quiet", "-h", "127.0.0.1", "-U", "postgres", "-d", "securo"],
                "The new PostgreSQL container did not become ready.", ct);
            await RequireAsync(Engine("cp", backupPath, db + ":" + RecoveryArchive),
                "Could not copy the backup into the isolated database container.", ct);
            await ExecDatabaseAsync(db, ["pg_restore", "--list", RecoveryArchive],
                "PostgreSQL could not read the archive. Check that it is a valid and compatible custom-format backup.", ct);
            await ExecDatabaseAsync(db, ["pg_restore", "--exit-on-error", "--single-transaction", "--no-owner", "--no-privileges",
                "--username=postgres", "--dbname=securo", RecoveryArchive], "PostgreSQL could not restore this backup.", ct);
            await ExecDatabaseAsync(db, ["psql", "-X", "-At", "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", "securo",
                "-c", "SELECT count(*) FROM public.transactions"], "The restored database does not have the expected Securo tables.", ct);

            progress.Report("Checking the restored schema and Securo health on the private network…");
            await VerifyRecoveredApplicationAsync(volume, images, databasePassword, services, ct);

            var result = new VerifiedDatabaseRestore(backupPath, volume, release.Tag);
            var candidate = new ManagedDeployment.RecoveryCandidate(result, current, release, legacy, environmentHash);
            await deployment.SaveRecoveryAsync(candidate, ct);
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException("Restore verification timed out. The previous database is still selected. Retry with the backup to create another volume.");
        }
        finally
        {
            if (await CleanRecoveryAsync(volume))
                deployment.ClearAttempt();
            else
                progress.Report("Some isolated restore containers could not be cleaned up. The next restore attempt will retry cleanup.");
        }
    }

    public async Task<DatabaseActivation> UseRestoredDatabaseAsync(LauncherSettings settings,
        IProgress<string> progress, CancellationToken token)
    {
        var deployment = RequireManagedRecovery(settings);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.ShutdownSeconds * 4 + 60));
        var ct = deadline.Token;

        var candidate = await deployment.ReadRecoveryAsync(ct) ??
            throw new LauncherException("There is no verified restore for the current deployment. Restore the backup again.");
        var currentSettings = await ResolveAsync(settings, allowDownload: false, ct);
        var current = await ReadProjectAsync(currentSettings, forStartup: false, ct);
        var nextSettings = await deployment.ResolveFilesAsync(settings, candidate.Release, candidate.Legacy, ct, candidate.Restore.Volume);
        var next = await ReadProjectAsync(nextSettings, forStartup: true, ct);
        using var currentModel = await EffectiveComposeAsync(current, ct);
        using var nextModel = await EffectiveComposeAsync(next, ct);
        GetRecoveryDatabase(currentModel.RootElement.GetProperty("services"));
        GetRecoveryDatabase(nextModel.RootElement.GetProperty("services"));
        var previousVolume = currentModel.RootElement.GetProperty("volumes").GetProperty("pgdata").GetProperty("name").GetString()!;
        var nextVolume = nextModel.RootElement.GetProperty("volumes").GetProperty("pgdata").GetProperty("name").GetString();
        if (nextVolume != candidate.Restore.Volume || nextVolume == previousVolume)
            throw new LauncherException("Compose did not select the separate verified volume.");

        await EnsureEngineAsync(progress, ct);
        await CheckRecoveryVolumeAsync(candidate.Restore.Volume, ct);
        var users = await RequireAsync(Engine("ps", "--all", "--quiet", "--filter", "volume=" + candidate.Restore.Volume),
            "Could not check which containers use the recovered volume.", ct);
        if (!string.IsNullOrWhiteSpace(users))
            throw new LauncherException("The recovered volume is still attached to a container. Retry restore cleanup before switching.");

        await CheckOwnershipAsync(current, await ProjectIdsAsync(current, all: true, ct), ct);
        progress.Report("Stopping the managed Securo project before switching databases…");
        await StopForUpdateAsync(current, ct);
        var stopped = await ProjectIdsAsync(current, all: true, ct);
        await CheckOwnershipAsync(current, stopped, ct);
        if (stopped.Length > 0)
        {
            // With no --volumes, Docker only removes the stopped containers. Start recreates them with the new volume.
            await RequireAsync(Engine(["rm", .. stopped]), "Could not remove the stopped Securo containers for the database switch.", ct);
        }

        await deployment.SaveStateAsync(candidate.ExpectedState with
        {
            Release = candidate.Release,
            Legacy = candidate.Legacy,
            DatabaseVolume = candidate.Restore.Volume,
            PreviousDatabaseVolume = previousVolume,
            PendingBackup = null,
            RecoveryRelease = null,
            RecoveryLegacy = false
        }, CancellationToken.None);

        return new DatabaseActivation(candidate.Restore.Volume, previousVolume);
    }

    private ManagedDeployment RequireManagedRecovery(LauncherSettings settings) =>
        settings.IsManaged && managedDeployment is not null ? managedDeployment :
            throw new LauncherException("Database recovery is available for the launcher-managed deployment.");

    private static JsonElement GetRecoveryDatabase(JsonElement services)
    {
        if (!services.TryGetProperty("db", out var db) || !db.TryGetProperty("environment", out var environment) ||
            !environment.TryGetProperty("POSTGRES_USER", out var user) || user.GetString() != "postgres" ||
            !environment.TryGetProperty("POSTGRES_DB", out var name) || name.GetString() != "securo" ||
            !NamedMounts(db).Any(mount => mount.GetProperty("source").GetString() == "pgdata" &&
                mount.GetProperty("target").GetString() == "/var/lib/postgresql/data"))
            throw new LauncherException("This Compose configuration does not use the supported managed Securo database layout.");
        return db;
    }

    private async Task CheckRecoveryVolumeAsync(string volume, CancellationToken token)
    {
        var label = await RequireAsync(Engine("volume", "inspect", "--format",
            "{{index .Labels \"" + RecoveryLabel + "\"}}", volume), "The recovered database volume is missing.", token);
        if (label.Trim() != volume)
            throw new LauncherException("Docker could not verify ownership of the recovered database volume.");
    }

    private async Task VerifyRecoveredApplicationAsync(string volume, Dictionary<string, string> images, string password,
        JsonElement services, CancellationToken token)
    {
        var backend = volume + "-backend";
        var environment = services.GetProperty("backend").GetProperty("environment");
        var secret = environment.TryGetProperty("SECRET_KEY", out var value) ? value.GetString() : null;

        await RunRecoveryContainerAsync(volume, "redis", images["redis"], [], [], null, token);
        await RunRecoveryContainerAsync(volume, "backend", images["backend"], [
            "--workdir", "/app", "--entrypoint", "sh",
            "--env", "DATABASE_URL", "--env", "REDIS_URL=redis://redis:6379/0", "--env", "SECRET_KEY"
        ], ["-ec", "alembic current --check-heads && exec uvicorn app.main:app --host 0.0.0.0 --port 8000"],
            new Dictionary<string, string?> {
                ["DATABASE_URL"] = $"postgresql+asyncpg://postgres:{Uri.EscapeDataString(password)}@db:5432/securo",
                ["SECRET_KEY"] = string.IsNullOrEmpty(secret) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : secret
            }, token);
        await WaitForRecoveryProbeAsync(backend, ["python", "-c",
            "import urllib.request; assert urllib.request.urlopen('http://127.0.0.1:8000/api/health', timeout=3).status == 200"],
            "Securo could not open the restored schema. Use a backup compatible with the selected release.", token);

        await RunRecoveryContainerAsync(volume, "frontend", images["frontend"],
            ["--env", "BACKEND_URL=http://backend:8000", "--env", "FRONTEND_URL=http://localhost:3000"], [], null, token);
        await WaitForRecoveryProbeAsync(backend, ["python", "-c",
            "import urllib.request; assert all(urllib.request.urlopen('http://frontend:8080' + path, timeout=3).status == 200 for path in ('/', '/api/health'))"],
            "The isolated frontend and API did not become ready.", token);
    }

    private Task<string> RunRecoveryContainerAsync(string volume, string service, string image, string[] options,
        string[] command, IReadOnlyDictionary<string, string?>? environment, CancellationToken token) =>
        RequireAsync(Engine(["run", "--detach", "--rm", "--pull", "never", "--network", volume, "--network-alias", service,
            "--name", volume + "-" + service, "--label", RecoveryLabel + "=" + volume, .. options, image, .. command])
            with { Environment = environment }, $"Could not start the isolated {service} container.", token);

    private async Task WaitForRecoveryProbeAsync(string container, string[] arguments, string error, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (true)
            {
                if ((await RunAsync(Engine(["exec", container, .. arguments]), deadline.Token)).ExitCode == 0)
                    return;
                var running = await RunAsync(Engine("inspect", "--type", "container", "--format", "{{.State.Running}}", container), deadline.Token);
                if (running.ExitCode != 0 || running.Output.Trim() != "true")
                    throw new LauncherException(error);
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException(error);
        }
    }

    private async Task<bool> CleanRecoveryAsync(string volume)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var filter = "label=" + RecoveryLabel + "=" + volume;
        var list = Engine("ps", "--all", "--quiet", "--no-trunc", "--filter", filter);
        try
        {
            var ids = await RunAsync(list, ct);
            if (ids.ExitCode != 0)
                return false;
            foreach (var id in Lines(ids.Output))
            {
                if (!Regex.IsMatch(id, @"\A[0-9a-f]{64}\z"))
                    return false;
                await RunAsync(Engine("stop", "--time", "8", id), ct);
                await RunAsync(Engine("rm", id), ct); // A never-started helper might not have auto-removed.
            }
            var remaining = await RunAsync(list, ct);
            if (remaining.ExitCode != 0 || !string.IsNullOrWhiteSpace(remaining.Output))
                return false;
            var network = await RunAsync(Engine("network", "ls", "--quiet", "--filter", filter), ct);
            if (network.ExitCode != 0)
                return false;
            if (string.IsNullOrWhiteSpace(network.Output))
                return true;
            return (await RunAsync(Engine("network", "rm", volume), ct)).ExitCode == 0;
        }
        catch (Exception error) when (error is LauncherException or OperationCanceledException)
        {
            return false;
        }
    }
}
