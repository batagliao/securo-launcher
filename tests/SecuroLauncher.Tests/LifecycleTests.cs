using System.Net;
using System.Text.Json;
using SecuroLauncher.Core;

namespace SecuroLauncher.Tests;

public sealed class LifecycleTests : IDisposable
{
    private const string ContainerId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Configuration = """
        {"name":"securo","services":{"db":{},"migrate":{},"backend":{},"frontend":{
        "ports":[{"target":8080,"published":"3030","protocol":"tcp"}]}}}
        """;
    private static readonly string ManagedConfiguration = Configuration
        .Replace("\"db\":{}", $"\"db\":{{\"image\":\"db@sha256:{ContainerId}\"}}", StringComparison.Ordinal)
        .Replace("\"migrate\":{}", $"\"migrate\":{{\"image\":\"backend@sha256:{ContainerId}\"}}", StringComparison.Ordinal)
        .Replace("\"backend\":{}", $"\"backend\":{{\"image\":\"backend@sha256:{ContainerId}\"}}", StringComparison.Ordinal)
        .Replace("\"ports\":", $"\"image\":\"frontend@sha256:{ContainerId}\",\"ports\":", StringComparison.Ordinal)
        .Insert(1, "\"volumes\":{\"pgdata\":{\"name\":\"securo_pgdata\"}},");
    private const string ReadyServices = """
        {"Service":"db","State":"running","Health":"healthy"}
        {"Service":"migrate","State":"exited","ExitCode":0}
        {"Service":"backend","State":"running","Health":"healthy"}
        {"Service":"frontend","State":"running","Publishers":[{"URL":"127.0.0.1","PublishedPort":3030,"Protocol":"tcp"}]}
        """;

    private readonly string directory = Directory.CreateTempSubdirectory("Securo Launcher ").FullName;
    private readonly FakeDocker docker = new();
    private readonly RecordingHttp http = new();
    private readonly List<string> progress = [];
    private bool desktopSafe = true;
    private readonly LauncherSettings settings;
    private readonly SecuroLifecycle lifecycle;
    private readonly HttpClient client;

    public LifecycleTests()
    {
        settings = new LauncherSettings { InstallationDirectory = directory };
        File.WriteAllText(Path.Combine(directory, settings.ComposeFile), "");
        File.WriteAllText(Path.Combine(directory, ".env"), "");
        client = new HttpClient(http);
        lifecycle = new SecuroLifecycle(docker, client, _ => Task.FromResult(desktopSafe), () => false);
    }

