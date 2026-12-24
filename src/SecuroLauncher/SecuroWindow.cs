using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace SecuroLauncher;

internal sealed class SecuroWindow : Window
{
    private readonly WebView2 view = new();
    private readonly Action<Uri> openBrowser;
    private bool closed;

    public SecuroWindow(Uri url, Action<Uri> openBrowser)
    {
        Url = url;
        this.openBrowser = openBrowser;
        Title = "Securo";
        Width = 1200;
        Height = 800;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = view;
    }

    public Uri Url { get; }

    public async Task NavigateAsync()
    {
        var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SecuroLauncher", "webview2");
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataDirectory);
        if (closed)
            return;

        await view.EnsureCoreWebView2Async(environment);
        if (closed)
            return;

        var browser = view.CoreWebView2;
        browser.Settings.AreHostObjectsAllowed = false;
        browser.Settings.IsWebMessageEnabled = false;
        browser.NavigationStarting += (_, args) =>
        {
            if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) && IsSecuroOrigin(target))
                return;
            args.Cancel = true;
            if (args.IsUserInitiated && target is { Scheme: "http" or "https" })
                openBrowser(target);
        };
        browser.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (!args.IsUserInitiated || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var target))
                return;
            if (IsSecuroOrigin(target))
                browser.Navigate(target.AbsoluteUri);
            else if (target.Scheme is "http" or "https")
                openBrowser(target);
        };
        browser.Navigate(Url.AbsoluteUri);
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        view.Dispose();
        base.OnClosed(e);
    }

    private bool IsSecuroOrigin(Uri target) => target.Scheme == Url.Scheme && target.Host == Url.Host && target.Port == Url.Port;
}
