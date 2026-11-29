using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;

namespace Vergil.Desktop;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly WebViewHostSecurity _hostSecurity;
    private bool _isInitialized;

    public MainWindow()
    {
        InitializeComponent();
        _hostSecurity = new WebViewHostSecurity(new FoundationMetadataProvider());
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int useDarkMode = 1;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));
            }
        }
        catch
        {
            // Non-fatal on older Windows builds that do not support immersive dark mode titlebars.
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isInitialized)
        {
            return;
        }

        _isInitialized = true;
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        string? availableVersion;
        try
        {
            availableVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception ex)
        {
            ShowFallback(
                "Microsoft Edge WebView2 Runtime not found",
                "VERGIL requires the Microsoft Edge WebView2 Runtime to render its local interface.",
                $"Install the Evergreen WebView2 Runtime from Microsoft, then restart VERGIL. ({ex.Message})");
            return;
        }

        if (string.IsNullOrWhiteSpace(availableVersion))
        {
            ShowFallback(
                "Microsoft Edge WebView2 Runtime unavailable",
                "VERGIL requires the Microsoft Edge WebView2 Runtime to render its local interface.",
                "Install the Evergreen WebView2 Runtime from Microsoft, then restart VERGIL.");
            return;
        }

        string wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        string indexPath = Path.Combine(wwwrootPath, "index.html");
        if (!File.Exists(indexPath))
        {
            ShowFallback(
                "Local frontend assets not found",
                "The compiled VERGIL frontend bundle (wwwroot/index.html) is missing from the application output directory.",
                "Build the frontend (npm run build in src/vergil-ui) or rebuild the .NET solution before launching.");
            return;
        }

        try
        {
            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VERGIL",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            await AppWebView.EnsureCoreWebView2Async(environment);

            var core = AppWebView.CoreWebView2;
            ConfigureSecuritySettings(core.Settings);

            core.SetVirtualHostNameToFolderMapping(
                WebViewHostSecurity.VirtualHostName,
                wwwrootPath,
                CoreWebView2HostResourceAccessKind.DenyCors);

            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;

            core.Navigate(WebViewHostSecurity.EntryPointUrl);
        }
        catch (Exception ex)
        {
            ShowFallback(
                "Unable to initialize desktop view",
                "WebView2 initialization failed while loading the local interface.",
                ex.Message);
        }
    }

    private static void ConfigureSecuritySettings(CoreWebView2Settings settings)
    {
        settings.AreHostObjectsAllowed = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
#endif
    }

    private static void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebViewHostSecurity.IsAllowedNavigationUri(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string rawJson;
        try
        {
            rawJson = e.TryGetWebMessageAsString();
        }
        catch
        {
            rawJson = e.WebMessageAsJson;
        }

        string responseJson = _hostSecurity.HandleWebMessage(e.Source, rawJson);
        AppWebView.CoreWebView2?.PostWebMessageAsString(responseJson);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            FallbackPanel.Visibility = Visibility.Collapsed;
            AppWebView.Visibility = Visibility.Visible;
        }
        else
        {
            ShowFallback(
                "Local interface failed to load",
                "VERGIL could not render the local frontend page.",
                $"WebView2 error status: {e.WebErrorStatus}");
        }
    }

    private void ShowFallback(string title, string message, string? details = null)
    {
        AppWebView.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Visible;
        FallbackTitle.Text = title;
        FallbackMessage.Text = message;

        if (!string.IsNullOrWhiteSpace(details))
        {
            FallbackDetails.Text = details;
            FallbackDetails.Visibility = Visibility.Visible;
        }
        else
        {
            FallbackDetails.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        AppWebView.Dispose();
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);
}
