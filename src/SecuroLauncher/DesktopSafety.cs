using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SecuroLauncher;

internal static class DesktopSafety
{
    public static bool HasRunningProcess()
    {
        var processes = Process.GetProcessesByName("com.docker.backend");
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    public static async Task<bool> IsIdleAsync(CancellationToken token)
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Docker", "settings-store.json");
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(file, token));
            var values = settings.RootElement.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.ValueKind,
                    StringComparer.OrdinalIgnoreCase);
            if (!values.TryGetValue("wslEngineEnabled", out var wsl) || wsl != JsonValueKind.True ||
                !values.TryGetValue("kubernetesEnabled", out var kubernetes) || kubernetes != JsonValueKind.False ||
                values.GetValueOrDefault("useWindowsContainers") == JsonValueKind.True ||
                values.GetValueOrDefault("enableDockerModelRunner") == JsonValueKind.True)
                return false;

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("--list");
            start.ArgumentList.Add("--running");
            start.ArgumentList.Add("--quiet");
            using var process = Process.Start(start);
            if (process is null)
                return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var error = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                await error;
                var names = (await output).Replace("\0", "").TrimStart('\uFEFF')
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return process.ExitCode == 0 && names.All(name => name is "docker-desktop" or "docker-desktop-data");
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                return false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or Win32Exception or ArgumentException)
        {
            return false;
        }
    }
}