    [Fact]
    public async Task StartsExistingEngineWithLoopbackBindingsAndChecksBothEndpoints()
    {
        StartupCommands();
        docker.Enqueue("ps");
        docker.Enqueue("up");
        docker.Enqueue("ps", ReadyServices);

        var status = await StartAsync();

        Assert.True(status.Ready);
        Assert.Equal("http://localhost:3030/", status.Url!.AbsoluteUri);
        Assert.Contains(status.Services, item => item == new ServiceStatus("migrate", "Completed"));
        Assert.Equal(["/", "/api/health"], http.Paths);
        Assert.All(http.Hosts, host => Assert.Equal("127.0.0.1", host));
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("desktop") && command.Arguments.Contains("start"));
        var up = Assert.Single(docker.Calls, command => command.Arguments.Contains("up"));
        Assert.Contains("127.0.0.1:3030:8080/tcp", up.Input);
        Assert.Contains("ports: !override", up.Input);
        Assert.Contains("--no-recreate", up.Arguments);
        Assert.Contains("--no-build", up.Arguments);
        Assert.Contains("never", up.Arguments);
        Assert.Contains(Path.Combine(directory, ".env"), up.Arguments);
        Assert.Equal(directory, up.Directory);
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task RejectsWideExistingBindingsBeforeStartup()
    {
        StartupCommands();
        docker.Enqueue("ps", ContainerId);
        docker.Enqueue("inspect", Ownership(directory));
        docker.Enqueue("inspect", """["securo_default",{"8080/tcp":[{"HostIp":"0.0.0.0","HostPort":"3030"}]}]""");

        var error = await Assert.ThrowsAsync<LauncherException>(StartAsync);
        Assert.Contains("beyond localhost", error.Message);
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("up"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task InspectionSamplesOnlyOwnedRunningContainersAndKeepsStatusWhenStatsFail(int statsExitCode)
    {
        var migrationId = new string('b', 64);
        var unverifiedId = new string('c', 64);
        StopCommands();
        docker.Enqueue("ps", $"{ContainerId}\n{migrationId}");
        docker.Enqueue("inspect", $"{Ownership(directory)}\n{Ownership(directory)}");
        docker.Enqueue("config", Configuration);
        docker.Enqueue("config");
        docker.Enqueue("ps", ContainerId);
        docker.Enqueue("inspect", """["securo_default",{}]""");
        docker.Enqueue("ps", $$"""
            {"ID":"{{ContainerId}}","Service":"db","State":"running","Health":"healthy"}
            {"ID":"{{migrationId}}","Service":"migrate","State":"exited","ExitCode":0}
            {"ID":"{{unverifiedId}}","Service":"backend","State":"running"}
            """);
        docker.Enqueue("stats", $$"""{"ID":"{{ContainerId}}","CPUPerc":"1.25%","MemUsage":"32MiB / 2GiB"}""", statsExitCode);

        var status = await lifecycle.InspectAsync(settings, CancellationToken.None);

        Assert.True(status.Active);
        var database = Assert.Single(status.Services, service => service.Service == "db");
        Assert.Equal("healthy", database.Status);
        Assert.Equal(statsExitCode == 0 ? "1.25%" : "—", database.Cpu);
        Assert.Equal(statsExitCode == 0 ? "32MiB / 2GiB" : "—", database.Memory);
        Assert.All(status.Services.Where(service => service.Service != "db"), service => Assert.Equal("—", service.Cpu));
        var command = Assert.Single(docker.Calls, call => call.Arguments.Contains("stats"));
        Assert.Equal(["--context", "desktop-linux", "stats", "--no-stream", "--no-trunc", "--format", "json", ContainerId],
            command.Arguments);
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task RejectsAnUnrelatedContainerWithTheSameProjectName()
    {
        StopCommands();
        docker.Enqueue("ps", ContainerId);
        docker.Enqueue("inspect", Ownership(Path.Combine(directory, "other")));

        var error = await Assert.ThrowsAsync<LauncherException>(() => StopAsync(settings));
        Assert.Contains("different Compose installation", error.Message);
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("stop"));
    }

    [Fact]
    public async Task ShutdownStopsOnlyTheSelectedProjectAndVerifiesIt()
    {
        StopCommands();
        docker.Enqueue("ps", ContainerId);
        docker.Enqueue("inspect", Ownership(directory));
        docker.Enqueue("stop");
        docker.Enqueue("ps");
        docker.Enqueue("ps", """{"Service":"db","State":"exited","ExitCode":0}""");

        var stopped = await StopAsync(settings with { StopDesktop = true, ShutdownSeconds = 120 });

        Assert.False(stopped.Project.Active);
        Assert.Equal("Securo stopped.", stopped.Message);
        var command = Assert.Single(docker.Calls, call => call.Arguments.Contains("stop"));
        Assert.Contains("compose", command.Arguments);
        Assert.Contains("--project-name", command.Arguments);
        Assert.Contains("securo", command.Arguments);
        Assert.Contains("120", command.Arguments);
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task ShutdownFailsIfAProjectContainerRemainsActive()
    {
        StopCommands();
        docker.Enqueue("ps", ContainerId);
        docker.Enqueue("inspect", Ownership(directory));
        docker.Enqueue("stop");
        docker.Enqueue("ps", ContainerId);

        var error = await Assert.ThrowsAsync<LauncherException>(() => StopAsync(settings));
        Assert.Contains("still active", error.Message);
    }

    [Fact]
    public async Task MissingDesktopReturnsActionableError()
    {
        docker.Enqueue("version", "sensitive CLI output", 1);

        var error = await Assert.ThrowsAsync<LauncherException>(StartAsync);

        Assert.Contains("Install or update Docker Desktop", error.Message);
        Assert.DoesNotContain("sensitive", error.Message);
        Assert.Single(docker.Calls);
    }

    [Fact]
    public async Task FailedComposeStartupKeepsRawOutputOutOfDiagnostics()
    {
        StartupCommands();
        docker.Enqueue("ps");
        docker.Enqueue("up", "sensitive CLI output", 1);

        var error = await Assert.ThrowsAsync<LauncherException>(StartAsync);

        Assert.Contains("occupied ports", error.Message);
        Assert.DoesNotContain("sensitive", error.Message);
        Assert.Empty(http.Paths);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task DesktopStopRequiresLauncherOwnershipAndIdleHost(bool unrelatedContainer, bool activeWsl, bool stops)
    {
        desktopSafe = !activeWsl;
        StartupCommands(engineRunning: false);
        docker.Enqueue("ps");
        docker.Enqueue("up");
        docker.Enqueue("ps", ReadyServices);
        await StartAsync();

        StopCommands();
        docker.Enqueue("ps");
        docker.Enqueue("ps");
        docker.Enqueue("ps");
        docker.Enqueue("info", "inactive");
        docker.Enqueue("ps", unrelatedContainer ? ContainerId : "");
        if (stops)
        {
            docker.Enqueue("ps");
            docker.Enqueue("stop");
        }

        var result = await StopAsync(settings with { StopDesktop = true });
        Assert.Equal(stops, docker.Calls.Any(command => command.Arguments.Contains("desktop") &&
            command.Arguments.Contains("stop")));
        Assert.Contains(stops ? "Docker Desktop stopped" : "Docker Desktop stayed open", result.Message);
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task RemoteEngineContextIsRejected()
    {
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", Configuration);
        docker.Enqueue("config");
        docker.Enqueue("inspect", "tcp://example.test:2375");

        var error = await Assert.ThrowsAsync<LauncherException>(StartAsync);
        Assert.Contains("named pipe", error.Message);
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("up"));
    }

    [Fact]
    public async Task ValidatesConfiguredUrlAgainstPublishedPort()
    {
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", Configuration);

        var error = await Assert.ThrowsAsync<LauncherException>(() =>
            lifecycle.ValidateAsync(settings with { ApplicationUrl = "http://localhost:3001" }, default));
        Assert.Contains("published frontend port", error.Message);
    }

    [Fact]
    public async Task CanceledStartupCanBeRetried()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lifecycle.StartAsync(settings, new InlineProgress(progress), cancellation.Token));
        Assert.Empty(docker.Calls);

        StartupCommands();
        docker.Enqueue("ps");
        docker.Enqueue("up");
        docker.Enqueue("ps", ReadyServices);
        Assert.True((await StartAsync()).Ready);
    }

    [Fact]
    public async Task SettingsRoundTripWithoutTouchingTheComposeEnvironment()
    {
        var store = new SettingsStore(Path.Combine(directory, "application data"));
        var original = settings with { DarkTheme = true, AutoStart = false, StopDesktop = true };
        await store.SaveAsync(original);

        Assert.Equal(original, await store.LoadAsync());
        Assert.Equal("", await File.ReadAllTextAsync(Path.Combine(directory, ".env")));
    }

    [Fact]
    public async Task ManagedStartupRejectsATamperedCachedReleaseWithoutDownloadingAgain()
    {
        var managedDirectory = Path.Combine(directory, "managed");
        var releaseServer = new ReleaseHttp();
        using var github = new HttpClient(releaseServer);
        var managed = new ManagedDeployment(managedDirectory, github);
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false, managed);
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        await service.ValidateAsync(new LauncherSettings(), default);
        var cachedCompose = Path.Combine(managedDirectory, "releases", "v0.28.0", "docker-compose.prod.yml");
        Assert.True(File.Exists(cachedCompose));
        await File.AppendAllTextAsync(cachedCompose, "changed");

        var requests = releaseServer.Requests;
        docker.Enqueue("version");
        docker.Enqueue("version");
        var error = await Assert.ThrowsAsync<LauncherException>(() =>
            service.StartAsync(new LauncherSettings(), new InlineProgress(progress), default));

        Assert.Contains("failed verification", error.Message);
        Assert.Equal(requests, releaseServer.Requests);
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("up"));
    }

