using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace SecuroLauncher.Core;

public record DockerCommand(IReadOnlyList<string> Arguments, string? Directory = null, string? Input = null,
    IReadOnlyDictionary<string, string?>? Environment = null);
public record DockerResult(int ExitCode, string Output);
public interface IDockerCli
{
    Task<DockerResult> RunAsync(DockerCommand command, CancellationToken cancellationToken);
}

public sealed class DockerCli(string executable) : IDockerCli
{
    public async Task<DockerResult> RunAsync(DockerCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = command.Input is not null,
            WorkingDirectory = command.Directory ?? Environment.SystemDirectory,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in command.Arguments)
            start.ArgumentList.Add(argument);
        if (Path.IsPathFullyQualified(executable))
        {
            start.Environment.TryGetValue("PATH", out var path);
            start.Environment["PATH"] = Path.GetDirectoryName(executable) + Path.PathSeparator + path;
        }

        // The selected installation supplies Compose settings through its own .env.
        foreach (var key in start.Environment.Keys.Where(key =>
            key.StartsWith("COMPOSE_", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("DOCKER_HOST", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("DOCKER_CONTEXT", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["COMPOSE_REMOVE_ORPHANS"] = "false";
        if (command.Environment is not null)
        {
            foreach (var (key, value) in command.Environment)
            {
                if (value is null)
                    start.Environment.Remove(key);
                else
                    start.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new LauncherException("Docker CLI could not be started. Install or repair Docker Desktop and reopen the launcher.");
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            if (command.Input is not null)
            {
                try { await process.StandardInput.WriteAsync(command.Input.AsMemory(), cancellationToken); }
                catch (IOException) { } // Docker may exit before consuming input.
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(cancellationToken);
            await error; // CLI diagnostics can contain secrets.
            return new DockerResult(process.ExitCode, await output);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(cleanup.Token); }
            catch (OperationCanceledException) { }
            throw;
        }
    }
}
