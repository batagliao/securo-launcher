using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SecuroLauncher;

public partial class MainWindow : Window
{
    private readonly LauncherViewModel model;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer;
    private bool refreshing;
    private bool closingApproved;

    public static readonly DependencyProperty CanEditSettingsProperty = DependencyProperty.Register(
        nameof(CanEditSettings), typeof(bool), typeof(MainWindow), new PropertyMetadata(true));

    public bool CanEditSettings
    {
        get => (bool)GetValue(CanEditSettingsProperty);
        private set => SetValue(CanEditSettingsProperty, value);
    }

    internal MainWindow(LauncherViewModel model)
    {
        this.model = model;
        InitializeComponent();
        DataContext = model;
        model.PropertyChanged += (_, _) => CanEditSettings = !model.Busy;
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timer.Tick += Refresh_Tick;
        Loaded += async (_, _) =>
        {
            await model.InitializeAsync();
            timer.Start();
        };
    }

    private async void Refresh_Tick(object? sender, EventArgs args)
    {
        if (refreshing)
            return;
        refreshing = true;
        try { await model.RefreshAsync(lifetime.Token); }
        finally { refreshing = false; }
    }

    private async void Settings_Click(object sender, RoutedEventArgs args)
    {
        var dialog = new SettingsWindow(model.Settings) { Owner = this };
        if (dialog.ShowDialog() == true)
            await model.SaveAsync(dialog.Settings);
    }

    private void Logs_TextChanged(object sender, TextChangedEventArgs args) => ((TextBox)sender).ScrollToEnd();

    private async void CheckUpdates_Click(object sender, RoutedEventArgs args) =>
        await model.CheckForUpdatesAsync(manual: true);

    private void DismissUpdate_Click(object sender, RoutedEventArgs args) => model.DismissUpdate();

    private async void ApplyUpdate_Click(object sender, RoutedEventArgs args)
    {
        if (model.AvailableUpdate is not { } update)
            return;
        var choice = MessageBox.Show(this,
            $"Update Securo from {update.InstalledTag} to {update.AvailableTag}? Securo will pause while the launcher verifies a database backup and applies the release.",
            "Update Securo", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (choice == MessageBoxResult.Yes)
            await model.UpdateAsync();
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs args)
    {
        await model.RefreshRecoveryInfoAsync();
        if (!model.CanRestore)
            return;
        var picker = new OpenFileDialog
        {
            Title = "Select a trusted Securo PostgreSQL backup",
            Filter = "PostgreSQL backup (*.dump)|*.dump|All files (*.*)|*.*",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SecuroLauncher", "deployment", "upgrade-backups")
        };
        if (model.Recovery.SuggestedBackup is { } backup && File.Exists(backup))
        {
            picker.InitialDirectory = Path.GetDirectoryName(backup) ?? picker.InitialDirectory;
            picker.FileName = Path.GetFileName(backup);
        }
        if (picker.ShowDialog(this) == true)
            await model.RestoreAsync(picker.FileName);
    }

    private async void UseRestoredDatabase_Click(object sender, RoutedEventArgs args)
    {
        if (model.Recovery.VerifiedRestore is not { } restore)
            return;
        var choice = MessageBox.Show(this,
            $"Switch Securo to the verified backup {Path.GetFileName(restore.BackupPath)} using {restore.ReleaseTag}?\n\n" +
            "Securo will stop and use the backup's point-in-time data the next time it starts. " +
            "The original database volume will still contain any changes made after the backup.",
            "Use restored database", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (choice == MessageBoxResult.Yes)
            await model.UseRestoredDatabaseAsync();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closingApproved)
            return;
        if (model.Busy)
        {
            e.Cancel = true;
            return;
        }

        if (!model.CanStop || !model.Settings.StopOnClose)
            return;
        e.Cancel = true;
        var choice = MessageBox.Show(this, "Stop Securo before closing the launcher?", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (choice == MessageBoxResult.Cancel)
            return;
        if (choice == MessageBoxResult.No || await model.StopAsync())
        {
            closingApproved = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        model.CloseSecuroWindow();
        base.OnClosed(e);
    }
}