    [Fact]
    public async Task ManagedReleaseCheckOffersOnlyANewerVersionAndDoesNotChangeTheCache()
    {
        var releaseServer = new ReleaseHttp();
        using var github = new HttpClient(releaseServer);
        var managedDirectory = Path.Combine(directory, "managed");
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false,
            new ManagedDeployment(managedDirectory, github));
        var options = new LauncherSettings();
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        await service.ValidateAsync(options, default);
        Assert.Null(await service.CheckForUpdateAsync(options, default));

        releaseServer.Tag = "v0.29.0";
        var state = Path.Combine(managedDirectory, "release.json");
        var before = await File.ReadAllTextAsync(state);
        var update = await service.CheckForUpdateAsync(options, default);
        Assert.Equal(new SecuroUpdate("v0.28.0", "v0.29.0"), update);
        Assert.Equal(before, await File.ReadAllTextAsync(state));
        Assert.False(Directory.Exists(Path.Combine(managedDirectory, "releases", "v0.29.0")));
        releaseServer.Tag = "v0.27.0";
        Assert.Null(await service.CheckForUpdateAsync(options, default));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task CachedImageLockAcceptsBothLineEndingsAndRejectsContentChanges(string newline)
    {
        var managedDirectory = Path.Combine(directory, "managed");
        using var github = new HttpClient(new ReleaseHttp());
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false,
            new ManagedDeployment(managedDirectory, github));
        var options = new LauncherSettings();

        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        await service.ValidateAsync(options, default);

