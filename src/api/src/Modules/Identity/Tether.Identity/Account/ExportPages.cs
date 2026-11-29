using System.Text;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Identity.Account;

/// <summary>
/// The readable part of the export (account.v1 section 4): plain, accessible HTML built ONLY from the closed block set, so no module ever
/// emits markup. Every string goes through <see cref="ExportText.Html"/> (control and bidi format characters removed, then HTML-encoded). The
/// first element of <c>&lt;head&gt;</c> is the CSP meta tag; there is no script, no external resource, no form, no image, and no link except
/// the relative links between pages that this class generates from generated paths. URLs inside text stay plain text (no auto-linking).
/// Calm layout: one column, generous line height, timestamps as text, nothing shown by colour alone.
/// </summary>
internal static class ExportPages
{
    public const string Csp = "default-src 'none'; style-src 'unsafe-inline'";
    public const string AiLabel = "made by AI from your transcript";

    private const string Style =
        "body{font-family:system-ui,-apple-system,'Segoe UI',sans-serif;line-height:1.6;max-width:44rem;margin:2rem auto;padding:0 1rem;color:#1a1a1a;background:#fff}" +
        "h1{font-size:1.8rem;line-height:1.25}h2{font-size:1.35rem;margin-top:2rem}h3{font-size:1.1rem}" +
        "dl{display:grid;grid-template-columns:max-content 1fr;gap:.25rem 1rem}dt{font-weight:600}dd{margin:0}" +
        ".ts{font-family:ui-monospace,Consolas,monospace;margin-right:.5rem}" +
        ".ai{border-left:4px solid #555;padding-left:.75rem;font-style:italic}nav{margin-bottom:1rem}";

    public static string Page(string title, string? homeLink, string body)
    {
        var sb = new StringBuilder(body.Length + 1024);
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n");
        sb.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"").Append(Csp).Append("\">\n");
        sb.Append("<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        sb.Append("<meta name=\"referrer\" content=\"no-referrer\">\n");
        sb.Append("<title>").Append(ExportText.Html(title)).Append(" - Tether</title>\n");
        sb.Append("<style>").Append(Style).Append("</style>\n</head>\n<body>\n");
        if (homeLink is not null) sb.Append("<nav><a href=\"").Append(homeLink).Append("\">All your data</a></nav>\n");
        sb.Append("<main>\n<h1>").Append(ExportText.Html(title)).Append("</h1>\n").Append(body).Append("</main>\n</body>\n</html>\n");
        return sb.ToString();
    }

    public static string Blocks(IEnumerable<ExportBlock> blocks)
    {
        var sb = new StringBuilder();
        var inList = false;
        foreach (var b in blocks)
        {
            if (b is ExportBlock.KeyValue kv)
            {
                if (!inList) { sb.Append("<dl>\n"); inList = true; }
                sb.Append("<dt>").Append(ExportText.Html(kv.Key)).Append("</dt><dd>").Append(Lines(kv.Value)).Append("</dd>\n");
                continue;
            }
            if (inList) { sb.Append("</dl>\n"); inList = false; }
            switch (b)
            {
                case ExportBlock.Heading h:
                    var level = Math.Clamp(h.Level, 2, 4);
                    sb.Append("<h").Append(level).Append('>').Append(ExportText.Html(h.Text)).Append("</h").Append(level).Append(">\n");
                    break;
                case ExportBlock.Paragraph p:
                    sb.Append("<p>").Append(Lines(p.Text)).Append("</p>\n");
                    break;
                case ExportBlock.BulletList l:
                    sb.Append("<ul>\n");
                    foreach (var item in l.Items) sb.Append("<li>").Append(Lines(item)).Append("</li>\n");
                    sb.Append("</ul>\n");
                    break;
                case ExportBlock.TimedLine t:
                    sb.Append("<p><span class=\"ts\">").Append(ExportText.Offset(t.StartMs)).Append("</span>").Append(Lines(t.Text)).Append("</p>\n");
                    break;
                case ExportBlock.MadeByAiLabel:
                    sb.Append("<p class=\"ai\"><strong>").Append(AiLabel).Append("</strong></p>\n");
                    break;
            }
        }
        if (inList) sb.Append("</dl>\n");
        return sb.ToString();
    }

    /// <summary>A link to a generated page. <paramref name="href"/> is always one of the paths this export generated, never a value from data.</summary>
    public static string Link(string href, string text) => "<a href=\"" + href + "\">" + ExportText.Html(text) + "</a>";

    /// <summary>Encoded text with its line breaks kept (each line encoded on its own, joined by &lt;br&gt;).</summary>
    private static string Lines(string text) =>
        string.Join("<br>\n", ExportText.Clean(text).Replace("\r\n", "\n").Split('\n').Select(ExportText.Html));
}
