using System.Net;
using System.Text;

namespace Vergil.Core.Persistence;

/// <summary>
/// Safe local exporter for Activity Log events in CSV (with formula-injection neutralization),
/// plain TXT, and self-contained HTML (with full HTML entity escaping and zero external resources).
/// </summary>
public static class ActivityLogExporter
{
    public static string FormatCsv(IReadOnlyList<ActivityEventRecord> events)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TimestampUtc,Category,Severity,EventType,Title,Description,Result,Details");

        foreach (ActivityEventRecord ev in events)
        {
            sb.Append(EscapeCsvCell(ev.TimestampUtc.ToString("O")));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.Category.ToString()));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.Severity.ToString()));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.EventType));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.Title));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.Description));
            sb.Append(',');
            sb.Append(EscapeCsvCell(ev.Result.ToString()));
            sb.Append(',');
            sb.AppendLine(EscapeCsvCell(ev.Details ?? string.Empty));
        }

        return sb.ToString();
    }

    public static string FormatTxt(
        IReadOnlyList<ActivityEventRecord> events,
        DateTimeOffset generatedAtUtc,
        bool isTruncated = false,
        int? totalMatchingCount = null,
        int? appliedLimit = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("VERGIL Activity Log Export");
        sb.AppendLine($"Generated (UTC): {generatedAtUtc:O}");
        sb.AppendLine($"Total Events: {events.Count}");
        if (isTruncated)
        {
            sb.AppendLine($"Truncation Notice: Export truncated to {events.Count} of {totalMatchingCount ?? events.Count} matching events (limit: {appliedLimit ?? events.Count}).");
        }
        sb.AppendLine(new string('-', 76));

        foreach (ActivityEventRecord ev in events)
        {
            sb.AppendLine($"[{ev.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC] [{ev.Severity}] [{ev.Category}] [{ev.Result}] {ev.Title}");
            sb.AppendLine($"  Type: {ev.EventType}");
            sb.AppendLine($"  Description: {ev.Description}");
            if (!string.IsNullOrWhiteSpace(ev.Details))
            {
                sb.AppendLine($"  Details: {ev.Details}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string FormatHtml(
        IReadOnlyList<ActivityEventRecord> events,
        DateTimeOffset generatedAtUtc,
        bool isTruncated = false,
        int? totalMatchingCount = null,
        int? appliedLimit = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine("  <title>VERGIL Activity Log Report</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; background: #0D1117; color: #E6EDF3; margin: 24px; }");
        sb.AppendLine("    h1 { font-size: 20px; margin: 0 0 6px; }");
        sb.AppendLine("    .meta { color: #8B949E; font-size: 13px; margin-bottom: 18px; }");
        sb.AppendLine("    .trunc { color: #D29922; font-size: 13px; margin-bottom: 14px; }");
        sb.AppendLine("    table { width: 100%; border-collapse: collapse; background: #161B22; border: 1px solid #30363D; font-size: 13px; }");
        sb.AppendLine("    th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid #21262D; vertical-align: top; }");
        sb.AppendLine("    th { background: #1C2128; color: #8B949E; font-weight: 600; font-size: 12px; text-transform: uppercase; letter-spacing: 0.03em; }");
        sb.AppendLine("    .mono { font-family: Consolas, 'Courier New', monospace; font-size: 12px; white-space: nowrap; }");
        sb.AppendLine("    .sev-Info { color: #58A6FF; }");
        sb.AppendLine("    .sev-Warning { color: #D29922; }");
        sb.AppendLine("    .sev-Critical { color: #F85149; font-weight: 600; }");
        sb.AppendLine("    .details { color: #8B949E; font-size: 12px; margin-top: 4px; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <h1>VERGIL Activity Log Report</h1>");
        sb.AppendLine($"  <div class=\"meta\">Generated: {WebUtility.HtmlEncode(generatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"))} &middot; Events: {events.Count}</div>");
        if (isTruncated)
        {
            string truncNotice = WebUtility.HtmlEncode(
                $"Truncated export: showing {events.Count} of {totalMatchingCount ?? events.Count} matching events (export limit: {appliedLimit ?? events.Count}).");
            sb.AppendLine($"  <div class=\"trunc\">{truncNotice}</div>");
        }
        sb.AppendLine("  <table>");
        sb.AppendLine("    <thead><tr><th>Timestamp (UTC)</th><th>Category</th><th>Event</th><th>Severity</th><th>Result</th></tr></thead>");
        sb.AppendLine("    <tbody>");

        foreach (ActivityEventRecord ev in events)
        {
            string ts = WebUtility.HtmlEncode(ev.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss"));
            string cat = WebUtility.HtmlEncode(ev.Category.ToString());
            string title = WebUtility.HtmlEncode(ev.Title);
            string desc = WebUtility.HtmlEncode(ev.Description);
            string sev = WebUtility.HtmlEncode(ev.Severity.ToString());
            string res = WebUtility.HtmlEncode(ev.Result.ToString());
            string detailsHtml = string.IsNullOrWhiteSpace(ev.Details)
                ? string.Empty
                : $"<div class=\"details\">{WebUtility.HtmlEncode(ev.Details)}</div>";

            sb.AppendLine($"      <tr><td class=\"mono\">{ts}</td><td>{cat}</td><td><strong>{title}</strong><div>{desc}</div>{detailsHtml}</td><td class=\"sev-{sev}\">{sev}</td><td>{res}</td></tr>");
        }

        sb.AppendLine("    </tbody>");
        sb.AppendLine("  </table>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    /// <summary>
    /// Neutralizes spreadsheet CSV formula injection (=, +, -, @, tab, CR) and applies RFC-4180 quoting.
    /// </summary>
    public static string EscapeCsvCell(string? raw)
    {
        string value = (raw ?? string.Empty).Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        if (NeedsFormulaNeutralization(value))
        {
            value = "'" + value;
        }

        string doubledQuotes = value.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{doubledQuotes}\"";
    }

    private static bool NeedsFormulaNeutralization(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        char first = value[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            return true;
        }

        string trimmedStart = value.TrimStart();
        return trimmedStart.Length > 0 && trimmedStart[0] is '=' or '+' or '-' or '@';
    }
}
