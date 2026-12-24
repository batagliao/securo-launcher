using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed record VerifiedDatabaseRestore(string BackupPath, string Volume, string ReleaseTag);

public sealed partial class ManagedDeployment
{
    private string RecoveryFile => Path.Combine(Root, "verified-restore.json");
    private string AttemptFile => Path.Combine(Root, "restore-attempt.json");

    internal static bool IsRecoveryVolume(string volume) =>
        Regex.IsMatch(volume, @"\Asecuro-launcher-recovery-[0-9a-f]{32}\z");

    internal async Task<RecoveryCandidate?> ReadRecoveryAsync(CancellationToken token)
    {
        if (!File.Exists(RecoveryFile))
            return null;
        var candidate = JsonSerializer.Deserialize<RecoveryCandidate>(
            await File.ReadAllBytesAsync(RecoveryFile, token)) ?? throw new JsonException();
        if (candidate.Restore is null || candidate.ExpectedState is null || candidate.Release is null ||
            !IsRecoveryVolume(candidate.Restore.Volume) ||
            ReleaseRegistry.ParseVersion(candidate.Release.Tag) is null)
            throw new LauncherException("The verified restore metadata is invalid.");

        return candidate.ExpectedState == await ReadStateAsync(token) &&
            candidate.EnvironmentHash == await EnvironmentHashAsync(token) ? candidate : null;
    }

    internal Task SaveRecoveryAsync(RecoveryCandidate candidate, CancellationToken token) =>
        WriteAsync(RecoveryFile, JsonSerializer.SerializeToUtf8Bytes(candidate), replace: true, token);

    internal async Task<string?> ReadAttemptAsync(CancellationToken token)
    {
        if (!File.Exists(AttemptFile))
            return null;
        var volume = JsonSerializer.Deserialize<string>(await File.ReadAllBytesAsync(AttemptFile, token));
        return volume is not null && IsRecoveryVolume(volume) ? volume :
            throw new LauncherException("The interrupted restore metadata is invalid.");
    }

    internal Task SaveAttemptAsync(string volume, CancellationToken token) =>
        WriteAsync(AttemptFile, JsonSerializer.SerializeToUtf8Bytes(volume), replace: true, token);

    internal void ClearAttempt() => File.Delete(AttemptFile);

    internal async Task<string> EnvironmentHashAsync(CancellationToken token) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(Root, ".env"), token)));

    internal (DeploymentRelease Release, bool Legacy) RecoveryTarget(DeploymentState current)
    {
        if (current.PendingBackup is not null)
        {
            if (current.RecoveryRelease is { } previous)
                return (previous, current.RecoveryLegacy);
            if (File.Exists(Path.Combine(Root, ComposeFile)))
                return (Legacy, true);
        }
        return (current.Release, current.Legacy);
    }

    internal sealed record RecoveryCandidate(VerifiedDatabaseRestore Restore, DeploymentState ExpectedState,
        DeploymentRelease Release, bool Legacy, string EnvironmentHash);
}
