using System.Globalization;
using System.Text.RegularExpressions;
using Vergil.Core.Diagnostics;

namespace Vergil.Core.Maintenance;

public sealed record ClassifiedMaintenanceOutput(
    MaintenanceOperationStatus Status,
    bool RestartRecommended,
    string Summary,
    IReadOnlyList<string> Details);

/// <summary>
/// Locale-aware, conservative classifier and live progress parser for authorized Windows servicing
/// maintenance operations (DISM /StartComponentCleanup, DISM /RestoreHealth, SFC /scannow).
/// </summary>
public static partial class MaintenanceOutputClassifier
{
    public static int? TryParseServicingProgressPercent(string? rawOutput)
    {
        string text = DiagnosticOutputClassifier.NormalizeConsoleOutput(rawOutput);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        MatchCollection matches = ProgressPercentRegex().Matches(text);
        if (matches.Count == 0)
        {
            return null;
        }

        string last = matches[^1].Groups[1].Value.Replace(',', '.');
        if (double.TryParse(last, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            return Math.Clamp((int)Math.Round(pct), 0, 100);
        }

        return null;
    }

    public static ClassifiedMaintenanceOutput ClassifyDismStartComponentCleanup(int exitCode, string? stdOut, string? stdErr)
    {
        string text = Combine(stdOut, stdErr);
        string lower = text.ToLowerInvariant();

        if (exitCode != 0)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Failed,
                RestartRecommended: false,
                Summary: $"DISM /StartComponentCleanup failed with exit code {exitCode}.",
                Details: [string.IsNullOrWhiteSpace(text) ? $"DISM exited with code {exitCode}." : Truncate(text, 400)]);
        }

        bool explicitSuccess =
            lower.Contains("the operation completed successfully", StringComparison.Ordinal)
            || lower.Contains("operazione completata", StringComparison.Ordinal)
            || lower.Contains("der vorgang wurde erfolgreich abgeschlossen", StringComparison.Ordinal)
            || lower.Contains("l'opération a réussi", StringComparison.Ordinal)
            || lower.Contains("la operación se completó correctamente", StringComparison.Ordinal);

