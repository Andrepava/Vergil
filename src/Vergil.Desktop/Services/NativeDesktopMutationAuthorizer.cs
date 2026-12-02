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

        return InvokePromptOnUiThread(title, message);
    }

    public bool ConfirmInterruptedUpdateRecovery(
        string operationInstanceId,
        string packageId,
        string packageName,
        string targetVersion,
        bool rebootEvidenceRequired,
        bool rebootEvidenceEstablished,
        string? bootSessionDetail = null)
    {
        if (_shutdownToken.IsCancellationRequested
            || _ownerWindow.Dispatcher.HasShutdownStarted
            || _ownerWindow.Dispatcher.HasShutdownFinished)
        {
            return false;
        }

        bool isItalian = string.Equals(_settingsStore.GetCurrent().Language, "it", StringComparison.OrdinalIgnoreCase);

        string title = isItalian
            ? "VERGIL — Conferma e rimozione del blocco aggiornamento interrotto"
            : "VERGIL — Acknowledge and Clear Interrupted Update Lock";

        string rebootLine = rebootEvidenceRequired
            ? (isItalian
                ? $"\nEvidenza riavvio Windows: richiesta e verificata ({bootSessionDetail ?? "nuova sessione di avvio di Windows"})."
                : $"\nWindows reboot evidence: required and verified ({bootSessionDetail ?? "subsequent Windows boot session confirmed"}).")
            : string.Empty;

        string message = isItalian
            ? $"Confermi di voler riconoscere l'aggiornamento interrotto e rimuovere il blocco degli aggiornamenti?\n\n" +
              $"Pacchetto: {packageName} ({packageId})\n" +
              $"Versione richiesta: {targetVersion}\n" +
              $"ID operazione: {operationInstanceId}{rebootLine}\n\n" +
              $"Informazioni importanti:\n" +
              $"• L'aggiornamento precedente è stato interrotto o il suo esito non può essere stabilito.\n" +
              $"• Il pacchetto potrebbe essere stato aggiornato completamente, parzialmente o lasciato invariato.\n" +
              $"• La rimozione del blocco non ripara, completa, annulla né riprova l'aggiornamento precedente.\n" +
              $"• Verifica che il programma di installazione precedente non sia più in esecuzione.\n" +
              $"• Windows potrebbe comunque richiedere un riavvio o un intervento manuale sull'installer.\n" +
              $"• Il ripristino consente di avviare successivi aggiornamenti esplicitamente autorizzati dall'utente."
            : $"Confirm that you want to acknowledge this interrupted update and clear the update lock?\n\n" +
              $"Package: {packageName} ({packageId})\n" +
              $"Requested version: {targetVersion}\n" +
              $"Operation ID: {operationInstanceId}{rebootLine}\n\n" +
              $"Important disclosures:\n" +
              $"• The previous update was interrupted or its outcome could not be established.\n" +
              $"• The package may have been fully updated, partially updated, or left unchanged.\n" +
              $"• Clearing the lock does not repair, complete, roll back, or retry the previous update.\n" +
              $"• You must verify that the previous installer is no longer running.\n" +
              $"• Windows may still require a restart or manual installer follow-up.\n" +
              $"• Recovery permits subsequent user-authorized update operations.";

        return InvokePromptOnUiThread(title, message);
    }

    private bool InvokePromptOnUiThread(string title, string message)
    {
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
