using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using SecuroLauncher.Core;

namespace SecuroLauncher;

internal sealed class LauncherViewModel : INotifyPropertyChanged
{
    private readonly SecuroLifecycle lifecycle;
    private readonly SettingsStore store;
    private readonly List<string> messages = [];
    private CancellationTokenSource? operation;
    private ProjectStatus? project;
    private SecuroWindow? securoWindow;
    private bool starting;
    private bool restoring;
    private bool mayBeActive;
    private bool busy;
    private bool checkingForUpdate;
    private int revision;

    public LauncherViewModel(SecuroLifecycle lifecycle, SettingsStore store)
    {
        this.lifecycle = lifecycle;
        this.store = store;
        ToggleCommand = new UiCommand(async () =>
        {
            if (CanStop)
                await StopAsync();
            else
                await StartAsync();
        }, () => !Busy);
        OpenCommand = new UiCommand(OpenSecuroAsync, () => project?.Ready == true && !Busy);
        CancelCommand = new UiCommand(() =>
        {
            operation?.Cancel();
            return Task.CompletedTask;
        }, () => starting || restoring);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public LauncherSettings Settings { get; private set; } = new();
    public bool Busy => busy;
    public bool CanRestore => Settings.IsManaged && !Busy;
    public bool CanUseRestoredDatabase => CanRestore && Recovery.VerifiedRestore is not null;
    public string CancelLabel => restoring ? "Cancel restore" : "Cancel startup";
    public DatabaseRecoveryInfo Recovery { get; private set; } = new(null, null);
    public bool CanCheckForUpdates => Settings.IsManaged && !Busy && !checkingForUpdate;
    public SecuroUpdate? AvailableUpdate { get; private set; }
    public bool HasUpdate => AvailableUpdate is not null;
    public string UpdateLabel => AvailableUpdate is { } update ? $"Update to {update.AvailableTag}" : "Update";
    public bool CanStop => project?.Active == true || mayBeActive;
    public string ToggleLabel => CanStop ? "Stop Securo" : "Start Securo";
    public string ProjectDetails => project is null ? "" :
        project.Url is null ? project.Name : $"{project.Name}  ·  {project.Url.GetLeftPart(UriPartial.Authority)}";
    public IReadOnlyList<ServiceStatus> Services => project?.Services ?? [];
    public string Status { get; private set; } = "Securo is stopped.";
    public string Logs => string.Join(Environment.NewLine, messages);
    public ICommand ToggleCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand CancelCommand { get; }

    public async Task InitializeAsync()
    {
        await ExecuteAsync(async token =>
        {
            Settings = await store.LoadAsync();
            SetTheme();
            if (Settings.AutoStart)
                await StartCoreAsync(token);
            else
                ApplyStatus(await lifecycle.InspectAsync(Settings, token));
        });
        await RefreshRecoveryInfoAsync();
        await CheckForUpdatesAsync(manual: false);
    }

    public async Task CheckForUpdatesAsync(bool manual)
    {
        if (!CanCheckForUpdates)
            return;
        checkingForUpdate = true;
        var observedSettings = Settings;
        var checkedRevision = revision;
        Notify();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var update = await lifecycle.CheckForUpdateAsync(observedSettings, timeout.Token);
            if (revision != checkedRevision)
                return;
            AvailableUpdate = update;
            if (manual && update is null)
                Report("No eligible Securo update is available.");
        }
        catch (Exception error) when (error is LauncherException or OperationCanceledException or IOException or
            UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (manual && revision == checkedRevision)
                Report("Could not look up Securo releases. Try again later.");
        }
        finally
        {
            checkingForUpdate = false;
            Notify();
        }
    }

    public void DismissUpdate()
    {
        AvailableUpdate = null;
        Notify();
    }

    public Task UpdateAsync() => ExecuteAsync(async token =>
    {
        if (AvailableUpdate is not { } update)
            return;
        DismissUpdate();
        var ready = await lifecycle.ApplyUpdateAsync(Settings, update, new Progress<string>(Report), token);
        Recovery = new DatabaseRecoveryInfo(null, null);
        ApplyStatus(ready);
        Report($"Securo {update.AvailableTag} is ready.");
        if (Settings.OpenBrowser)
            await OpenSecuroAsync();
    });