        var lockPath = Path.Combine(managedDirectory, "releases", "v0.28.0", "images.lock.yml");
        var imageLock = await File.ReadAllTextAsync(lockPath);
        Assert.DoesNotContain("\r", imageLock);
        await File.WriteAllTextAsync(lockPath, imageLock.Replace("\n", newline, StringComparison.Ordinal));

        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        await service.ValidateAsync(options, default);

        await File.AppendAllTextAsync(lockPath, newline + "  unexpected-service: {}");
        docker.Enqueue("version");
        docker.Enqueue("version");
        var error = await Assert.ThrowsAsync<LauncherException>(() => service.ValidateAsync(options, default));
        Assert.Contains("failed verification", error.Message);
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task ChangedDatabaseVolumeRejectsAnUpdateBeforeStoppingContainers()
    {
        using var github = new HttpClient(new ReleaseHttp());
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false,
            new ManagedDeployment(Path.Combine(directory, "managed"), github));
        var options = new LauncherSettings();
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        await service.ValidateAsync(options, default);

        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config");
        docker.Enqueue("config", ManagedConfiguration);
        docker.Enqueue("config", ManagedConfiguration.Replace("securo_pgdata", "unrelated_pgdata"));
        var error = await Assert.ThrowsAsync<LauncherException>(() => service.ApplyUpdateAsync(options,
            new SecuroUpdate("v0.28.0", "v0.29.0"), new InlineProgress(progress), default));

