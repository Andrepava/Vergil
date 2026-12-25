using System.Globalization;
using System.Text.RegularExpressions;
using Vergil.Core.Diagnostics;

namespace Vergil.Core.Security;

public sealed record ParsedWinGetUpgradeTable(
    bool HeaderRecognized,
    bool ExplicitNoUpdatesFound,
    IReadOnlyList<WinGetAvailableUpdate> Updates,
    int UnknownVersionCount,
    int PinnedCount);

public sealed record ParsedInstalledPackageQuery(
    bool HeaderRecognized,
    bool PackageFound,
    string? ObservedVersion,
    string? ObservedSource,
    bool IsAmbiguous,
    string? AmbiguityReason = null);

public enum WindowsRestartDisposition { None, Deferred, Prerequisite, Initiated }

public sealed record ClassifiedWinGetInstallOutcome(
    SecurityOperationStatus Status,
    WindowsRestartDisposition Restart,
    string Summary,
    IReadOnlyList<string> Details,
    bool InstallerBusy = false)
{
    public bool RestartRequired => Restart != WindowsRestartDisposition.None;

    // Applies only after verified termination and a durable terminal transition.
    public bool AllowsNextPackage => !InstallerBusy &&
        Restart is WindowsRestartDisposition.None or WindowsRestartDisposition.Deferred;
}

/// <summary>
/// Locale-aware, conservative parser and exit-code classifier for Windows Package Manager (winget.exe)
/// and Microsoft Defender (Update-MpSignature / Start-MpScan -ScanType QuickScan).
/// Never classifies ambiguous or unrecognized output as Completed.
/// </summary>
public static partial class WinGetOutputParser
{
    // Documented Windows Package Manager (AppInstallerErrors.h) & Windows Installer exit codes
    public const int ExitUpdateNotApplicable = unchecked((int)0x8A15002B);
    public const int ExitRebootRequiredForInstall = unchecked((int)0x8A15010A);
    public const int ExitRebootRequiredToFinish = unchecked((int)0x8A150109);
    public const int ExitNoApplicationsFound = unchecked((int)0x8A150014);
    public const int ExitPackageInUse = unchecked((int)0x8A150101);
    public const int ExitInstallInProgress = unchecked((int)0x8A150102);
    public const int ExitSourceAgreementsNotAccepted = unchecked((int)0x8A150046);
    public const int ExitPackagePinned = unchecked((int)0x8A150068);
    public const int ExitRebootInitiated = unchecked((int)0x8A15010B);
    public const int ExitInstallerCancelled = unchecked((int)0x8A15010C);
    public const int ExitMsiUserExit = 1602;
    public const int ExitMsiRebootInitiated = 1641;
    public const int ExitMsiRebootRequired = 3010;

    public static WinGetOutcomeReason? OutcomeReason(SecurityOperationStatus? status, int? code) =>
        (status, code) switch
        {
            (SecurityOperationStatus.Failed, unchecked((int)0x8A150010)) => WinGetOutcomeReason.NoInstaller,
            (SecurityOperationStatus.Failed, unchecked((int)0x8A150011)) => WinGetOutcomeReason.Integrity,
            (SecurityOperationStatus.Failed, ExitPackageInUse or unchecked((int)0x80070020)) => WinGetOutcomeReason.InUse,
            (SecurityOperationStatus.Failed, ExitInstallInProgress or 1618) => WinGetOutcomeReason.Busy,
            (SecurityOperationStatus.Failed, ExitSourceAgreementsNotAccepted) => WinGetOutcomeReason.Agreements,
            (SecurityOperationStatus.Skipped, ExitUpdateNotApplicable) => WinGetOutcomeReason.NotApplicable,
            (SecurityOperationStatus.Skipped, ExitPackagePinned) => WinGetOutcomeReason.Pinned,
            (SecurityOperationStatus.Skipped, ExitInstallerCancelled or ExitMsiUserExit) => WinGetOutcomeReason.Cancelled,
            _ => null
        };

