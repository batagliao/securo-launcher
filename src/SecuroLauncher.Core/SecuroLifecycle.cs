using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed record ServiceStatus(string Service, string Status)
{
    public string Cpu { get; init; } = "—";
    public string Memory { get; init; } = "—";
}
public sealed record ProjectStatus(string Name, Uri? Url, IReadOnlyList<ServiceStatus> Services,
    bool Active, bool Ready, bool EngineAvailable = true, string? Notice = null);
public sealed record StopResult(ProjectStatus Project, string Message);

public sealed partial class SecuroLifecycle(IDockerCli docker, HttpClient http,
    Func<CancellationToken, Task<bool>> desktopCanStop, Func<bool> desktopProcessRunning,
    ManagedDeployment? managedDeployment = null)
{
    private const string DesktopContext = "desktop-linux";
    private const string DesktopEndpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
    private const string PortCheck = "[{{json .HostConfig.NetworkMode}},{{json .HostConfig.PortBindings}}]";
    private const string OwnershipCheck = "[{{json (index .Config.Labels \"com.docker.compose.project.working_dir\")}},{{json (index .Config.Labels \"com.docker.compose.project.config_files\")}}]";
    private bool startedDesktop;

    public async Task<ProjectStatus> ValidateAsync(LauncherSettings settings, CancellationToken token)
    {
        await CheckPrerequisitesAsync(token);
        var project = await ReadProjectAsync(await ResolveAsync(settings, allowDownload: true, token), forStartup: true, token);
        return new ProjectStatus(project.Name, project.Url, project.Services.Select(name =>
            new ServiceStatus(name, "Configured")).ToArray(), false, false);
    }

    public async Task<ProjectStatus> StartAsync(LauncherSettings settings, IProgress<string> progress, CancellationToken token)
    {
        settings = settings.Validate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.StartupSeconds));
        var ct = deadline.Token;
        try
        {
            progress.Report("Checking Docker Desktop and the Securo configuration…");
            await CheckPrerequisitesAsync(ct);
            if (settings.IsManaged)
                progress.Report("Preparing the managed Securo configuration…");
            settings = await ResolveAsync(settings, allowDownload: true, ct);
            var project = await ReadProjectAsync(settings, forStartup: true, ct);
            await EnsureEngineAsync(progress, ct);
            var ids = await ProjectIdsAsync(project, all: true, ct);
            await CheckOwnershipAsync(project, ids, ct);
            await RequireLoopbackAsync(ids, ct);

            progress.Report(settings.UsesManagedCompose
                ? "Starting Securo and downloading missing registry images…"
                : "Starting Securo and waiting for container health…");
            await RequireAsync(Compose(settings, project.Name, project.Override, "up", "--detach", "--wait",
                "--no-recreate", "--no-build", "--pull", settings.UsesManagedCompose ? "missing" : "never"),
                "Compose could not start Securo. Check Docker Desktop for registry download errors, occupied ports, or failed services.", ct);

            return await WaitForReadyAsync(project, progress, ct);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException("Securo startup timed out. Inspect service health in Docker Desktop, then stop or retry.");
        }
    }

    public async Task<ProjectStatus> InspectAsync(LauncherSettings settings, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var backup = settings.IsManaged && managedDeployment is not null
                ? (await managedDeployment.ReadStateAsync(deadline.Token))?.PendingBackup : null;
            var notice = backup is null ? null : $"A Securo update did not finish. Startup is paused. Database backup: {backup}";
            settings = await ResolveAsync(settings, allowDownload: false, deadline.Token);
            var project = await ReadProjectAsync(settings, forStartup: false, deadline.Token);
            if (!await EngineReadyAsync(deadline.Token))
                return new ProjectStatus(project.Name, null, project.Services.Select(name =>
                    new ServiceStatus(name, "Engine unavailable")).ToArray(), false, false, EngineAvailable: false, Notice: notice);

            var ownedIds = await ProjectIdsAsync(project, all: true, deadline.Token);
            await CheckOwnershipAsync(project, ownedIds, deadline.Token);
            try
            {
                project = await ReadProjectAsync(settings, forStartup: true, deadline.Token);
                await RequireLoopbackAsync(await ProjectIdsAsync(project, all: false, deadline.Token), deadline.Token);
            }
            catch (LauncherException)
            {
                project = project with { Url = null };
            }
            var status = await ReadStatusAsync(project, deadline.Token, ownedIds);
            token.ThrowIfCancellationRequested();
            return notice is null ? status : status with { Ready = false, Notice = notice };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException("Docker did not respond while checking Securo.");
        }
    }

    public async Task<StopResult> StopAsync(LauncherSettings settings, IProgress<string> progress, CancellationToken token)
    {
        settings = settings.Validate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Compose applies the grace period per dependency level.
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.ShutdownSeconds * 4 + 30));
        var ct = deadline.Token;
        try
        {
            settings = await ResolveAsync(settings, allowDownload: false, ct);
            var project = await ReadProjectAsync(settings, forStartup: false, ct);
            if (!await EngineReadyAsync(ct))
                throw new LauncherException("The Docker engine is unavailable. Open Docker Desktop and retry so the launcher can verify shutdown.");

            var ids = await ProjectIdsAsync(project, all: false, ct);
            await CheckOwnershipAsync(project, ids, ct);
            if (ids.Length > 0)
            {
                progress.Report("Stopping Securo services and allowing active work to finish…");
                await RequireAsync(Compose(settings, project.Name, null, "stop", "--timeout",
                    settings.ShutdownSeconds.ToString(CultureInfo.InvariantCulture)),
                    "Compose could not stop Securo. Check the service states in Docker Desktop and retry.", ct);
            }

            progress.Report("Verifying that Securo containers stopped…");
            if ((await ProjectIdsAsync(project, all: false, ct)).Length > 0)
                throw new LauncherException("Some project containers are still active. Check for paused or renamed services in Docker Desktop.");

            var status = await ReadStatusAsync(project, ct);
            var message = "Securo stopped.";
            if (settings.StopDesktop && startedDesktop)
            {
                try
                {
                    var swarm = await RunAsync(Engine("info", "--format", "{{.Swarm.LocalNodeState}}"), ct);
                    var live = await RunAsync(Engine("ps", "--quiet", "--no-trunc"), ct);
                    if (swarm.ExitCode == 0 && swarm.Output.Trim() == "inactive" &&
                        live.ExitCode == 0 && string.IsNullOrWhiteSpace(live.Output) &&
                        await desktopCanStop(ct))
                    {
                        // Recheck after inspecting the host and immediately before asking Desktop to exit.
                        live = await RunAsync(Engine("ps", "--quiet", "--no-trunc"), ct);
                        if (live.ExitCode == 0 && string.IsNullOrWhiteSpace(live.Output))
                        {
                            await RequireAsync(new DockerCommand(["desktop", "stop", "--timeout", "25"]),
                                "Docker Desktop could not confirm shutdown.", ct);
                            startedDesktop = false;
                            return new StopResult(status, "Securo and Docker Desktop stopped.");
                        }
                    }
                    message += " Docker Desktop stayed open because an idle host could not be confirmed.";
                }
                catch (LauncherException error)
                {
                    message += " " + error.Message;
                }
            }
            return new StopResult(status, message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException("Shutdown could not be verified before the timeout. Check Docker Desktop and retry.");
        }
    }

    private async Task CheckPrerequisitesAsync(CancellationToken token)
    {
        await RequireAsync(new DockerCommand(["desktop", "version"]),
            "Install or update Docker Desktop for Windows with Desktop CLI support.", token);
        await RequireAsync(new DockerCommand(["compose", "version"]),
            "Install or update Docker Desktop to enable Docker Compose v2.", token);
    }

    private Task<LauncherSettings> ResolveAsync(LauncherSettings settings, bool allowDownload, CancellationToken token)
    {
        settings = settings.Validate();
        if (!settings.IsManaged)
            return Task.FromResult(settings);
        if (managedDeployment is null)
            throw new LauncherException("The managed deployment folder is unavailable.");
        return managedDeployment.PrepareAsync(settings, allowDownload, token);
    }

    private async Task EnsureEngineAsync(IProgress<string> progress, CancellationToken token)
    {
        if (await EngineReadyAsync(token))
            return;

        var result = await RunAsync(new DockerCommand(["desktop", "status", "--format", "json"]), token);
        if (!desktopProcessRunning() && (result.ExitCode != 0 || DesktopStopped(result.Output)))
        {
            progress.Report("Starting Docker Desktop…");
            await RequireAsync(new DockerCommand(["desktop", "start", "--detach"]),
                "Docker Desktop did not start. Open it and check for setup or WSL prompts.", token);
            startedDesktop = true;
        }

        progress.Report("Waiting for the local Linux engine…");
        while (!await EngineReadyAsync(token))
            await Task.Delay(TimeSpan.FromSeconds(2), token);
    }

    private static bool DesktopStopped(string output)
    {
        using var status = JsonDocument.Parse(output);
        return status.RootElement.EnumerateObject().Any(value =>
            value.Name.Equals("status", StringComparison.OrdinalIgnoreCase) &&
            value.Value.ValueKind == JsonValueKind.String &&
            string.Equals(value.Value.GetString(), "stopped", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> EngineReadyAsync(CancellationToken token)
    {
        var context = await RunAsync(new DockerCommand(["context", "inspect", DesktopContext,
            "--format", "{{.Endpoints.docker.Host}}"]), token);
        if (context.ExitCode != 0)
            return false;
        if (!context.Output.Trim().Equals(DesktopEndpoint, StringComparison.OrdinalIgnoreCase))
            throw new LauncherException("Restore Docker Desktop's local desktop-linux context. The launcher requires its Windows named pipe.");
        var engine = await RunAsync(Engine("info", "--format", "{{.OSType}}"), token);
        return engine.ExitCode == 0 && engine.Output.Trim() == "linux";
    }

    private async Task<ComposeProject> ReadProjectAsync(LauncherSettings settings, bool forStartup, CancellationToken token)
    {
        settings = settings.Validate();
        var name = settings.ProjectName.Length == 0 ? null : settings.ProjectName;
        var json = await RequireAsync(Compose(settings, name, null, "config", "--format", "json"),
            "Compose could not read the production configuration. Check the filename, YAML, and Securo .env file.", token);
        if (forStartup && settings.UsesManagedCompose)
        {
            using var model = JsonDocument.Parse(json);
            if (!model.RootElement.TryGetProperty("services", out var services) || !HasPinnedImages(services))
                throw new LauncherException("The managed release uses an unlocked container image or requires building an image.");
        }
        var project = ComposeProject.Read(settings, json, forStartup);
        if (project.Override is not null)
            await RequireAsync(Compose(settings, project.Name, project.Override, "config", "--quiet"),
                "Compose could not apply localhost port bindings. Update Docker Compose to version 2.24.4 or later.", token);
        return project;
    }

    private async Task<string[]> ProjectIdsAsync(ComposeProject project, bool all, CancellationToken token)
    {
        var arguments = new List<string> { "ps", "--quiet", "--no-trunc", "--filter", $"label=com.docker.compose.project={project.Name}" };
        if (all)
            arguments.Add("--all");
        var result = await RequireAsync(Engine([.. arguments]), "Docker could not enumerate the selected project.", token);
        var ids = Lines(result);
        if (ids.Any(id => !Regex.IsMatch(id, @"\A[0-9a-f]{64}\z")))
            throw new LauncherException("Docker returned an unexpected container identifier.");
        return ids;
    }

    private async Task CheckOwnershipAsync(ComposeProject project, string[] ids, CancellationToken token)
    {
        if (ids.Length == 0)
            return;
        var output = await RequireAsync(Engine(["inspect", "--type", "container", "--format", OwnershipCheck, .. ids]),
            "Docker could not verify project ownership. Retry after other Docker commands finish.", token);
        var expected = project.Settings.ComposePath;
        var managedPath = Regex.Escape(Path.Combine(project.Settings.InstallationDirectory, "releases") +
            Path.DirectorySeparatorChar);
        var managedFile = @"\A" + managedPath + @"v\d+\.\d+\.\d+" +
            Regex.Escape(Path.DirectorySeparatorChar + project.Settings.ComposeFile) + "(?:,|$)";
        var entries = Lines(output);
        if (entries.Length != ids.Length)
            throw new LauncherException("Docker returned incomplete project ownership information.");
        foreach (var entry in entries)
        {
            using var labels = JsonDocument.Parse(entry);
            var directory = labels.RootElement[0].GetString();
            var files = labels.RootElement[1].GetString();
            var allowed = files is not null && (MatchesFile(files, expected) ||
                (project.Settings.UsesManagedCompose &&
                    (MatchesFile(files, Path.Combine(project.Settings.InstallationDirectory, project.Settings.ComposeFile)) ||
                        Regex.IsMatch(files, managedFile, RegexOptions.IgnoreCase))));
            if (!string.Equals(directory, project.Settings.InstallationDirectory, StringComparison.OrdinalIgnoreCase) || !allowed)
                throw new LauncherException("The project name matches containers from a different Compose installation. Verify the folder, Compose filename, and project name.");
        }
    }

    private static bool MatchesFile(string files, string expected) =>
        files.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
        files.StartsWith(expected + ",", StringComparison.OrdinalIgnoreCase);

    private async Task<ProjectStatus> WaitForReadyAsync(ComposeProject project, IProgress<string> progress,
        CancellationToken token)
    {
        progress.Report("Checking the Securo frontend and API…");
        while (true)
        {
            var status = await ReadStatusAsync(project, token);
            if (status.Ready)
                return status;
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    private async Task RequireLoopbackAsync(string[] ids, CancellationToken token)
    {
        if (ids.Length == 0)
            return;
        var result = await RequireAsync(Engine(["inspect", "--type", "container", "--format", PortCheck, .. ids]),
            "Docker could not verify existing container port bindings.", token);
        var entries = Lines(result);
        if (entries.Length != ids.Length)
            throw new LauncherException("Docker returned incomplete port binding information.");
        foreach (var entry in entries)
        {
            using var inspected = JsonDocument.Parse(entry);
            if (inspected.RootElement[0].GetString() == "host")
                throw new LauncherException("An existing Securo container uses host networking. Stop it and review the local Compose configuration.");
            var bindings = inspected.RootElement[1];
            if (bindings.ValueKind == JsonValueKind.Null)
                continue;
            foreach (var port in bindings.EnumerateObject())
            {
                if (port.Value.ValueKind == JsonValueKind.Null)
                    continue;
                if (port.Value.EnumerateArray().Any(binding =>
                    binding.GetProperty("HostIp").GetString() is not ("127.0.0.1" or "::1")))
                    throw new LauncherException("Existing containers publish ports beyond localhost. Stop Securo and follow the loopback adoption steps in the troubleshooting guide.");
            }
        }
    }

    private async Task<ProjectStatus> ReadStatusAsync(ComposeProject project, CancellationToken token,
        string[]? ownedIds = null)
    {
        var result = await RequireAsync(Compose(project.Settings, project.Name, null, "ps", "--all", "--format", "json"),
            "Docker could not read Securo service status.", token);
        var containers = ParseContainers(result);
        var active = containers.Any(container => container.State is "running" or "paused" or "restarting");
        var frontendHosts = containers.Where(container => container.Service == "frontend")
            .SelectMany(container => container.Publishers ?? [])
            .Where(port => port.PublishedPort == project.Url?.Port && port.Protocol == "tcp")
            .Select(port => port.URL).ToArray();
        var probeHost = frontendHosts.Contains("127.0.0.1") ? "127.0.0.1" :
            project.Url?.Host == "localhost" && frontendHosts.Contains("::1") ? "::1" : null;
        var ready = probeHost is not null && project.Services.All(name =>
        {
            var instances = containers.Where(container => container.Service == name).ToArray();
            return instances.Length > 0 && instances.All(container => name == "migrate"
                ? container.State == "exited" && container.ExitCode == 0
                : container.State == "running" && container.Health is "" or "healthy" or null);
        }) && await RespondsAsync(project.Url!, probeHost, token);
        var metrics = await ReadMetricsAsync(containers, ownedIds ?? [], token);
        var services = project.Services.Union(containers.Select(container => container.Service)).Select(name =>
        {
            var instances = containers.Where(container => container.Service == name).ToArray();
            var status = new ServiceStatus(name, Describe(instances));
            var samples = instances.Select(container => metrics.GetValueOrDefault(container.ID ?? ""))
                .OfType<ContainerMetrics>().ToArray();
            return samples.Length == 0 ? status : status with
            {
                Cpu = string.Join(Environment.NewLine, samples.Select(sample => sample.CPUPerc)),
                Memory = string.Join(Environment.NewLine, samples.Select(sample => sample.MemUsage))
            };
        }).ToArray();
        return new ProjectStatus(project.Name, project.Url, services, active, ready);
    }

    private async Task<Dictionary<string, ContainerMetrics>> ReadMetricsAsync(Container[] containers,
        string[] ownedIds, CancellationToken token)
    {
        var ids = ownedIds.Intersect(containers.Where(container => container.State == "running")
            .Select(container => container.ID).OfType<string>()).ToArray();
        if (ids.Length == 0)
            return [];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var result = await RunAsync(Engine(["stats", "--no-stream", "--no-trunc", "--format", "json", .. ids]),
                deadline.Token);
            var metrics = new Dictionary<string, ContainerMetrics>(StringComparer.Ordinal);
            if (result.ExitCode == 0)
            {
                foreach (var line in Lines(result.Output))
                {
                    var sample = JsonSerializer.Deserialize<ContainerMetrics>(line);
                    if (sample?.ID is { } id && ids.Contains(id) && sample.CPUPerc is not null && sample.MemUsage is not null)
                        metrics[id] = sample;
                }
            }
            return metrics;
        }
        catch (Exception error) when (error is JsonException or LauncherException or IOException or OperationCanceledException)
        {
            // Metrics are optional and must not hide health or prevent shutdown.
            return [];
        }
    }

    private async Task<bool> RespondsAsync(Uri url, string probeHost, CancellationToken token)
    {
        try
        {
            // Probe the address Docker actually bound. Windows can resolve localhost to IPv6 first.
            var address = new UriBuilder(url) { Host = probeHost }.Uri;
            using var root = new HttpRequestMessage(HttpMethod.Get, address);
            root.Headers.Host = url.Authority;
            using var frontend = await http.SendAsync(root, HttpCompletionOption.ResponseHeadersRead, token);
            if (!frontend.IsSuccessStatusCode)
                return false;
            using var health = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "/api/health"));
            health.Headers.Host = url.Authority;
            using var api = await http.SendAsync(health, HttpCompletionOption.ResponseHeadersRead, token);
            return api.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private static Container[] ParseContainers(string result)
    {
        if (result.TrimStart().StartsWith('['))
            return JsonSerializer.Deserialize<Container[]>(result) ?? [];
        return Lines(result).Select(line => JsonSerializer.Deserialize<Container>(line) ?? throw new JsonException()).ToArray();
    }

    private static string Describe(IEnumerable<Container> containers)
    {
        var statuses = containers.Select(container => container.State switch
        {
            "exited" when container.Service == "migrate" && container.ExitCode == 0 => "Completed",
            "exited" when container.ExitCode != 0 => $"Exited ({container.ExitCode})",
            "running" when !string.IsNullOrEmpty(container.Health) => container.Health,
            _ => container.State
        }).ToArray();
        return statuses.Length == 0 ? "Not created" : string.Join(", ", statuses);
    }

    private static DockerCommand Compose(LauncherSettings settings, string? name, string? yaml, params string[] args) =>
        ComposeCommand(settings, name, yaml, includeImageLock: true, args);

    private static DockerCommand ComposeCommand(LauncherSettings settings, string? name, string? yaml,
        bool includeImageLock, params string[] args)
    {
        var directory = settings.InstallationDirectory;
        var arguments = new List<string> { "--context", DesktopContext, "compose", "--ansi", "never",
            "--project-directory", directory, "-f", settings.ComposePath };
        Dictionary<string, string?>? environment = null;
        if (settings.UsesManagedCompose)
        {
            if (includeImageLock)
                arguments.AddRange(["-f", Path.Combine(settings.ManagedComposeDirectory!, ManagedDeployment.LockFile)]);
            var origin = new Uri(settings.ApplicationUrl.Length == 0 ? "http://localhost:3000" : settings.ApplicationUrl);
            environment = new Dictionary<string, string?>
            {
                ["FRONTEND_PORT"] = origin.Port.ToString(CultureInfo.InvariantCulture),
                ["FRONTEND_URL"] = origin.GetLeftPart(UriPartial.Authority),
                ["POSTGRES_PASSWORD"] = null,
                ["SECRET_KEY"] = null,
                ["DB_IMAGE"] = null,
                ["TRAEFIK_ENABLE"] = "false"
            };
        }
        var envFile = Path.Combine(directory, ".env");
        if (File.Exists(envFile))
            arguments.AddRange(["--env-file", envFile]);
        if (name is not null)
            arguments.AddRange(["--project-name", name]);
        if (settings.ManagedDatabaseVolume is { } volume)
            yaml = (yaml ?? "") + $"\nvolumes:\n  pgdata: !override\n    external: true\n    name: {volume}\n";
        if (yaml is not null)
            arguments.AddRange(["-f", "-"]);
        arguments.AddRange(args);
        return new DockerCommand(arguments, directory, yaml, environment);
    }

    private static DockerCommand Engine(params string[] args) => new(["--context", DesktopContext, .. args]);

    private Task<DockerResult> RunAsync(DockerCommand command, CancellationToken token) => docker.RunAsync(command, token);

    private async Task<string> RequireAsync(DockerCommand command, string message, CancellationToken token)
    {
        var result = await RunAsync(command, token);
        if (result.ExitCode != 0)
            throw new LauncherException($"{message} (Docker exit code {result.ExitCode})");
        return result.Output;
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private sealed record Container(string Service, string State, string? Health, int ExitCode, Publisher[]? Publishers, string? ID);
    private sealed record ContainerMetrics(string? ID, string? CPUPerc, string? MemUsage);
    private sealed record Publisher(string URL, int PublishedPort, string Protocol);
}