        Assert.Contains("storage layout", error.Message);
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("stop"));
        Assert.DoesNotContain(docker.Calls, command => command.Arguments.Contains("up"));
        Assert.Empty(docker.Pending);
    }

    [Fact]
    public async Task RestoreRejectsNonPostgresArchivesBeforeStartingDocker()
    {
        var file = Path.Combine(directory, "not-a-backup.dump");
        await File.WriteAllTextAsync(file, "invalid dump");
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false,
            new ManagedDeployment(Path.Combine(directory, "managed"), client));

        var error = await Assert.ThrowsAsync<LauncherException>(() =>
            service.RestoreDatabaseAsync(new LauncherSettings(), file, new InlineProgress(progress), default));

        Assert.Contains("custom-format backup", error.Message);
        Assert.Empty(docker.Calls);
    }

    [Fact]
    public async Task SwitchingDatabasesRequiresAPersistedVerifiedRestore()
    {
        var service = new SecuroLifecycle(docker, client, _ => Task.FromResult(false), () => false,
            new ManagedDeployment(Path.Combine(directory, "managed"), client));

        var error = await Assert.ThrowsAsync<LauncherException>(() =>
            service.UseRestoredDatabaseAsync(new LauncherSettings(), new InlineProgress(progress), default));

        Assert.Contains("no verified restore", error.Message);
        Assert.Empty(docker.Calls);
    }

    private Task<ProjectStatus> StartAsync() => lifecycle.StartAsync(settings, new InlineProgress(progress), default);
    private Task<StopResult> StopAsync(LauncherSettings options) =>
        lifecycle.StopAsync(options, new InlineProgress(progress), default);

    private void StartupCommands(bool engineRunning = true)
    {
        docker.Enqueue("version");
        docker.Enqueue("version");
        docker.Enqueue("config", Configuration);
        docker.Enqueue("config");
        EngineCommands(engineRunning);
        if (!engineRunning)
        {
            docker.Enqueue("status", "Could not retrieve status.", 1);
            docker.Enqueue("start");
            EngineCommands();
        }
    }

    private void StopCommands()
    {
        docker.Enqueue("config", Configuration);
        EngineCommands();
    }

    private void EngineCommands(bool running = true)
    {
        docker.Enqueue("inspect", "npipe:////./pipe/dockerDesktopLinuxEngine");
        docker.Enqueue("info", running ? "linux" : "", running ? 0 : 1);
    }

    private string Ownership(string folder) =>
        JsonSerializer.Serialize(new[] { folder, Path.Combine(folder, settings.ComposeFile) });

    public void Dispose()
    {
        client.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    private sealed class InlineProgress(List<string> log) : IProgress<string>
    {
        public void Report(string value) => log.Add(value);
    }

    private sealed class FakeDocker : IDockerCli
    {
        public List<DockerCommand> Calls { get; } = [];
        public Queue<(string Verb, DockerResult Result)> Pending { get; } = new();

        public void Enqueue(string verb, string output = "", int exitCode = 0) =>
            Pending.Enqueue((verb, new DockerResult(exitCode, output)));

        public Task<DockerResult> RunAsync(DockerCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(command);
            Assert.True(Pending.TryDequeue(out var call), string.Join(" ", command.Arguments));
            Assert.Contains(call.Verb, command.Arguments);
            return Task.FromResult(call.Result);
        }
    }

    private sealed class RecordingHttp : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Hosts.Add(request.RequestUri.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class ReleaseHttp : HttpMessageHandler
    {
        private int requests;
        public int Requests => requests;
        public string Tag { get; set; } = "v0.28.0";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requests);
            var uri = request.RequestUri!;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.Method == HttpMethod.Head)
                response.Headers.Add("Docker-Content-Digest", "sha256:" + ContainerId);
            else
                response.Content = new StringContent(uri.AbsolutePath switch
                {
                    "/repos/securo-finance/securo/releases/latest" => JsonSerializer.Serialize(new { tag_name = Tag }),
                    var path when path.Contains("/commits/") =>
                        """{"sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""",
                    "/token" => """{"token":"public-image-token"}""",
                    _ => "services: {}"
                });
            return Task.FromResult(response);
        }
    }
}
