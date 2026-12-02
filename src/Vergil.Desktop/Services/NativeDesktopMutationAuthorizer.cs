using System.Windows;
using System.Windows.Threading;
using Vergil.Core.Contracts;
using Vergil.Core.Settings;

namespace Vergil.Desktop.Services;

/// <summary>
/// Native WPF confirmation gate executed strictly outside WebView2 (V-13, V-24).
/// Ensures a compromised or unexpected frontend message carrying confirmed=true
/// cannot independently authorize a privileged Windows servicing mutation without
/// explicit native desktop user consent followed by operation-scoped UAC elevation.
/// Safely marshals confirmation onto the WPF UI dispatcher and fails closed if
/// the dispatcher is shutting down or cancelled.
/// </summary>
public sealed class NativeDesktopMutationAuthorizer : IPrivilegedMutationAuthorizer
{
    private readonly Window _ownerWindow;
    private readonly IAppSettingsStore _settingsStore;
    private readonly CancellationToken _shutdownToken;

    public NativeDesktopMutationAuthorizer(
        Window ownerWindow,
        IAppSettingsStore settingsStore,
        CancellationToken shutdownToken = default)
    {
        _ownerWindow = ownerWindow ?? throw new ArgumentNullException(nameof(ownerWindow));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _shutdownToken = shutdownToken;
    }

    public bool ConfirmPrivilegedMutation(
        string operationId,
        string displayName,
        string exactCommandOrScope,
        string consequences)
    {
        if (_shutdownToken.IsCancellationRequested
            || _ownerWindow.Dispatcher.HasShutdownStarted
            || _ownerWindow.Dispatcher.HasShutdownFinished)
        {
            return false;
        }

        bool isItalian = string.Equals(_settingsStore.GetCurrent().Language, "it", StringComparison.OrdinalIgnoreCase);

        string title = isItalian
            ? "VERGIL — Conferma operazione amministrativa di manutenzione"
            : "VERGIL — Confirm Privileged Maintenance Operation";

        string message = isItalian
            ? $"Confermi di voler avviare questa operazione amministrativa di sistema?\n\n" +
              $"Operazione: {displayName}\n" +
              $"Comando fisso: {exactCommandOrScope}\n\n" +
              $"Effetti: {consequences}\n\n" +
              $"Verrà richiesta un'autorizzazione UAC dedicata esclusivamente a questa singola operazione."
            : $"Confirm that you want to start this privileged system maintenance operation?\n\n" +
              $"Operation: {displayName}\n" +
              $"Fixed command: {exactCommandOrScope}\n\n" +
              $"Impact: {consequences}\n\n" +
              $"A dedicated Windows UAC prompt scoped strictly to this single operation will follow.";

        bool ShowPrompt()
        {
            if (_shutdownToken.IsCancellationRequested)
            {
                return false;
            }

            MessageBoxResult res = _ownerWindow.IsVisible
                ? System.Windows.MessageBox.Show(_ownerWindow, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : System.Windows.MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return res == MessageBoxResult.Yes;
        }

        if (_ownerWindow.Dispatcher.CheckAccess())
        {
            return ShowPrompt();
        }

        try
        {
            return _ownerWindow.Dispatcher
                .InvokeAsync(ShowPrompt, DispatcherPriority.Normal, _shutdownToken)
                .Task
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
