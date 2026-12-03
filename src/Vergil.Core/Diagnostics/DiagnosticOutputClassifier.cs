using System.Text.RegularExpressions;

namespace Vergil.Core.Diagnostics;

public sealed record ClassifiedDiagnosticOutput(
    DiagnosticCheckStatus Status,
    string Summary,
    IReadOnlyList<DiagnosticFinding> Findings);

/// <summary>
/// Locale-aware, conservative classifier for Windows diagnostic tools (SFC, DISM, CHKDSK, fsutil).
/// Never falsely classifies unrecognized or ambiguous localized output as Passed — returns Inconclusive instead.
/// </summary>
public static partial class DiagnosticOutputClassifier
{
    public static string NormalizeConsoleOutput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // sfc.exe emits UTF-16LE bytes (interleaved NUL chars when read as UTF-8/OEM); strip NULs cleanly.
        string cleaned = raw.Replace("\0", string.Empty, StringComparison.Ordinal);
        return cleaned.Trim();
    }

    public static ClassifiedDiagnosticOutput ClassifySfcVerifyOnly(int exitCode, string? rawStdOut, string? rawStdErr)
    {
        string text = Combine(rawStdOut, rawStdErr);
        string lower = text.ToLowerInvariant();

        // V-23: Mutually exclusive localized clean vs violation matchers.
        // Crucially, negated clean phrases (e.g., German "keine Integritätsverletzungen gefunden")
        // MUST NEVER trigger positive violation matching.
        bool explicitClean =
            lower.Contains("did not find any integrity violations", StringComparison.Ordinal) // en-US
            || lower.Contains("nessuna violazione di integrit", StringComparison.Ordinal) // it-IT
            || lower.Contains("keine integritätsverletzungen gefunden", StringComparison.Ordinal) // de-DE
            || lower.Contains("n'a trouvé aucune violation d'intégrité", StringComparison.Ordinal) // fr-FR
            || lower.Contains("aucune violation d'intégrité", StringComparison.Ordinal) // fr-FR variant
            || lower.Contains("no encontró ninguna infracción de integridad", StringComparison.Ordinal) // es-ES
            || lower.Contains("não encontrou nenhuma violação de integridade", StringComparison.Ordinal); // pt-BR/PT

        bool explicitViolations =
            lower.Contains("found integrity violations", StringComparison.Ordinal) // en-US
            || lower.Contains("found corrupt files", StringComparison.Ordinal) // en-US variant
            || SfcItalianViolationRegex().IsMatch(lower) // it-IT (excludes "nessuna violazione")
            || SfcGermanViolationRegex().IsMatch(lower) // de-DE (excludes "keine Integritätsverletzungen gefunden")
            || SfcFrenchViolationRegex().IsMatch(lower) // fr-FR (excludes "aucune violation")
            || SfcSpanishViolationRegex().IsMatch(lower) // es-ES (excludes "ninguna infracción")
            || SfcPortugueseViolationRegex().IsMatch(lower); // pt (excludes "nenhuma violação")

        bool couldNotPerform =
            lower.Contains("could not perform the requested operation", StringComparison.Ordinal)
            || lower.Contains("impossibile eseguire l'operazione richiesta", StringComparison.Ordinal)
            || lower.Contains("konnte den angeforderten vorgang nicht ausführen", StringComparison.Ordinal)
            || lower.Contains("n'a pas pu exécuter l'opération demandée", StringComparison.Ordinal)
            || lower.Contains("no pudo realizar la operación solicitada", StringComparison.Ordinal)
            || lower.Contains("não pôde executar a operação solicitada", StringComparison.Ordinal)
            || lower.Contains("must be an administrator", StringComparison.Ordinal)
            || (lower.Contains("amministratore", StringComparison.Ordinal) && lower.Contains("console", StringComparison.Ordinal))
            || (lower.Contains("administrator", StringComparison.Ordinal) && lower.Contains("konsole", StringComparison.Ordinal));

        // 1. Explicit failure precedence: operational errors or nonzero exit codes never classify as Passed.
        if (couldNotPerform || exitCode != 0)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Failed,
                $"SFC /verifyonly did not complete cleanly (exit code {exitCode}).",
                [
                    new DiagnosticFinding(
                        "SFC verification failed",
                        string.IsNullOrWhiteSpace(text) ? $"Process exited with code {exitCode}." : Truncate(text, 400),
                        "Error",
                        "Verify no pending restart or other Windows servicing operation is blocking CBS, then retry.")
                ]);
        }

        // 2. Conflicting signals (both clean and violation phrases present in output) -> conservative Inconclusive.
        if (explicitClean && explicitViolations)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Inconclusive,
                "SFC /verifyonly output contained conflicting clean and integrity-violation statements.",
                [
                    new DiagnosticFinding(
                        "Conflicting SFC output detected",
                        "Captured output matched both clean and integrity-violation patterns. Review the captured output or C:\\Windows\\Logs\\CBS\\CBS.log directly.",
                        "Warning")
                ]);
        }

        // 3. Confirmed integrity violations.
        if (explicitViolations)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.FindingsDetected,
                "Windows Resource Protection detected system file integrity violations (read-only verification).",
                [
                    new DiagnosticFinding(
                        "System file integrity violations found",
                        "SFC /verifyonly reported integrity violations in protected Windows files. Review C:\\Windows\\Logs\\CBS\\CBS.log for details.",
                        "Warning",
                        "Run DISM /ScanHealth first, then consider a user-initiated repair workflow when ready. VERGIL never runs automatic repairs.")
                ]);
        }

        // 4. Confirmed clean result (exit code 0 + recognized clean phrase + no violations/errors).
        if (explicitClean)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Passed,
                "Windows Resource Protection did not find any integrity violations.",
                [
                    new DiagnosticFinding(
                        "Protected system files verified",
                        "SFC /verifyonly completed with exit code 0 and confirmed no integrity violations.",
                        "Info")
                ]);
        }

        // 5. Conservative handling of unknown or unrecognized localized output: exit code 0 alone is never Passed.
        return new ClassifiedDiagnosticOutput(
            DiagnosticCheckStatus.Inconclusive,
            "SFC /verifyonly exited with code 0, but localized output could not be conclusively matched as clean.",
            [
                new DiagnosticFinding(
                    "Inconclusive localized SFC output",
                    "Review the captured command output excerpt or C:\\Windows\\Logs\\CBS\\CBS.log directly to confirm results.",
                    "Warning")
            ]);
    }

    public static ClassifiedDiagnosticOutput ClassifyDismHealthCheck(bool isDeepScan, int exitCode, string? rawStdOut, string? rawStdErr)
    {
        string opLabel = isDeepScan ? "DISM /ScanHealth" : "DISM /CheckHealth";
        string text = Combine(rawStdOut, rawStdErr);
        string lower = text.ToLowerInvariant();

        bool explicitClean =
            lower.Contains("no component store corruption detected", StringComparison.Ordinal)
            || lower.Contains("nessun danneggiamento dell'archivio componenti rilevato", StringComparison.Ordinal)
            || lower.Contains("nessun danneggiamento dell'archivio dei componenti rilevato", StringComparison.Ordinal)
            || lower.Contains("es wurde keine komponentenspeicherbeschädigung erkannt", StringComparison.Ordinal)
            || lower.Contains("aucun endommagement du magasin de composants n'a été détecté", StringComparison.Ordinal)
            || lower.Contains("no se detectaron daños en el almacén de componentes", StringComparison.Ordinal);

        bool explicitRepairable =
            lower.Contains("component store is repairable", StringComparison.Ordinal)
            || lower.Contains("archivio componenti è ripristinabile", StringComparison.Ordinal)
            || lower.Contains("archivio componenti e ripristinabile", StringComparison.Ordinal)
            || lower.Contains("archivio dei componenti è ripristinabile", StringComparison.Ordinal)
            || lower.Contains("archivio dei componenti e ripristinabile", StringComparison.Ordinal)
            || lower.Contains("komponentenspeicher kann repariert werden", StringComparison.Ordinal)
            || lower.Contains("magasin de composants est réparable", StringComparison.Ordinal)
            || lower.Contains("almacén de componentes se puede reparar", StringComparison.Ordinal);

        bool explicitUnrepairable =
            lower.Contains("not repairable", StringComparison.Ordinal)
            || lower.Contains("non è ripristinabile", StringComparison.Ordinal)
            || lower.Contains("component store corruption", StringComparison.Ordinal) && !explicitClean;

        if (explicitRepairable || explicitUnrepairable)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.FindingsDetected,
                $"{opLabel} detected Windows component store corruption (read-only check).",
                [
                    new DiagnosticFinding(
                        explicitUnrepairable ? "Component store corruption detected" : "Component store is repairable",
                        $"{opLabel} reported image health findings. No repairs were executed.",
                        "Warning",
                        "Review the DISM output excerpt and consider a user-confirmed DISM RestoreHealth operation in Maintenance once available.")
                ]);
        }

        if (exitCode != 0)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Failed,
                $"{opLabel} exited with error code {exitCode}.",
                [
                    new DiagnosticFinding(
                        $"{opLabel} failed",
                        string.IsNullOrWhiteSpace(text) ? $"DISM exited with code {exitCode}." : Truncate(text, 400),
                        "Error",
                        "Ensure Windows Update / TrustedInstaller servicing is not busy and check C:\\Windows\\Logs\\DISM\\dism.log.")
                ]);
        }

        if (explicitClean)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Passed,
                $"{opLabel} detected no component store corruption.",
                [
                    new DiagnosticFinding(
                        "Windows image health verified",
                        $"{opLabel} completed with exit code 0 and confirmed no component store corruption.",
                        "Info")
                ]);
        }

        return new ClassifiedDiagnosticOutput(
            DiagnosticCheckStatus.Inconclusive,
            $"{opLabel} exited with code 0, but localized output could not be conclusively verified as clean.",
            [
                new DiagnosticFinding(
                    $"Inconclusive localized {opLabel} output",
                    "Inspect the captured command output excerpt directly to confirm the component store state.",
                    "Warning")
            ]);
    }

    public static ClassifiedDiagnosticOutput ClassifyDismAnalyzeComponentStore(int exitCode, string? rawStdOut, string? rawStdErr)
    {
        string text = Combine(rawStdOut, rawStdErr);
        string lower = text.ToLowerInvariant();

        if (exitCode != 0)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Failed,
                $"DISM /AnalyzeComponentStore exited with error code {exitCode}.",
                [
                    new DiagnosticFinding(
                        "Component store analysis failed",
                        string.IsNullOrWhiteSpace(text) ? $"DISM exited with code {exitCode}." : Truncate(text, 400),
                        "Error")
                ]);
        }

        bool cleanupRecommendedYes =
            CleanupYesRegex().IsMatch(lower)
            || lower.Contains("pulizia dell'archivio componenti consigliata : s", StringComparison.Ordinal)
            || lower.Contains("pulizia archivio componenti consigliata : s", StringComparison.Ordinal);

        bool cleanupRecommendedNo =
            CleanupNoRegex().IsMatch(lower)
            || lower.Contains("pulizia dell'archivio componenti consigliata : no", StringComparison.Ordinal)
            || lower.Contains("pulizia archivio componenti consigliata : no", StringComparison.Ordinal);

        if (cleanupRecommendedYes)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.FindingsDetected,
                "DISM /AnalyzeComponentStore recommends component store cleanup (read-only analysis).",
                [
                    new DiagnosticFinding(
                        "Component store cleanup recommended",
                        "Windows reported reclaimable packages in WinSxS. VERGIL performed analysis only and did not modify the component store.",
                        "Info",
                        "Consider running user-confirmed DISM /StartComponentCleanup in a future Maintenance workflow (never /ResetBase automatically).")
                ]);
        }

        if (cleanupRecommendedNo)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Passed,
                "DISM /AnalyzeComponentStore completed: no component store cleanup is currently recommended.",
                [
                    new DiagnosticFinding(
                        "Component store within normal bounds",
                        "Windows reported that component store cleanup is not currently recommended.",
                        "Info")
                ]);
        }

        return new ClassifiedDiagnosticOutput(
            DiagnosticCheckStatus.Inconclusive,
            "DISM /AnalyzeComponentStore exited with code 0, but cleanup recommendation could not be conclusively parsed from localized output.",
            [
                new DiagnosticFinding(
                    "Inconclusive component store analysis output",
                    "Review the captured DISM output excerpt to inspect WinSxS size and cleanup recommendation.",
                    "Warning")
            ]);
    }

    public const string MiddleTruncationMarker = "\n...[middle output truncated to preserve final summary]...\n";

    /// <summary>
    /// Truncates long diagnostic output while preserving both the opening context (head)
    /// and the final summary section (tail) so conclusions at the end of CHKDSK/SFC/DISM are never lost.
    /// </summary>
    public static string TruncatePreservingHeadAndTail(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0 || text.Length <= maxChars)
        {
            return text ?? string.Empty;
        }

        if (maxChars <= MiddleTruncationMarker.Length + 32)
        {
            return text[^maxChars..];
        }

        int budget = maxChars - MiddleTruncationMarker.Length;
        int headChars = Math.Max(64, (int)(budget * 0.30));
        int tailChars = Math.Max(64, budget - headChars);
        if (headChars + tailChars > budget)
        {
            headChars = budget - tailChars;
        }

        return string.Concat(text.AsSpan(0, headChars), MiddleTruncationMarker, text.AsSpan(text.Length - tailChars));
    }

    public static ClassifiedDiagnosticOutput ClassifyChkdskReadOnly(string volumeDrive, int exitCode, string? rawStdOut, string? rawStdErr)
    {
        string text = Combine(rawStdOut, rawStdErr);
        string lower = text.ToLowerInvariant();

        const string activeVolumeCaveat =
            "Note: Read-only CHKDSK on a live mounted volume can report transient inconsistencies caused by active writes. VERGIL never runs repair, dismount, or reboot-scheduled CHKDSK flags.";

        const string backupAndFollowUpRecommendation =
            "Back up important data before running any offline Windows disk check. Repeat the read-only check when disk activity is idle, or open the volume's native Windows Properties -> Tools -> Error checking dialog to inspect the volume safely.";

        bool explicitErrorsFound =
            lower.Contains("windows found problems", StringComparison.Ordinal)
            || lower.Contains("found problems with the file system", StringComparison.Ordinal)
            || lower.Contains("found problems", StringComparison.Ordinal)
            || lower.Contains("errors found", StringComparison.Ordinal)
            || lower.Contains("errori trovati", StringComparison.Ordinal)
            || lower.Contains("rilevati problemi", StringComparison.Ordinal)
            || lower.Contains("problemi nel file system", StringComparison.Ordinal)
            || lower.Contains("cannot continue in read-only mode", StringComparison.Ordinal)
            || (lower.Contains("modalità di sola lettura", StringComparison.Ordinal) && lower.Contains("errori", StringComparison.Ordinal))
            || lower.Contains("non può continuare in modalità di sola lettura", StringComparison.Ordinal);

        bool explicitIncomplete =
            lower.Contains("cannot lock current drive", StringComparison.Ordinal)
            || lower.Contains("cannot open volume", StringComparison.Ordinal)
            || lower.Contains("volume is in use", StringComparison.Ordinal)
            || lower.Contains("insufficient disk space", StringComparison.Ordinal)
            || lower.Contains("unable to determine volume", StringComparison.Ordinal)
            || lower.Contains("cannot check", StringComparison.Ordinal)
            || lower.Contains("could not check", StringComparison.Ordinal)
            || lower.Contains("access denied", StringComparison.Ordinal)
            || lower.Contains("impossibile bloccare", StringComparison.Ordinal)
            || lower.Contains("impossibile aprire il volume", StringComparison.Ordinal)
            || lower.Contains("accesso negato", StringComparison.Ordinal)
            || lower.Contains("impossibile eseguire il controllo", StringComparison.Ordinal)
            || lower.Contains("controllo interrotto", StringComparison.Ordinal);

        bool explicitClean =
            lower.Contains("found no problems", StringComparison.Ordinal)
            || lower.Contains("no further action is required", StringComparison.Ordinal)
            || lower.Contains("nessun problema rilevato", StringComparison.Ordinal)
            || lower.Contains("non sono necessarie ulteriori azioni", StringComparison.Ordinal)
            || lower.Contains("keine probleme festgestellt", StringComparison.Ordinal)
            || lower.Contains("n'a détecté aucun problème", StringComparison.Ordinal);

        if (exitCode == 0 && explicitClean && !explicitErrorsFound && !explicitIncomplete)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Passed,
                $"Read-only CHKDSK on {volumeDrive} completed with no file system problems found.",
                [
                    new DiagnosticFinding(
                        $"No file system errors detected on {volumeDrive}",
                        activeVolumeCaveat,
                        "Info")
                ]);
        }

        if (explicitIncomplete && !explicitErrorsFound)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Inconclusive,
                $"Read-only CHKDSK on {volumeDrive} could not complete on the active volume (exit code {exitCode}). This does not confirm filesystem corruption.",
                [
                    new DiagnosticFinding(
                        $"Read-only CHKDSK did not complete on {volumeDrive} (exit code {exitCode})",
                        $"{activeVolumeCaveat} The volume could not be checked completely while active.",
                        "Warning",
                        backupAndFollowUpRecommendation)
                ]);
        }

        if (explicitErrorsFound)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.FindingsDetected,
                $"Read-only CHKDSK on {volumeDrive} reported potential file system findings (exit code {exitCode}).",
                [
                    new DiagnosticFinding(
                        $"Read-only CHKDSK reported potential findings on {volumeDrive}",
                        $"{activeVolumeCaveat} Exit code: {exitCode}. Inspect the preserved final output summary to confirm whether findings are persistent.",
                        "Warning",
                        backupAndFollowUpRecommendation)
                ]);
        }

        if (exitCode == 3)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Inconclusive,
                $"Read-only CHKDSK on {volumeDrive} exited with code 3 without confirmed filesystem corruption in captured output.",
                [
                    new DiagnosticFinding(
                        $"Inconclusive CHKDSK exit code 3 on {volumeDrive}",
                        $"{activeVolumeCaveat} Windows CHKDSK exit code 3 can indicate an incomplete check, transient live-volume activity, or an unverified condition rather than confirmed filesystem corruption.",
                        "Warning",
                        backupAndFollowUpRecommendation)
                ]);
        }

        if (exitCode is 1 or 2)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Inconclusive,
                $"Read-only CHKDSK on {volumeDrive} exited with code {exitCode}, but no explicit corruption summary was matched in captured output.",
                [
                    new DiagnosticFinding(
                        $"Unconfirmed CHKDSK exit code {exitCode} on {volumeDrive}",
                        $"{activeVolumeCaveat} Review the preserved final output summary directly.",
                        "Warning",
                        backupAndFollowUpRecommendation)
                ]);
        }

        if (exitCode != 0)
        {
            return new ClassifiedDiagnosticOutput(
                DiagnosticCheckStatus.Failed,
                $"Read-only CHKDSK on {volumeDrive} failed (exit code {exitCode}).",
                [
                    new DiagnosticFinding(
                        $"CHKDSK failed on {volumeDrive}",
                        string.IsNullOrWhiteSpace(text) ? $"Process exited with code {exitCode}." : TruncatePreservingHeadAndTail(text, 400),
                        "Error",
                        backupAndFollowUpRecommendation)
                ]);
        }

        return new ClassifiedDiagnosticOutput(
            DiagnosticCheckStatus.Inconclusive,
            $"Read-only CHKDSK on {volumeDrive} exited with code 0, but localized output could not be conclusively classified.",
            [
                new DiagnosticFinding(
                    $"Inconclusive localized CHKDSK output on {volumeDrive}",
                    activeVolumeCaveat,
                    "Warning",
                    backupAndFollowUpRecommendation)
            ]);
    }

    /// <summary>
    /// Classifies output from `fsutil.exe dirty query X:`.
    /// Returns true = Dirty, false = Clean, null = Inconclusive/localized unknown.
    /// </summary>
    public static bool? ClassifyFsutilDirtyQuery(int exitCode, string? rawStdOut, string? rawStdErr)
    {
        if (exitCode != 0)
        {
            return null;
        }

        string lower = Combine(rawStdOut, rawStdErr).ToLowerInvariant();
        if (lower.Contains("is not dirty", StringComparison.Ordinal)
            || lower.Contains("non è danneggiato", StringComparison.Ordinal)
            || lower.Contains("non e danneggiato", StringComparison.Ordinal)
            || lower.Contains("non è contrassegnato come danneggiato", StringComparison.Ordinal)
            || lower.Contains("ist nicht fehlerhaft", StringComparison.Ordinal)
            || lower.Contains("n'est pas intègre", StringComparison.Ordinal) == false && lower.Contains("est intègre", StringComparison.Ordinal)
            || lower.Contains("no está dañado", StringComparison.Ordinal))
        {
            return false;
        }

        if (lower.Contains("is dirty", StringComparison.Ordinal)
            || lower.Contains("è danneggiato", StringComparison.Ordinal)
            || lower.Contains("è contrassegnato come danneggiato", StringComparison.Ordinal)
            || lower.Contains("ist fehlerhaft", StringComparison.Ordinal)
            || lower.Contains("está dañado", StringComparison.Ordinal))
        {
            return true;
        }

        return null;
    }

    private static string Combine(string? a, string? b)
    {
        string na = NormalizeConsoleOutput(a);
        string nb = NormalizeConsoleOutput(b);
        if (string.IsNullOrEmpty(na)) return nb;
        if (string.IsNullOrEmpty(nb)) return na;
        return na + "\n" + nb;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";

    [GeneratedRegex(@"component\s+store\s+cleanup\s+recommended\s*:\s*yes", RegexOptions.IgnoreCase)]
    private static partial Regex CleanupYesRegex();

    [GeneratedRegex(@"component\s+store\s+cleanup\s+recommended\s*:\s*no", RegexOptions.IgnoreCase)]
    private static partial Regex CleanupNoRegex();

    [GeneratedRegex(@"(?<!nessuna\s+)violazioni?\s+di\s+integrit", RegexOptions.CultureInvariant)]
    private static partial Regex SfcItalianViolationRegex();

    [GeneratedRegex(@"(?<!keine\s+)integritätsverletzungen\s+gefunden", RegexOptions.CultureInvariant)]
    private static partial Regex SfcGermanViolationRegex();

    [GeneratedRegex(@"(?<!aucune\s+)violations?\s+d['’]intégrité", RegexOptions.CultureInvariant)]
    private static partial Regex SfcFrenchViolationRegex();

    [GeneratedRegex(@"(?<!ninguna\s+)infracci(?:ón|ones)\s+de\s+integridad", RegexOptions.CultureInvariant)]
    private static partial Regex SfcSpanishViolationRegex();

    [GeneratedRegex(@"(?<!nenhuma\s+)violaç(?:ão|ões)\s+de\s+integridade", RegexOptions.CultureInvariant)]
    private static partial Regex SfcPortugueseViolationRegex();
}
