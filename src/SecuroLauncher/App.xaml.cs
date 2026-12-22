using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using SecuroLauncher.Core;

namespace SecuroLauncher;

public partial class App : Application
{
    private Mutex? instance;
    private HttpClient? http;
    private HttpClient? github;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(true, @"Local\SecuroLauncher", out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("Securo Launcher is already open.", "Securo Launcher");
            Shutdown();
            return;
        }

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SecuroLauncher");
        var docker = FindDocker();
        http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(4) };
        github = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var lifecycle = new SecuroLifecycle(new DockerCli(docker),
            http, DesktopSafety.IsIdleAsync, DesktopSafety.HasRunningProcess,
            new ManagedDeployment(Path.Combine(directory, "deployment"), github));
        MainWindow = new MainWindow(new LauncherViewModel(lifecycle, new SettingsStore(directory)));
        MainWindow.Show();
    }

    private static string FindDocker()
    {
        var user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "DockerDesktop", "resources", "bin", "docker.exe");
        var machine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Docker", "Docker", "resources", "bin", "docker.exe");
        return File.Exists(user) ? user : File.Exists(machine) ? machine : "docker.exe";
    }

    protected override void OnExit(ExitEventArgs e)
    {
        http?.Dispose();
        github?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