    public Task RestoreAsync(string fileName) => ExecuteAsync(async token =>
    {
        restoring = true;
        Notify();
        try
        {
            var restore = await lifecycle.RestoreDatabaseAsync(Settings, fileName, new Progress<string>(Report), token);
            Recovery = Recovery with { VerifiedRestore = restore };
            Report($"Verified the backup in {restore.Volume}. Choose Use restored database to switch.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Report("Restore canceled. Choose the backup again to retry in a fresh volume.");
        }
        finally
        {
            restoring = false;
        }
    });

    public Task RefreshRecoveryInfoAsync() => ExecuteAsync(RefreshRecoveryAsync);

    public Task UseRestoredDatabaseAsync() => ExecuteAsync(async token =>
    {
        var activation = await lifecycle.UseRestoredDatabaseAsync(Settings, new Progress<string>(Report), token);
        Recovery = new DatabaseRecoveryInfo(null, null);
        AvailableUpdate = null;
        mayBeActive = false;
        project = null;
        CloseSecuroWindow();
        Report($"Selected {activation.ActiveVolume}. Original database volume: {activation.PreviousVolume}. Click Start Securo to open the restored database.");
    });

    private async Task RefreshRecoveryAsync(CancellationToken token) =>
        Recovery = await lifecycle.GetRecoveryInfoAsync(Settings, token);

    public Task SaveAsync(LauncherSettings settings) => ExecuteAsync(async token =>
    {
        settings = settings.Validate();
        if (CanStop && (Settings.InstallationDirectory != settings.InstallationDirectory ||
            Settings.ProjectName != settings.ProjectName || Settings.ComposeFile != settings.ComposeFile))
            throw new LauncherException("Stop the current project before selecting another installation.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        ProjectStatus validated;
        try
        {
            validated = await lifecycle.ValidateAsync(settings, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherException("Docker did not finish validating the settings. Check Docker Desktop and try again.");
        }

        await store.SaveAsync(settings);
        Settings = settings;
        AvailableUpdate = null;
        await RefreshRecoveryAsync(token);
        project = validated;
        SetTheme();
        Report("Settings saved.");
        ApplyStatus(await lifecycle.InspectAsync(Settings, token));
    });

    public async Task RefreshAsync(CancellationToken token)
    {
        if (Busy)
            return;
        var settings = Settings;
        var checkedRevision = revision;
        try
        {
            var updated = await lifecycle.InspectAsync(settings, token);
            if (!Busy && revision == checkedRevision && !token.IsCancellationRequested)
                ApplyStatus(updated, background: true);
        }
        catch (LauncherException)
        {
            // Keep the last confirmed state and any actionable message from a manual operation.
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or OperationCanceledException or IOException)
        {
            // Polling retries automatically.
        }
    }

    public Task StartAsync() => ExecuteAsync(StartCoreAsync);

    public async Task<bool> StopAsync()
    {
        var stopped = false;
        await ExecuteAsync(async token =>
        {
            var result = await lifecycle.StopAsync(Settings, new Progress<string>(Report), token);
            project = result.Project;
            mayBeActive = false;
            CloseSecuroWindow();
            Report(result.Message);
            stopped = true;
        });
        return stopped;
    }

    private async Task StartCoreAsync(CancellationToken token)
    {
        starting = true;
        Notify();
        var progress = new Progress<string>(message =>
        {
            if (message.StartsWith("Starting Securo", StringComparison.Ordinal))
                mayBeActive = true;
            Report(message);
        });
        try
        {
            var ready = await lifecycle.StartAsync(Settings, progress, token);
            mayBeActive = false;
            ApplyStatus(ready);
            if (Settings.OpenBrowser)
                await OpenSecuroAsync();
        }
        finally
        {
            starting = false;
        }
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        if (busy)
            return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        busy = true;
        revision++;
        Notify();
        try
        {
            await action(cancellation.Token);
        }
        catch (LauncherException error)
        {
            Report(error.Message);
        }
        catch (OperationCanceledException)
        {
            Report("Startup canceled. Use Stop Securo if any services started.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Report("The launcher could not read settings or Docker's response. Check the installation and open Settings to retry.");
        }
        finally
        {
            operation = null;
            busy = false;
            Notify();
        }
    }

    private void ApplyStatus(ProjectStatus status, bool background = false)
    {
        var wasReady = project?.Ready == true;
        project = status;
        if (status.EngineAvailable)
            mayBeActive = status.Active;
        if (status.Notice is not null)
        {
            if (status.Notice != Status)
                Report(status.Notice);
            else
                Notify();
            return;
        }
        if (status.Ready && (!background || !wasReady))
            Report("Securo is ready.");
        else if (!background || wasReady)
            Report(!status.EngineAvailable ? "Docker engine unavailable. Open Docker Desktop or start Securo." :
                status.Active ? "Securo is running. Waiting for the frontend and API." : "Securo is stopped.");
        else
            Notify();
    }

    private void Report(string message)
    {
        Status = message;
        messages.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        if (messages.Count > 150)
            messages.RemoveAt(0);
        Notify();
    }

    public void CloseSecuroWindow() => securoWindow?.Close();

    private async Task OpenSecuroAsync()
    {
        if (project?.Url is not { } url || !project.Ready)
            return;

        if (securoWindow is { } existing && existing.Url == url)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        CloseSecuroWindow();
        SecuroWindow? window = null;
        try
        {
            window = new SecuroWindow(url, OpenBrowser);
            window.Closed += (_, _) => securoWindow = null;
            securoWindow = window;
            window.Show();
            await window.NavigateAsync();
        }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or
            InvalidOperationException or IOException or UnauthorizedAccessException or DllNotFoundException or
            BadImageFormatException or TypeInitializationException)
        {
            if (window is not null && securoWindow != window)
                return;
            window?.Close();
            Report("Securo's dedicated window could not start. Opening your default browser.");
            OpenBrowser(url);
        }
    }

    private void OpenBrowser(Uri url)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            Report("Windows could not open your default browser. Open the displayed Securo URL manually.");
        }
    }

    private void SetTheme()
    {
#pragma warning disable WPF0001
        Application.Current.ThemeMode = Settings.DarkTheme ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        CommandManager.InvalidateRequerySuggested();
    }

    private sealed class UiCommand(Func<Task> execute, Func<bool> canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }

        public bool CanExecute(object? parameter) => canExecute();
        public async void Execute(object? parameter) => await execute();
    }
}
