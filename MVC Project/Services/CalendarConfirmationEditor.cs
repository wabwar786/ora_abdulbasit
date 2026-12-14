using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Orapmshms.Services;

// Only the server's own Create Reservation HTML is processed here. The browser
// submits text values, never HTML, CSS, URLs, or executable markup.
internal static class CalendarConfirmationEditor
{
    private static readonly Regex TextRuns = new(@"(?<=>)[^<]+(?=<)", RegexOptions.CultureInvariant);
    private static readonly Regex Preheader = new(@"(<div style=""display:none!important;[^""]*"">)[^<]*(</div>)", RegexOptions.CultureInvariant);
    private const int MaxText = 32000;

    internal static string Version(string html, string subject) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject + "\n" + html)));

    private static int VisibleStart(string html)
    {
        var body = html.IndexOf("<body", StringComparison.Ordinal);
        return body < 0 ? -1 : html.IndexOf("<table", body, StringComparison.Ordinal);
    }

    private static bool IsText(string value) => !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(value));

    internal static string Preview(string html)
    {
        var start = VisibleStart(html);
        if (start < 0) throw new InvalidOperationException("Confirmation template is invalid.");
        var index = 0;
        var result = html[..start] + TextRuns.Replace(html[start..], match =>
            IsText(match.Value)
                ? $"<span data-fdc-confirmation-field=\"{index++}\" contenteditable=\"plaintext-only\" spellcheck=\"false\">{match.Value}</span>"
                : match.Value);
        const string style = "<style> [data-fdc-confirmation-field]{outline:1px dashed rgba(65,137,180,.55);outline-offset:2px;cursor:text;white-space:pre-wrap;overflow-wrap:anywhere;} [data-fdc-confirmation-field]:focus{outline:2px solid #31a9df;outline-offset:3px} [data-fdc-confirmation-field]:empty{display:inline-block;min-width:1em;min-height:1em} </style>";
        const string csp = "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">";
        return result.Replace("<head>", "<head>" + csp, StringComparison.Ordinal)
            .Replace("</head>", style + "</head>", StringComparison.Ordinal);
    }

    // Remove the original automated-email notice from the calendar copy only.
    // The Create Reservation template itself is not changed.
    private static readonly Regex AutomatedFooter = new(
        @"<p\b[^>]*>This (?:is an automated email|email is) from [^<]*</p>",
        RegexOptions.CultureInvariant);

    internal static string PrepareStaffTemplate(string html) => AutomatedFooter.Replace(html, string.Empty, 1);

    // Insert after text editing, so the fixed marker is not a client-editable field.
    // The audit is for staff preview only; the delivered email never contains login names.
    internal static string AddManualSendIndicator(string html, string? previewStatus = null,
        string? sender = null, string? sentAt = null)
    {
        // Insert before the copyright paragraph, inside the email footer.
        var footerEnd = html.LastIndexOf("</p>", StringComparison.Ordinal);
        var copyrightStart = footerEnd < 0 ? -1 : html.LastIndexOf("<p ", footerEnd, StringComparison.Ordinal);
        if (copyrightStart < 0) throw new InvalidOperationException("Confirmation email footer is missing.");
        const string marker = "<p style=\"margin:0 0 8px;font:11px/17px Arial,Helvetica,sans-serif;color:#627789\"><span style=\"display:inline-block;padding:2px 7px;border:1px solid #DCE6E3;border-radius:4px;background:#EDF5F2;color:#386553\">Sent by hotel staff</span></p>";
        var audit = string.Empty;
        if (previewStatus != null)
        {
            var status = previewStatus switch
            {
                "sent" => "Last sent by: " + (string.IsNullOrWhiteSpace(sender) ? "Unknown user" : sender)
                    + (string.IsNullOrWhiteSpace(sentAt) ? "" : " · " + sentAt),
                "not-recorded" => "No manual confirmation email recorded",
                _ => "Confirmation email status unavailable"
            };
            var color = previewStatus == "sent" ? "#386553" : previewStatus == "not-recorded" ? "#835215" : "#627789";
            audit = $"<p style=\"margin:5px 0 0;font:10px/16px Arial,Helvetica,sans-serif;color:{color}\" role=\"status\">{WebUtility.HtmlEncode(status)} (staff only)</p>";
        }
        return html.Insert(copyrightStart, marker + audit);
    }

    internal static bool TryApply(string html, string[]? fields, string subject, out string result)
    {
        result = string.Empty;
        var start = VisibleStart(html);
        if (start < 0 || fields == null || fields.Length == 0 ||
            fields.Any(v => v == null || v.Length > 8000 || v.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')) ||
            fields.Sum(v => (long)v.Length) > MaxText || !fields.Any(v => !string.IsNullOrWhiteSpace(v))) return false;
        var count = TextRuns.Matches(html[start..]).Count(m => IsText(m.Value));
        if (fields.Length != count) return false;
        var index = 0;
        var edited = TextRuns.Replace(html[start..], match =>
        {
            if (!IsText(match.Value)) return match.Value;
            var text = fields[index++];
            // Preserve the original encoding and whitespace for untouched fields.
            if (text == WebUtility.HtmlDecode(match.Value)) return match.Value;
            return WebUtility.HtmlEncode(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
                .Replace("\n", "<br>", StringComparison.Ordinal);
        });
        // Keep the non-visible inbox preview and document title consistent with the edited subject.
        var prefix = Preheader.Replace(html[..start], m => m.Groups[1].Value + WebUtility.HtmlEncode(subject) + m.Groups[2].Value);
        prefix = Regex.Replace(prefix, "<title>[^<]*</title>", _ => "<title>" + WebUtility.HtmlEncode(subject) + "</title>");
        result = prefix + edited;
        return true;
    }
}
