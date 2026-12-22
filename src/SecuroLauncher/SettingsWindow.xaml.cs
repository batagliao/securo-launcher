using System.IO;
using System.Windows;
using Microsoft.Win32;
using SecuroLauncher.Core;

namespace SecuroLauncher;

public partial class SettingsWindow : Window
{
    public LauncherSettings Settings { get; private set; }

    public SettingsWindow(LauncherSettings settings)
    {
        Settings = settings;
        InitializeComponent();
        Folder.Text = settings.InstallationDirectory;
        ComposeFile.Text = settings.ComposeFile;
        ProjectName.Text = settings.ProjectName;
        ApplicationUrl.Text = settings.ApplicationUrl;
        StartupSeconds.Text = settings.StartupSeconds.ToString();
        ShutdownSeconds.Text = settings.ShutdownSeconds.ToString();
        AutoStart.IsChecked = settings.AutoStart;
        OpenBrowser.IsChecked = settings.OpenBrowser;
        StopOnClose.IsChecked = settings.StopOnClose;
        StopDesktop.IsChecked = settings.StopDesktop;
        DarkTheme.IsChecked = settings.DarkTheme;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var browse = new OpenFolderDialog { Title = "Select the Securo installation folder" };
        if (Directory.Exists(Folder.Text))
            browse.InitialDirectory = Folder.Text;
        if (browse.ShowDialog(this) == true)
            Folder.Text = browse.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(StartupSeconds.Text, out var startup) || !int.TryParse(ShutdownSeconds.Text, out var shutdown))
        {
            MessageBox.Show(this, "Enter whole seconds for both timeouts.", Title);
            return;
        }
        try
        {
            Settings = new LauncherSettings
            {
                InstallationDirectory = Folder.Text.Trim(),
                ComposeFile = ComposeFile.Text.Trim(),
                ProjectName = ProjectName.Text.Trim(),
                ApplicationUrl = ApplicationUrl.Text.Trim(),
                StartupSeconds = startup,
                ShutdownSeconds = shutdown,
                AutoStart = AutoStart.IsChecked == true,
                OpenBrowser = OpenBrowser.IsChecked == true,
                StopOnClose = StopOnClose.IsChecked == true,
                StopDesktop = StopDesktop.IsChecked == true,
                DarkTheme = DarkTheme.IsChecked == true
            }.Validate();
            DialogResult = true;
        }
        catch (LauncherException error)
        {
            MessageBox.Show(this, error.Message, Title);
        }
    }
}