    public static string CleanTerminalOutput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string noAnsi = AnsiEscapeRegex().Replace(raw, string.Empty);
        var lines = noAnsi.Split('\n');
        var cleaned = new List<string>(lines.Length);
        foreach (string line in lines)
        {
            // Strip Windows CRLF trailing \r first, then keep final segment after any mid-line spinner \r overwrites.
            string segment = line.TrimEnd('\r');
            int lastCr = segment.LastIndexOf('\r');
            if (lastCr >= 0)
            {
                segment = segment[(lastCr + 1)..];
            }
            string trimmedEnd = segment.TrimEnd();
            if (!string.IsNullOrWhiteSpace(trimmedEnd))
            {
                cleaned.Add(trimmedEnd);
            }
        }
        return string.Join("\n", cleaned);
    }

    public static IReadOnlyList<string> ParseSourceList(string? rawOutput)
    {
        string cleaned = CleanTerminalOutput(rawOutput);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return Array.Empty<string>();
        }

        string[] lines = cleaned.Split('\n');
        int sepIdx = Array.FindIndex(lines, IsSeparatorRuleLine);
        if (sepIdx < 1)
        {
            return Array.Empty<string>();
        }

        var sources = new List<string>();
        for (int i = sepIdx + 1; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            string firstToken = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (!string.IsNullOrWhiteSpace(firstToken))
            {
                sources.Add(firstToken);
            }
        }
        return sources;
    }

    public static ParsedWinGetUpgradeTable ParseUpgradeList(string? rawOutput)
    {
        string cleaned = CleanTerminalOutput(rawOutput);
        string lower = cleaned.ToLowerInvariant();

        bool explicitNoUpdates =
            lower.Contains("no installed package found matching input criteria", StringComparison.Ordinal)
            || lower.Contains("no applicable upgrade found", StringComparison.Ordinal)
            || lower.Contains("no available upgrade found", StringComparison.Ordinal)
            || lower.Contains("nessun pacchetto installato trovato", StringComparison.Ordinal)
            || lower.Contains("nessun aggiornamento applicabile", StringComparison.Ordinal)
            || lower.Contains("nessun aggiornamento disponibile", StringComparison.Ordinal)
            || lower.Contains("kein installiertes paket gefunden", StringComparison.Ordinal)
            || lower.Contains("aucun package installé", StringComparison.Ordinal)
            || lower.Contains("no se encontró ningún paquete instalado", StringComparison.Ordinal);

        int unknownCount = ExtractLeadingCount(cleaned, "unknown", "non possono essere determinati", "unbekannt", "inconnue", "desconocido");
        int pinnedCount = ExtractLeadingCount(cleaned, "pin", "bloccati", "angeheftet", "épinglé", "anclado");

        string[] lines = cleaned.Split('\n');
        int sepIdx = Array.FindIndex(lines, IsSeparatorRuleLine);
        if (sepIdx < 1)
        {
            return new ParsedWinGetUpgradeTable(false, explicitNoUpdates, Array.Empty<WinGetAvailableUpdate>(), unknownCount, pinnedCount);
        }

        string header = lines[sepIdx - 1];
        if (!TryLocateFiveColumns(header, out int[] starts))
        {
            return new ParsedWinGetUpgradeTable(false, explicitNoUpdates, Array.Empty<WinGetAvailableUpdate>(), unknownCount, pinnedCount);
        }

        var updates = new List<WinGetAvailableUpdate>();
        for (int i = sepIdx + 1; i < lines.Length; i++)
        {
            string row = lines[i];
            if (string.IsNullOrWhiteSpace(row) || row.Length <= starts[3])
            {
                break; // Footer summary line reached (e.g., "19 aggiornamenti disponibili.")
            }

            // Detect localized footer lines that start with a count like "19 upgrades available." or "3 pacchetti..."
            if (StartsWithFooterCount(row))
            {
                break;
            }

            string name = SliceColumn(row, starts[0], starts[1]);
            string id = SliceColumn(row, starts[1], starts[2]);
            string installed = SliceColumn(row, starts[2], starts[3]);
            string available = SliceColumn(row, starts[3], starts[4]);
            string source = SliceColumn(row, starts[4], row.Length);

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            bool ambiguous = false;
            string? reason = null;

            if (!SecurityUpdateValidator.IsValidPackageId(id))
            {
                ambiguous = true;
                reason = id.Contains('\u2026')
                    ? "Package ID was truncated in WinGet output and cannot be safely targeted."
                    : $"Package ID '{id}' failed strict identifier validation.";
            }
            else if (!SecurityUpdateValidator.IsValidTargetVersion(available))
            {
                ambiguous = true;
                reason = available.Contains('\u2026')
                    ? "Available version was truncated in WinGet output."
                    : $"Available version '{available}' is ambiguous or unknown.";
            }
            else if (!SecurityUpdateValidator.IsApprovedSource(source))
            {
                ambiguous = true;
                reason = $"Source '{source}' is outside VERGIL's approved sources (winget, msstore).";
            }

            updates.Add(new WinGetAvailableUpdate(
                Name: name,
                PackageId: id,
                InstalledVersion: string.IsNullOrWhiteSpace(installed) ? "Unknown" : installed,
                AvailableVersion: available,
                Source: source,
                IsAmbiguous: ambiguous,
                AmbiguityReason: reason));
        }

        return new ParsedWinGetUpgradeTable(true, explicitNoUpdates, updates, unknownCount, pinnedCount);
    }

    /// <summary>
    /// Parses read-only `winget list --id &lt;packageId&gt; --exact --source &lt;source&gt; --disable-interactivity`
    /// output to obtain fresh observed installed-version evidence (V-10).
    /// Supports both 4-column (Name, Id, Version, Source) and 5-column (Name, Id, Version, Available, Source)
    /// WinGet tables across Windows locales, and rejects truncated or unknown versions conservatively.
    /// </summary>
    public static ParsedInstalledPackageQuery ParseInstalledPackageList(
        string? rawOutput,
        string expectedPackageId,
        string? expectedSource = null)
    {
        if (string.IsNullOrWhiteSpace(expectedPackageId))
        {
            return new ParsedInstalledPackageQuery(false, false, null, null, true, "Expected package ID was empty.");
        }

        string cleaned = CleanTerminalOutput(rawOutput);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new ParsedInstalledPackageQuery(false, false, null, null, false, "WinGet list output was empty.");
        }

        string lower = cleaned.ToLowerInvariant();
        if (lower.Contains("no installed package found matching input criteria", StringComparison.Ordinal)
            || lower.Contains("nessun pacchetto installato trovato", StringComparison.Ordinal)
            || lower.Contains("kein installiertes paket gefunden", StringComparison.Ordinal)
            || lower.Contains("aucun package installé", StringComparison.Ordinal)
            || lower.Contains("no se encontró ningún paquete instalado", StringComparison.Ordinal))
        {
            return new ParsedInstalledPackageQuery(true, false, null, null, false, "Package not currently reported as installed.");
        }

        string[] lines = cleaned.Split('\n');
        int sepIdx = Array.FindIndex(lines, IsSeparatorRuleLine);
        if (sepIdx < 1)
        {
            return new ParsedInstalledPackageQuery(false, false, null, null, false, "Unable to recognize WinGet list table header.");
        }

        string header = lines[sepIdx - 1];
        MatchCollection headerTokens = ColumnHeaderTokenRegex().Matches(header);
        if (headerTokens.Count < 3)
        {
            return new ParsedInstalledPackageQuery(false, false, null, null, false, "WinGet list header has fewer than 3 columns.");
        }

        int colCount = Math.Min(headerTokens.Count, 5);
        int[] starts = new int[colCount];
        for (int c = 0; c < colCount; c++)
        {
            starts[c] = headerTokens[c].Index;
        }

        var matches = new List<(string Version, string Source)>();
        for (int i = sepIdx + 1; i < lines.Length; i++)
        {
            string row = lines[i];
            if (string.IsNullOrWhiteSpace(row) || StartsWithFooterCount(row) || row.Length <= starts[2])
            {
                break;
            }

            string id = SliceColumn(row, starts[1], starts[2]);
            if (!id.Equals(expectedPackageId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string version = colCount >= 4
                ? SliceColumn(row, starts[2], starts[3])
                : SliceColumn(row, starts[2], row.Length);

            string source = colCount switch
            {
                >= 5 => SliceColumn(row, starts[4], row.Length),
                4 => SliceColumn(row, starts[3], row.Length),
                _ => string.Empty
            };

            if (!string.IsNullOrWhiteSpace(expectedSource)
                && !string.IsNullOrWhiteSpace(source)
                && !source.Equals(expectedSource.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches.Add((version, source));
        }

        if (matches.Count == 0)
        {
            return new ParsedInstalledPackageQuery(true, false, null, null, false, $"Package '{expectedPackageId}' was not found in WinGet list output.");
        }

        if (matches.Count > 1)
        {
            return new ParsedInstalledPackageQuery(true, true, null, null, true, $"Multiple rows matched '{expectedPackageId}' in WinGet list output.");
        }

        string observed = matches[0].Version.Trim();
        string observedSource = matches[0].Source.Trim();

        if (string.IsNullOrWhiteSpace(observed)
            || observed.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || observed.Contains('\u2026')
            || observed.StartsWith('<')
            || observed.StartsWith('>'))
        {
            return new ParsedInstalledPackageQuery(
                true,
                true,
                null,
                string.IsNullOrWhiteSpace(observedSource) ? null : observedSource,
                true,
                $"Observed installed version '{observed}' for '{expectedPackageId}' is unknown or truncated.");
        }

        return new ParsedInstalledPackageQuery(
            true,
            true,
            observed,
            string.IsNullOrWhiteSpace(observedSource) ? null : observedSource,
            false,
            null);
    }

    public static WindowsRestartDisposition RestartFromExitCode(int? exitCode) => exitCode switch
    {
        ExitRebootInitiated or ExitMsiRebootInitiated => WindowsRestartDisposition.Initiated,
        ExitRebootRequiredForInstall => WindowsRestartDisposition.Prerequisite,
        ExitRebootRequiredToFinish or ExitMsiRebootRequired => WindowsRestartDisposition.Deferred,
        _ => WindowsRestartDisposition.None
    };

    public static ClassifiedWinGetInstallOutcome ClassifyWinGetUpgradeResult(
        string packageId,
        string targetVersion,
        int exitCode,
        string? rawStdOut,
        string? rawStdErr)
    {
        string text = CleanTerminalOutput(Combine(rawStdOut, rawStdErr));
        string lower = text.ToLowerInvariant();

        // Microsoft winget-cli returnCodes.md and Windows Installer error-codes:
        // 1641 has initiated a restart, whereas 3010 allows a manual restart later.
        var restart = RestartFromExitCode(exitCode);
        string[] statements = lower.Replace('’', '\'').Split(['\n', '.'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (restart == WindowsRestartDisposition.Initiated
            || (exitCode == 0 && statements.Any(line => line is "your pc will restart to finish installation"
                or "windows restart initiated" or "riavvio di windows avviato")))
        {
            return new(SecurityOperationStatus.RestartRequired, WindowsRestartDisposition.Initiated,
                $"{packageId} initiated a Windows restart.", ["Further installations have been stopped."]);
        }

        if (restart == WindowsRestartDisposition.Prerequisite
            || (exitCode == 0 && statements.Any(line => line is "restart your pc then try again"
                or "restart windows before installation" or "riavviare windows prima dell'installazione")))
        {
            return new(SecurityOperationStatus.Failed, WindowsRestartDisposition.Prerequisite, $"{packageId} requires a restart before installation can proceed.",
                ["Restart Windows manually before retrying this update."]);
        }

        string? failure = unchecked((uint)exitCode) switch
        {
            0x8A150039 => "The REST source returned invalid data.",
            0x8A15003A or 0x8A15010F or 0x8A15001B or 0x8A15001C => "Installation was blocked by policy.",
            0x8A150011 => "Installer integrity verification failed (hash mismatch).",
            _ => null
        };
        if (failure is not null)
        {
            return new(SecurityOperationStatus.Failed, WindowsRestartDisposition.None, $"{packageId}: {failure}", [$"WinGet exit code: 0x{exitCode:X8}"]);
        }

        if (restart == WindowsRestartDisposition.Deferred)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.RestartRequired,
                Restart: WindowsRestartDisposition.Deferred,
                Summary: $"{packageId} ({targetVersion}) requires a restart to finish installation.",
                Details: ["Restart Windows manually when convenient (VERGIL never restarts automatically)."]);
        }

        if (exitCode is ExitUpdateNotApplicable)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Skipped,
                Restart: WindowsRestartDisposition.None,
                Summary: $"{packageId} has no applicable upgrade for this installation.",
                Details: [$"WinGet exit code: 0x{unchecked((uint)exitCode):X8}"]);
        }

        if (exitCode is ExitPackagePinned)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Skipped,
                Restart: WindowsRestartDisposition.None,
                Summary: $"{packageId} was skipped because it is pinned by WinGet policy.",
                Details: ["VERGIL strictly respects WinGet package pins and never forces pinned upgrades."]);
        }

        if (exitCode is ExitInstallerCancelled or ExitMsiUserExit)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Skipped,
                Restart: WindowsRestartDisposition.None,
                Summary: $"Upgrade of {packageId} was cancelled by the user or installer prompt.",
                Details: [$"Exit code: {exitCode}"]);
        }

        if (exitCode == ExitPackageInUse)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Failed,
                Restart: WindowsRestartDisposition.None,
                Summary: $"Unable to upgrade {packageId} because the application is currently in use.",
                Details: ["Close the running application manually and retry the update."]);
        }

        if (exitCode is ExitInstallInProgress or 1618
            || (exitCode == 0 && statements.Any(line => line is "another installation is already in progress"
                or "è già in corso un'altra installazione")))
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Failed,
                Restart: WindowsRestartDisposition.None,
                Summary: $"Unable to upgrade {packageId} because another Windows installation is currently in progress.",
                Details: ["Wait for the other installer to finish, then retry."], InstallerBusy: true);
        }

        if (exitCode == ExitSourceAgreementsNotAccepted)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Failed,
                Restart: WindowsRestartDisposition.None,
                Summary: $"WinGet source agreements have not been accepted for {packageId}.",
                Details: ["VERGIL never accepts license or source agreements automatically. Accept source agreements interactively in WinGet first."]);
        }

        if (exitCode != 0)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Failed,
                Restart: WindowsRestartDisposition.None,
                Summary: $"WinGet reported an unsuccessful upgrade of {packageId} (exit code 0x{unchecked((uint)exitCode):X8}).",
                Details: [string.IsNullOrWhiteSpace(text) ? $"WinGet exited with code {exitCode}." : Truncate(text, 400)]);
        }

        // Exit code == 0: conservatively verify positive installation confirmation across locales.
        // Match affirmative system instructions as whole statements. Application
        // restarts, negations and unspecified restart mentions are insufficient.
        bool explicitRestartMention = statements.Any(line => line is
            "restart your pc to finish installation" or "restart windows to finish installation"
            or "a windows restart is required" or "a system reboot is required"
            or "you must restart your computer to complete the installation"
            or "restart your computer to complete the installation" or "windows restart required"
            or "riavviare il pc per completare l'installazione" or "riavviare windows per completare l'installazione"
            or "è necessario riavviare windows");
        bool explicitInstalled = statements.Any(line => line is
            "successfully installed" or "installazione riuscita" or "installato correttamente"
            or "installazione completata" or "erfolgreich installiert" or "installé avec succès" or "instalado correctamente");

        bool explicitAlreadyInstalled =
            lower.Contains("no available upgrade found", StringComparison.Ordinal)
            || lower.Contains("already installed", StringComparison.Ordinal)
            || lower.Contains("già installato", StringComparison.Ordinal)
            || lower.Contains("nessun aggiornamento disponibile", StringComparison.Ordinal);

        if (explicitAlreadyInstalled)
        {
            return new ClassifiedWinGetInstallOutcome(
                SecurityOperationStatus.Skipped,
                Restart: WindowsRestartDisposition.None,
                Summary: $"{packageId} is already at version {targetVersion} or has no available upgrade.",
                Details: ["No installation was required."]);
        }

        if (explicitInstalled)
        {
            return new ClassifiedWinGetInstallOutcome(
                explicitRestartMention ? SecurityOperationStatus.RestartRequired : SecurityOperationStatus.Completed,
                Restart: explicitRestartMention ? WindowsRestartDisposition.Deferred : WindowsRestartDisposition.None,
                Summary: explicitRestartMention
                    ? $"{packageId} ({targetVersion}) requires a Windows restart to finish installation."
                    : $"{packageId} ({targetVersion}) installed successfully.",
                Details: [explicitRestartMention ? "Restart Windows manually when ready." : "Verified WinGet installation confirmation."]);
        }

        // Conservative: exit code 0 with unrecognized localized output -> Inconclusive (never falsely Completed!)
        return new ClassifiedWinGetInstallOutcome(
            SecurityOperationStatus.Inconclusive,
            Restart: WindowsRestartDisposition.None,
            Summary: $"WinGet exited with code 0 for {packageId}, but localized output did not conclusively confirm installation.",
            Details: ["Refresh available updates and inspect the captured WinGet output excerpt to verify the installed version."]);
    }

    public static (SecurityOperationStatus Status, string Summary, IReadOnlyList<string> Details) ClassifyDefenderCommandResult(
        string operationLabel,
        int exitCode,
        string? rawStdOut,
        string? rawStdErr,
        bool isAccessDenied)
    {
        string text = DiagnosticOutputClassifier.NormalizeConsoleOutput(Combine(rawStdOut, rawStdErr));
        if (isAccessDenied)
        {
            return (
                SecurityOperationStatus.Unavailable,
                $"{operationLabel} was denied access.",
                [string.IsNullOrWhiteSpace(text) ? "Refresh Defender status and review access or organization policy before retrying." : Truncate(text, 400)]);
        }

        if (exitCode != 0)
        {
            return (
                SecurityOperationStatus.Failed,
                $"{operationLabel} failed with exit code {exitCode}.",
                [string.IsNullOrWhiteSpace(text) ? $"Process exited with code {exitCode}." : Truncate(text, 400)]);
        }

        // Update-MpSignature and Start-MpScan -ScanType QuickScan normally emit empty stdout on success with exit code 0.
        string lower = text.ToLowerInvariant();
        if (lower.Contains("exception", StringComparison.Ordinal)
            || lower.Contains("access denied", StringComparison.Ordinal)
            || lower.Contains("accesso negato", StringComparison.Ordinal)
            || lower.Contains("error", StringComparison.Ordinal) && !lower.Contains("0 error", StringComparison.Ordinal))
        {
            return (
                SecurityOperationStatus.Inconclusive,
                $"{operationLabel} exited with code 0, but diagnostic output contained warnings or error text.",
                [Truncate(text, 400)]);
        }

        return (
            SecurityOperationStatus.Completed,
            $"{operationLabel} completed cleanly.",
            ["Microsoft Defender status has been refreshed to reflect the latest signatures and scan timestamps."]);
    }

    public static bool LooksLikeAccessDenied(int exitCode, string? stdOut, string? stdErr)
    {
        string lower = Combine(stdOut, stdErr).ToLowerInvariant();
        return exitCode is 5 or unchecked((int)0x80070005) or unchecked((int)0x80041003)
            || lower.Contains("0x80041003", StringComparison.Ordinal)
            || lower.Contains("0x80070005", StringComparison.Ordinal)
            || lower.Contains("access denied", StringComparison.Ordinal)
            || lower.Contains("access is denied", StringComparison.Ordinal)
            || lower.Contains("accesso negato", StringComparison.Ordinal)
            || lower.Contains("permissiondenied", StringComparison.Ordinal);
    }

    private static bool IsSeparatorRuleLine(string line)
    {
        string t = line.Trim();
        return t.Length >= 20 && t.All(c => c == '-');
    }

    private static bool TryLocateFiveColumns(string headerLine, out int[] starts)
    {
        starts = Array.Empty<int>();
        MatchCollection matches = ColumnHeaderTokenRegex().Matches(headerLine);
        if (matches.Count < 5)
        {
            return false;
        }

        // Expect 5 column headers: Name, Id, Version, Available, Source (any Windows locale)
        starts = [matches[0].Index, matches[1].Index, matches[2].Index, matches[3].Index, matches[4].Index];
        return true;
    }

    private static string SliceColumn(string row, int start, int endExclusive)
    {
        if (start >= row.Length) return string.Empty;
        int len = Math.Min(endExclusive, row.Length) - start;
        if (len <= 0) return string.Empty;
        return row.Substring(start, len).Trim();
    }

    private static bool StartsWithFooterCount(string row)
    {
        string trimmed = row.TrimStart();
        if (trimmed.Length == 0 || !char.IsDigit(trimmed[0])) return false;
        // Real footer lines have a number followed by a space and descriptive text (no 5-column spacing)
        return FooterLineRegex().IsMatch(trimmed);
    }

    private static int ExtractLeadingCount(string text, params string[] keywords)
    {
        foreach (string line in text.Split('\n'))
        {
            string lower = line.ToLowerInvariant();
            if (keywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
            {
                Match m = LeadingIntegerRegex().Match(line.Trim());
                if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                {
                    return n;
                }
            }
        }
        return 0;
    }

    private static string Combine(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return a ?? string.Empty;
        if (string.IsNullOrWhiteSpace(a)) return b;
        return a.TrimEnd() + "\n" + b.TrimStart();
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnHeaderTokenRegex();

    [GeneratedRegex(@"^\d+\s+(?:upgrade|upgrades|aggiornament|pacchett|package|paket|paquet|actualizaci)", RegexOptions.IgnoreCase)]
    private static partial Regex FooterLineRegex();

    [GeneratedRegex(@"^(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingIntegerRegex();
}