        if (explicitSuccess)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Completed,
                RestartRecommended: false,
                Summary: "DISM /StartComponentCleanup completed successfully (superseded components cleaned without /ResetBase).",
                Details: ["Component store cleanup finished cleanly. Check C:\\Windows\\Logs\\DISM\\dism.log for detailed servicing records."]);
        }

        return new ClassifiedMaintenanceOutput(
            MaintenanceOperationStatus.Inconclusive,
            RestartRecommended: false,
            Summary: "DISM /StartComponentCleanup exited with code 0, but localized confirmation text was not recognized.",
            Details: ["Review the captured command output excerpt or C:\\Windows\\Logs\\DISM\\dism.log directly."]);
    }

    public static ClassifiedMaintenanceOutput ClassifyDismRestoreHealth(int exitCode, string? stdOut, string? stdErr)
    {
        string text = Combine(stdOut, stdErr);
        string lower = text.ToLowerInvariant();

        if (exitCode != 0)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Failed,
                RestartRecommended: false,
                Summary: $"DISM /RestoreHealth failed with exit code {exitCode}.",
                Details:
                [
                    string.IsNullOrWhiteSpace(text) ? $"DISM exited with code {exitCode}." : Truncate(text, 400),
                    "If source files could not be downloaded (error 0x800f081f), verify Windows Update connectivity and inspect C:\\Windows\\Logs\\DISM\\dism.log."
                ]);
        }

        bool explicitRestored =
            lower.Contains("the restore operation completed successfully", StringComparison.Ordinal)
            || lower.Contains("operazione di ripristino completata", StringComparison.Ordinal)
            || lower.Contains("der wiederherstellungsvorgang wurde erfolgreich abgeschlossen", StringComparison.Ordinal)
            || lower.Contains("la restauration a été effectuée", StringComparison.Ordinal)
            || lower.Contains("la operación de restauración se completó correctamente", StringComparison.Ordinal)
            || lower.Contains("the operation completed successfully", StringComparison.Ordinal)
            || lower.Contains("operazione completata", StringComparison.Ordinal);

        if (explicitRestored)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Completed,
                RestartRecommended: true,
                Summary: "DISM /RestoreHealth completed successfully.",
                Details:
                [
                    "Windows component store repair completed cleanly.",
                    "Restart Windows manually when convenient (VERGIL never restarts automatically), or run SFC /scannow next if system files also need repair."
                ]);
        }

        return new ClassifiedMaintenanceOutput(
            MaintenanceOperationStatus.Inconclusive,
            RestartRecommended: false,
            Summary: "DISM /RestoreHealth exited with code 0, but localized confirmation text was not recognized.",
            Details: ["Review the captured command output excerpt or C:\\Windows\\Logs\\DISM\\dism.log directly."]);
    }

    public static ClassifiedMaintenanceOutput ClassifySfcScanNow(int exitCode, string? stdOut, string? stdErr)
    {
        string text = Combine(stdOut, stdErr);
        string lower = text.ToLowerInvariant();

        bool unableToFixSome =
            lower.Contains("unable to fix some of them", StringComparison.Ordinal)
            || lower.Contains("impossibile ripristinare alcuni", StringComparison.Ordinal)
            || lower.Contains("einige der dateien konnten nicht repariert werden", StringComparison.Ordinal)
            || lower.Contains("n'a pas pu réparer certains d'entre eux", StringComparison.Ordinal)
            || lower.Contains("no pudo reparar algunos de ellos", StringComparison.Ordinal)
            || lower.Contains("não conseguiu corrigir alguns deles", StringComparison.Ordinal);

        bool repaired =
            lower.Contains("successfully repaired them", StringComparison.Ordinal)
            || (lower.Contains("ripristinati", StringComparison.Ordinal) && !unableToFixSome)
            || (lower.Contains("erfolgreich repariert", StringComparison.Ordinal) && !unableToFixSome)
            || (lower.Contains("les a correctement réparés", StringComparison.Ordinal) && !unableToFixSome)
            || (lower.Contains("los reparó correctamente", StringComparison.Ordinal) && !unableToFixSome)
            || (lower.Contains("os reparou com êxito", StringComparison.Ordinal) && !unableToFixSome);

        bool clean =
            lower.Contains("did not find any integrity violations", StringComparison.Ordinal)
            || lower.Contains("nessuna violazione di integrit", StringComparison.Ordinal)
            || lower.Contains("keine integritätsverletzungen gefunden", StringComparison.Ordinal)
            || lower.Contains("n'a trouvé aucune violation d'intégrité", StringComparison.Ordinal)
            || lower.Contains("aucune violation d'intégrité", StringComparison.Ordinal)
            || lower.Contains("no encontró ninguna infracción de integridad", StringComparison.Ordinal)
            || lower.Contains("não encontrou nenhuma violação de integridade", StringComparison.Ordinal);

        bool couldNotPerform =
            lower.Contains("could not perform the requested operation", StringComparison.Ordinal)
            || lower.Contains("impossibile eseguire l'operazione richiesta", StringComparison.Ordinal)
            || lower.Contains("konnte den angeforderten vorgang nicht ausführen", StringComparison.Ordinal)
            || lower.Contains("n'a pas pu exécuter l'opération demandée", StringComparison.Ordinal)
            || lower.Contains("no pudo realizar la operación solicitada", StringComparison.Ordinal)
            || lower.Contains("não pôde executar a operação solicitada", StringComparison.Ordinal);

        // V-23: Explicit failure precedence first.
        if (couldNotPerform || exitCode != 0)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Failed,
                RestartRecommended: false,
                Summary: $"SFC /scannow did not complete cleanly (exit code {exitCode}).",
                Details: [string.IsNullOrWhiteSpace(text) ? $"SFC exited with code {exitCode}." : Truncate(text, 400)]);
        }

        // Conflicting clean vs repair/corruption statements -> conservative Inconclusive.
        if (clean && (unableToFixSome || repaired))
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Inconclusive,
                RestartRecommended: false,
                Summary: "SFC /scannow output contained conflicting clean and corruption/repair statements.",
                Details: ["Review the captured command output excerpt or C:\\Windows\\Logs\\CBS\\CBS.log directly."]);
        }

        if (unableToFixSome)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.PartiallyCompleted,
                RestartRecommended: true,
                Summary: "SFC /scannow found corrupted system files but could not repair all of them.",
                Details:
                [
                    "Run DISM /RestoreHealth to repair the underlying component store, restart manually if pending, and re-run SFC /scannow.",
                    "Detailed file-level logs are recorded in C:\\Windows\\Logs\\CBS\\CBS.log."
                ]);
        }

        if (repaired)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Completed,
                RestartRecommended: true,
                Summary: "SFC /scannow found corrupted system files and successfully repaired them.",
                Details:
                [
                    "Protected Windows system files were restored. A manual system restart is recommended to ensure all repaired binaries are loaded cleanly.",
                    "Detailed logs are stored in C:\\Windows\\Logs\\CBS\\CBS.log."
                ]);
        }

        if (clean)
        {
            return new ClassifiedMaintenanceOutput(
                MaintenanceOperationStatus.Completed,
                RestartRecommended: false,
                Summary: "SFC /scannow completed: Windows Resource Protection did not find any integrity violations.",
                Details: ["No corrupted protected system files were detected and no replacements were necessary."]);
        }

        return new ClassifiedMaintenanceOutput(
            MaintenanceOperationStatus.Inconclusive,
            RestartRecommended: false,
            Summary: "SFC /scannow exited with code 0, but localized output could not be conclusively classified.",
            Details: ["Review the captured command output excerpt or C:\\Windows\\Logs\\CBS\\CBS.log directly."]);
    }

    private static string Combine(string? a, string? b)
    {
        string na = DiagnosticOutputClassifier.NormalizeConsoleOutput(a);
        string nb = DiagnosticOutputClassifier.NormalizeConsoleOutput(b);
        if (string.IsNullOrEmpty(na)) return nb;
        if (string.IsNullOrEmpty(nb)) return na;
        return na + "\n" + nb;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";

    [GeneratedRegex(@"(\d{1,3}(?:[.,]\d)?)\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressPercentRegex();
}
