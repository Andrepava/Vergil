using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Services;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Diagnostics;
using Vergil.Infrastructure.Hardware;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Notifications;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Privilege;
using Vergil.Infrastructure.Security;
using Vergil.Infrastructure.Settings;

namespace Vergil.Desktop;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly IPersistenceStore _persistenceStore;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IWindowsStartupRegistrar _startupRegistrar;
    private readonly INotificationService _notificationService;
    private readonly ElevatedHelperClient _modeController;
    private readonly IDefenderStatusProvider _defenderProvider;
    private readonly IHardwareMonitoringService _monitoringService;
    private readonly IDiagnosticsService _diagnosticsService;
    private readonly IMaintenanceService _maintenanceService;
    private readonly ISecurityUpdateService _securityUpdateService;
    private readonly WebViewHostSecurity _hostSecurity;
    private readonly SystemTrayController _trayController;
    private readonly bool _launchedMinimizedArg;

    private bool _isInitialized;
    private bool _isMonitoringStarted;
    private volatile bool _isWebViewReady;
    private volatile bool _isClosing;
    private volatile bool _explicitExitRequested;
    private volatile bool _pendingOpenNotifications;

    public MainWindow(bool launchedMinimizedArg = false)
    {
        InitializeComponent();
        _launchedMinimizedArg = launchedMinimizedArg;

        _persistenceStore = new SqlitePersistenceStore();
        _settingsStore = new JsonAppSettingsStore(activitySink: _persistenceStore);
        AppSettings initialSettings = _settingsStore.GetCurrent();

        _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System,
            ActivitySeverity.Info,
            "app:startup",
            "VERGIL started",
            $"Desktop host started as standard user (Standard Monitoring default, {initialSettings.MonitoringIntervalSeconds}s interval). Local SQLite storage: {(_persistenceStore.IsHealthy ? "Healthy (WAL)" : "Degraded")}.",
            _persistenceStore.IsHealthy ? ActivityResult.Success : ActivityResult.Warning,
            _persistenceStore.IsHealthy ? null : _persistenceStore.LastError));

        _startupRegistrar = new WindowsStartupRegistrar(activitySink: _persistenceStore);
        _notificationService = new NotificationService(
            initialSettings: initialSettings.EffectiveNotifications,
            persistenceStore: _persistenceStore,
            activitySink: _persistenceStore);

        // Always start in Standard Monitoring — Advanced Monitoring requires explicit user UAC consent.
        _modeController = new ElevatedHelperClient(activitySink: _persistenceStore);
        _defenderProvider = new WindowsDefenderMonitor(_modeController, _persistenceStore);

        _monitoringService = new HardwareMonitoringService(
            new WindowsHardwareTelemetryProvider(_modeController),
            samplingIntervalMs: initialSettings.MonitoringIntervalSeconds * 1000,
            maxHistorySamples: TelemetryHistoryTracker.DefaultMaxSamples,
            persistenceStore: _persistenceStore,
            persistenceInterval: HardwareMonitoringService.DefaultPersistenceInterval);

        _diagnosticsService = new DiagnosticsService(
            _monitoringService,
            _modeController,
            _persistenceStore,
            _persistenceStore,
            notificationService: _notificationService);

        _maintenanceService = new MaintenanceService(
            _modeController,
            _diagnosticsService,
            _persistenceStore,
            _persistenceStore,
            notificationService: _notificationService,
            mutationAuthorizer: new NativeDesktopMutationAuthorizer(this, _settingsStore));

        _securityUpdateService = new SecurityUpdateService(
            _defenderProvider,
            _modeController,
            _persistenceStore,
            _persistenceStore,
            notificationService: _notificationService);

        _trayController = new SystemTrayController(initialSettings.Language);
        _trayController.UpdateMonitoringMode(MonitoringMode.Standard);
        _trayController.UpdateUnreadNotifications(_notificationService.GetSnapshot().UnreadCount);
        _trayController.OpenRequested += (_, _) => Dispatcher.InvokeAsync(RestoreAndActivate);
        _trayController.ShowNotificationsRequested += (_, _) => Dispatcher.InvokeAsync(RestoreAndOpenNotifications);
        _trayController.ExitRequested += (_, _) => Dispatcher.InvokeAsync(RequestExplicitExit);

        _hostSecurity = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            _monitoringService,
            _modeController,
            _defenderProvider,
            persistenceStore: _persistenceStore,
            selectExportDestination: ShowExportSaveDialog,
            diagnosticsService: _diagnosticsService,
            maintenanceService: _maintenanceService,
            securityUpdateService: _securityUpdateService,
            settingsStore: _settingsStore,
            startupRegistrar: _startupRegistrar,
            notificationService: _notificationService,
            onSettingsApplied: OnSettingsApplied,
            onMonitoringModeChanged: OnMonitoringModeChanged,
            nativeToolLauncher: new WindowsNativeToolLauncher());

        _monitoringService.SnapshotUpdated += OnSnapshotUpdated;
        _notificationService.NotificationsChanged += OnNotificationsChanged;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    public bool ShouldStartMinimizedToTray =>
        _launchedMinimizedArg || _settingsStore.GetCurrent().StartMinimized;

    public void StartMinimizedInBackground()
    {
        EnsureMonitoringStarted();
        Hide();
    }

    public void RestoreAndActivate()
    {
        if (_isClosing)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void RestoreAndOpenNotifications()
    {
        RestoreAndActivate();
        if (_isWebViewReady)
        {
            PushOpenNotificationsToWebView();
        }
        else
        {
            _pendingOpenNotifications = true;
        }
    }

    public void RequestExplicitExit()
    {
        if (_isClosing)
        {
            return;
        }

        _explicitExitRequested = true;
        Close();
    }

    private void EnsureMonitoringStarted()
    {
        if (_isMonitoringStarted)
        {
            return;
        }

        _isMonitoringStarted = true;
        _ = _monitoringService.StartAsync();
    }

    private void OnSettingsApplied(AppSettings updated)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosing)
            {
                _trayController.UpdateLanguage(updated.Language);
            }
        });
    }

    private void OnMonitoringModeChanged(MonitoringMode mode)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosing)
            {
                _trayController.UpdateMonitoringMode(mode);
            }
        });
    }

    private string? ShowExportSaveDialog(string format, string defaultFileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"Export VERGIL Activity Log ({format.ToUpperInvariant()})",
            FileName = defaultFileName,
            AddExtension = true,
            OverwritePrompt = true,
            Filter = format switch
            {
                "csv" => "CSV files (*.csv)|*.csv",
                "txt" => "Text files (*.txt)|*.txt",
                "html" => "HTML files (*.html)|*.html",
                _ => "All files (*.*)|*.*"
            }
        };

        bool? result = dialog.ShowDialog(this);
        return result == true ? dialog.FileName : null;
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
        EnsureMonitoringStarted();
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

        string source = e.Source;

        // Offload long-running WinGet discovery from the WPF UI thread so monitoring and UI stay responsive.
        if (rawJson.Contains("\"updates:discover\"", StringComparison.Ordinal))
        {
            _ = Task.Run(() =>
            {
                string asyncResp = _hostSecurity.HandleWebMessage(source, rawJson);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!_isClosing && _isWebViewReady)
                    {
                        try { AppWebView.CoreWebView2?.PostWebMessageAsString(asyncResp); } catch { }
                    }
                });
            });
            return;
        }

        string responseJson = _hostSecurity.HandleWebMessage(source, rawJson);
        AppWebView.CoreWebView2?.PostWebMessageAsString(responseJson);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            _isWebViewReady = true;
            FallbackPanel.Visibility = Visibility.Collapsed;
            AppWebView.Visibility = Visibility.Visible;

            TelemetrySnapshotEnvelope? existing = _monitoringService.GetLatestSnapshot();
            if (existing is not null)
            {
                PushSnapshotToWebView(existing);
            }

            PushNotificationsToWebView(_notificationService.GetSnapshot());

            if (_pendingOpenNotifications)
            {
                _pendingOpenNotifications = false;
                PushOpenNotificationsToWebView();
            }
        }
        else
        {
            ShowFallback(
                "Local interface failed to load",
                "VERGIL could not render the local frontend page.",
                $"WebView2 error status: {e.WebErrorStatus}");
        }
    }

    private void OnSnapshotUpdated(object? sender, TelemetrySnapshotEnvelope snapshot)
    {
        if (_isClosing)
        {
            return;
        }

        // Always evaluate local notification thresholds even when minimized to tray.
        try
        {
            _notificationService.EvaluateTelemetry(snapshot);
        }
        catch
        {
            // Isolate notification evaluation from live telemetry updates.
        }

        if (_isWebViewReady)
        {
            PushSnapshotToWebView(snapshot);
        }
    }

    private void OnNotificationsChanged(object? sender, NotificationCenterSnapshot snapshot)
    {
        if (_isClosing)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosing)
            {
                _trayController.UpdateUnreadNotifications(snapshot.UnreadCount);
            }
        });

        if (_isWebViewReady)
        {
            PushNotificationsToWebView(snapshot);
        }
    }

    private void PushSnapshotToWebView(TelemetrySnapshotEnvelope snapshot)
    {
        string json;
        try
        {
            json = _hostSecurity.SerializeTelemetryPushEvent(snapshot);
        }
        catch
        {
            return;
        }

        PostJsonToWebView(json);
    }

    private void PushNotificationsToWebView(NotificationCenterSnapshot snapshot)
    {
        string json;
        try
        {
            json = _hostSecurity.SerializeNotificationsPushEvent(snapshot);
        }
        catch
        {
            return;
        }

        PostJsonToWebView(json);
    }

    private void PushOpenNotificationsToWebView()
    {
        try
        {
            PostJsonToWebView(_hostSecurity.SerializeOpenNotificationsEvent());
        }
        catch
        {
            // Ignore serialization race.
        }
    }

    private void PostJsonToWebView(string json)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isClosing || !_isWebViewReady)
            {
                return;
            }

            try
            {
                AppWebView.CoreWebView2?.PostWebMessageAsString(json);
            }
            catch
            {
                // Ignore transient WebView teardown races.
            }
        });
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

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_explicitExitRequested && _settingsStore.GetCurrent().MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        _isWebViewReady = false;
        _monitoringService.SnapshotUpdated -= OnSnapshotUpdated;
        _notificationService.NotificationsChanged -= OnNotificationsChanged;

        _trayController.Dispose();

        _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System,
            ActivitySeverity.Info,
            "app:shutdown",
            "VERGIL closed",
            "Application shut down cleanly, stopped elevated helper if active, and flushed local SQLite storage.",
            ActivityResult.Success));

        _securityUpdateService.Dispose();
        _maintenanceService.Dispose();
        _diagnosticsService.Dispose();
        _monitoringService.Dispose();
        _modeController.Dispose();

        try
        {
            _persistenceStore.FlushAsync().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown flush race.
        }
        _persistenceStore.Dispose();
        AppWebView.Dispose();

        System.Windows.Application.Current?.Shutdown(0);
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);
}
