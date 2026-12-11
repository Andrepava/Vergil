using System.Text.RegularExpressions;

namespace Vergil.Core.Diagnostics;

internal enum SfcOutcome { Failed, Unknown, Qualified, Conflicting, Clean, Violations, Repaired, RemainingCorruption }

internal static partial class SfcEvidence
{
    internal static SfcOutcome Classify(int exitCode, string text)
    {
        string lower = Regex.Replace(text.ToLowerInvariant(), @"\s+", " ");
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
            || lower.Contains("could not start the repair service", StringComparison.Ordinal)
            || lower.Contains("impossibile avviare il servizio di ripristino", StringComparison.Ordinal)
            || lower.Contains("impossibile eseguire l'operazione richiesta", StringComparison.Ordinal)
            || lower.Contains("konnte den angeforderten vorgang nicht ausführen", StringComparison.Ordinal)
            || lower.Contains("n'a pas pu exécuter l'opération demandée", StringComparison.Ordinal)
            || lower.Contains("no pudo realizar la operación solicitada", StringComparison.Ordinal)
            || lower.Contains("não pôde executar a operação solicitada", StringComparison.Ordinal)
            || lower.Contains("must be an administrator", StringComparison.Ordinal)
            || (lower.Contains("amministratore", StringComparison.Ordinal) && lower.Contains("console", StringComparison.Ordinal))
            || (lower.Contains("administrator", StringComparison.Ordinal) && lower.Contains("konsole", StringComparison.Ordinal));

        bool unableToFixSome =
            lower.Contains("unable to fix some of them", StringComparison.Ordinal)
            || lower.Contains("remaining corrupted files", StringComparison.Ordinal)
            || lower.Contains("file danneggiati rimanenti", StringComparison.Ordinal)
            || lower.Contains("non è stato possibile ripristinare alcuni", StringComparison.Ordinal)
            || lower.Contains("impossibile ripristinare alcuni", StringComparison.Ordinal)
            || lower.Contains("einige der dateien konnten nicht repariert werden", StringComparison.Ordinal)
            || lower.Contains("n'a pas pu réparer certains d'entre eux", StringComparison.Ordinal)
            || lower.Contains("no pudo reparar algunos de ellos", StringComparison.Ordinal)
            || lower.Contains("não conseguiu corrigir alguns deles", StringComparison.Ordinal);

        bool repaired =
            lower.Contains("successfully repaired them", StringComparison.Ordinal)
            || lower.Contains("file danneggiati trovati e ripristinati", StringComparison.Ordinal)
            || lower.Contains("erfolgreich repariert", StringComparison.Ordinal)
            || lower.Contains("les a correctement réparés", StringComparison.Ordinal)
            || lower.Contains("los reparó correctamente", StringComparison.Ordinal)
            || lower.Contains("os reparou com êxito", StringComparison.Ordinal);

        if (couldNotPerform || exitCode != 0)
            return SfcOutcome.Failed;
        if (lower.Contains("cannot guarantee the integrity", StringComparison.Ordinal)
            || lower.Contains("non può garantire l'integrità", StringComparison.Ordinal)
            || lower.Contains("integrity violations but cannot", StringComparison.Ordinal))
            return SfcOutcome.Qualified;
        if (explicitClean && (explicitViolations || repaired || unableToFixSome))
            return SfcOutcome.Conflicting;
        if (unableToFixSome) return SfcOutcome.RemainingCorruption;
        if (repaired) return SfcOutcome.Repaired;
        if (explicitViolations) return SfcOutcome.Violations;
        return explicitClean ? SfcOutcome.Clean : SfcOutcome.Unknown;
    }

    internal static string InconclusiveSummary(SfcOutcome outcome) => outcome switch
    {
        SfcOutcome.Qualified => "Windows Resource Protection could not guarantee system integrity.",
        SfcOutcome.Conflicting => "SFC reported conflicting clean and corruption results.",
        SfcOutcome.Violations => "SFC detected integrity violations without confirming a repair.",
        _ => "SFC output did not conclusively establish system integrity."
    };

    [GeneratedRegex(@"(?<!nessuna\s+)violazioni\s+(?:di\s+|dell['’])integrit", RegexOptions.CultureInvariant)]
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
