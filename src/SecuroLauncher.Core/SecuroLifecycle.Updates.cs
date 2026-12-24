using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed partial class SecuroLifecycle
{
    public async Task<SecuroUpdate?> CheckForUpdateAsync(LauncherSettings settings, CancellationToken token)
    {
        if (!settings.IsManaged || managedDeployment is null)
            return null;

        try
        {
            return await managedDeployment.FindUpdateAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new LauncherException("Could not check for Securo updates. The installed release is still available.");
        }
    }

    public async Task<ProjectStatus> ApplyUpdateAsync(LauncherSettings settings, SecuroUpdate update,
        IProgress<string> progress, CancellationToken token)
    {
        if (!settings.IsManaged || managedDeployment is null)
            throw new LauncherException("The launcher can update only its managed Securo deployment.");

        settings = settings.Validate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.StartupSeconds + settings.ShutdownSeconds * 4 + 600));
        var ct = deadline.Token;

        var currentState = await managedDeployment.ReadStateAsync(ct);
        if (currentState is null || currentState.Initializing || currentState.PendingBackup is not null ||
            currentState.Release.Tag != update.InstalledTag ||
            !(ReleaseRegistry.ParseVersion(update.AvailableTag) > ReleaseRegistry.ParseVersion(update.InstalledTag)))
            throw new LauncherException("The update offer is no longer valid. Check for updates again.");

        ComposeProject? candidate = null;
        string? committedBackup = null;
        try
        {
            progress.Report($"Preparing Securo {update.AvailableTag} while the installed release is available…");
            await CheckPrerequisitesAsync(ct);
            var current = await ReadProjectAsync(await ResolveAsync(settings, allowDownload: false, ct), forStartup: true, ct);
            var nextRelease = await managedDeployment.StageAsync(update.AvailableTag, ct);
            var nextSettings = await managedDeployment.ResolveFilesAsync(settings, nextRelease, legacy: false, ct,
                currentState.DatabaseVolume);
            candidate = await ReadProjectAsync(nextSettings, forStartup: true, ct);
            await CheckUpgradeCompatibilityAsync(current, candidate, ct);

            await EnsureEngineAsync(progress, ct);
            await CheckOwnershipAsync(current, await ProjectIdsAsync(current, all: true, ct), ct);
            await RequireAsync(Compose(candidate.Settings, candidate.Name, candidate.Override, "pull", "--policy", "missing"),
                "Could not download the new release images. The installed release is still available.", ct);

            progress.Report("Pausing Securo to back up PostgreSQL…");
            await StopForUpdateAsync(current, ct);
            var backup = await BackUpDatabaseAsync(current, managedDeployment.BackupFolder, ct);
            progress.Report($"Verified database backup: {backup}");

            // Persist this before Compose can execute a migration. An interrupted update must not boot the old schema.
            var pending = currentState with
            {
                Release = nextRelease,
                Legacy = false,
                PendingBackup = backup,
                RecoveryRelease = currentState.Release,
                RecoveryLegacy = currentState.Legacy
            };
            await managedDeployment.SaveStateAsync(pending, ct);
            committedBackup = backup;

            progress.Report($"Recreating Securo containers for {update.AvailableTag} and waiting for migration…");
            await RequireAsync(Compose(candidate.Settings, candidate.Name, candidate.Override, "up", "--detach",
                "--wait", "--no-build", "--pull", "never"),
                "Compose could not start the new Securo release or complete its migration.", ct);
            var status = await WaitForReadyAsync(candidate, progress, ct);
            await managedDeployment.SaveStateAsync(pending with
            {
                PendingBackup = null,
                RecoveryRelease = null,
                RecoveryLegacy = false
            }, CancellationToken.None);
            return status;
        }
        catch (Exception error) when (committedBackup is not null &&
            error is LauncherException or OperationCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
            var stopped = await TryStopFailedUpdateAsync(candidate!);
            var details = error is LauncherException ? error.Message : "The new release could not be verified.";
            throw new LauncherException($"{details} {stopped} Database backup: {committedBackup}");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new LauncherException("The update could not finish preparation. Start the installed release to resume using Securo.");
        }
    }

    private async Task CheckUpgradeCompatibilityAsync(ComposeProject current, ComposeProject candidate, CancellationToken token)
    {
        using var previous = await EffectiveComposeAsync(current, token);
        using var next = await EffectiveComposeAsync(candidate, token);
        var oldServices = previous.RootElement.GetProperty("services");
        var newServices = next.RootElement.GetProperty("services");
        if (!previous.RootElement.TryGetProperty("volumes", out var oldVolumes) ||
            !next.RootElement.TryGetProperty("volumes", out var newVolumes))
            throw new LauncherException("Could not verify persistent volumes in the release configuration.");

        var compatible = new[] { "db", "redis" }.All(name => HasSameProperty(oldServices, newServices, name)) &&
            oldVolumes.EnumerateObject().All(volume => HasSameProperty(oldVolumes, newVolumes, volume.Name)) &&
            oldServices.EnumerateObject().All(service => newServices.TryGetProperty(service.Name, out var nextService) &&
                NamedMounts(service.Value).All(mount => NamedMounts(nextService).Any(newMount =>
                    JsonElement.DeepEquals(mount, newMount))));
        if (!compatible || !HasPinnedImages(newServices))
            throw new LauncherException("This release changes the database, cache, storage layout, or image requirements. The launcher left the installed release in place.");

        // The image lock pins the data services. Check the release's requirements before keeping those pins.
        using var previousBase = await EffectiveComposeAsync(current, token, includeImageLock: false);
        using var nextBase = await EffectiveComposeAsync(candidate, token, includeImageLock: false);
        var original = previousBase.RootElement.GetProperty("services");
        var updated = nextBase.RootElement.GetProperty("services");
        if (!new[] { "db", "redis" }.All(name => original.TryGetProperty(name, out var oldService) &&
            updated.TryGetProperty(name, out var newService) && HasSameProperty(oldService, newService, "image")))
            throw new LauncherException("The new release requires a different database or cache image. The installed release remains available.");
    }

    private static bool HasPinnedImages(JsonElement services) =>
        services.EnumerateObject().All(service =>
            !service.Value.TryGetProperty("build", out _) &&
            service.Value.TryGetProperty("image", out var image) &&
            Regex.IsMatch(image.GetString() ?? "", @"@sha256:[0-9a-f]{64}\z"));

    private async Task<JsonDocument> EffectiveComposeAsync(ComposeProject project, CancellationToken token,
        bool includeImageLock = true) =>
        JsonDocument.Parse(await RequireAsync(ComposeCommand(project.Settings, project.Name, project.Override, includeImageLock,
                "config", "--format", "json"), "Could not validate the release configuration.", token));

    private static bool HasSameProperty(JsonElement original, JsonElement candidate, string name) =>
        original.TryGetProperty(name, out var before) && candidate.TryGetProperty(name, out var after) &&
        JsonElement.DeepEquals(before, after);

    private static IEnumerable<JsonElement> NamedMounts(JsonElement service) =>
        service.TryGetProperty("volumes", out var mounts)
            ? mounts.EnumerateArray().Where(mount => mount.GetProperty("type").GetString() == "volume")
            : [];

    private async Task StopForUpdateAsync(ComposeProject project, CancellationToken token)
    {
        await RequireAsync(Compose(project.Settings, project.Name, null, "stop", "--timeout",
            project.Settings.ShutdownSeconds.ToString(CultureInfo.InvariantCulture)),
            "Could not stop Securo safely for the update.", token);
        if ((await ProjectIdsAsync(project, all: false, token)).Length > 0)
            throw new LauncherException("Some Securo containers are still running. The upgrade was paused.");
    }

    private async Task<string> BackUpDatabaseAsync(ComposeProject project, string folder, CancellationToken token)
    {
        await RequireAsync(Compose(project.Settings, project.Name, project.Override, "up", "--detach",
            "--wait", "--no-deps", "--no-recreate", "--no-build", "--pull", "never", "db"),
            "Could not start the existing database to make a backup.", token);
        var containers = Lines(await RequireAsync(Compose(project.Settings, project.Name, null,
            "ps", "--quiet", "db"), "Could not identify the running Securo database.", token));
        if (containers.Length != 1 || !Regex.IsMatch(containers[0], @"\A[0-9a-f]{64}\z"))
            throw new LauncherException("The launcher expected one running PostgreSQL container. The update was paused.");
        var database = containers[0];
        await CheckOwnershipAsync(project, containers, token);

        Directory.CreateDirectory(folder);
        var name = $"securo-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.dump";
        var archive = "/tmp/" + name;
        var destination = Path.Combine(folder, name);
        var temporary = destination + ".tmp";
        try
        {
            await ExecDatabaseAsync(database, ["pg_dump", "--no-password", "--username=postgres", "--dbname=securo",
                "--format=custom", "--file=" + archive], "PostgreSQL could not create the upgrade backup.", token);
            await ExecDatabaseAsync(database, ["pg_restore", "--file=/dev/null", archive],
                "PostgreSQL could not read the upgrade backup.", token);
            var checksum = (await ExecDatabaseAsync(database, ["sha256sum", archive],
                "Could not verify the upgrade backup checksum.", token)).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!ReleaseRegistry.IsDigest("sha256:" + checksum))
                throw new LauncherException("PostgreSQL returned an invalid upgrade backup checksum.");
            await RequireAsync(Engine("cp", database + ":" + archive, temporary),
                "Could not save the upgrade backup on Windows.", token);
            await using (var stream = File.OpenRead(temporary))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                if (!hash.Equals(checksum, StringComparison.OrdinalIgnoreCase))
                    throw new LauncherException("The copied upgrade backup failed verification.");
            }
            File.Move(temporary, destination);
            return destination;
        }
        finally
        {
            File.Delete(temporary);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try { await RunAsync(Engine("exec", database, "rm", "-f", archive), cleanup.Token); }
            catch (Exception error) when (error is LauncherException or OperationCanceledException) { }
        }
    }

    private Task<string> ExecDatabaseAsync(string database, string[] args, string message, CancellationToken token) =>
        RequireAsync(Engine(["exec", database, .. args]), message, token);

    private async Task<string> TryStopFailedUpdateAsync(ComposeProject candidate)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(candidate.Settings.ShutdownSeconds * 4 + 15));
        try
        {
            await CheckOwnershipAsync(candidate, await ProjectIdsAsync(candidate, all: false, cleanup.Token), cleanup.Token);
            await StopForUpdateAsync(candidate, cleanup.Token);
            return "Securo was stopped.";
        }
        catch (Exception error) when (error is LauncherException or OperationCanceledException or JsonException)
        {
            return "Check Docker Desktop to confirm Securo has stopped.";
        }
    }
}
