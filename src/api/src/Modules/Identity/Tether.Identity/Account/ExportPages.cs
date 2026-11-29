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
/// <para>A page is written into its archive entry as the blocks arrive (<see cref="PageWriter"/>); it is never held whole (contract section 4,
/// "Memory"). All label texts are DRAFT (PO-20by, PO-20cl).</para>
/// </summary>
internal static class ExportPages
{
    public const string Csp = "default-src 'none'; style-src 'unsafe-inline'";
    public const string AiLabel = "made by AI from your transcript";
    public const string DemoLabel = "made from your transcript by the Demo stand-in, not by a language model";
    public const string CopiedLabel = "lines copied from your transcript (not made by AI)";

    public const string Style =
        "body{font-family:system-ui,-apple-system,'Segoe UI',sans-serif;line-height:1.6;max-width:44rem;margin:2rem auto;padding:0 1rem;color:#1a1a1a;background:#fff}" +
        "h1{font-size:1.8rem;line-height:1.25}h2{font-size:1.35rem;margin-top:2rem}h3{font-size:1.1rem}" +
        "dl{display:grid;grid-template-columns:max-content 1fr;gap:.25rem 1rem}dt{font-weight:600}dd{margin:0}" +
        ".ts{font-family:ui-monospace,Consolas,monospace}" +
        ".ai{border-left:4px solid #555;padding-left:.75rem;font-style:italic}nav{margin-bottom:1rem}";

    /// <summary>A link to a generated page. <paramref name="href"/> is always one of the paths this export generated, never a value from data.</summary>
    public static string Link(string href, string text) => "<a href=\"" + href + "\">" + ExportText.Html(text) + "</a>";

    /// <summary>Encoded text with its line breaks kept (each line encoded on its own, joined by &lt;br&gt;).</summary>
    public static string Lines(string text) =>
        string.Join("<br>\n", ExportText.Clean(text).Replace("\r\n", "\n").Split('\n').Select(ExportText.Html));
}

/// <summary>
/// Writes one page into an archive entry, block by block. Consecutive key-value blocks share one <c>&lt;dl&gt;</c> and consecutive lists one
/// <c>&lt;ul&gt;</c>, so a module can hand over a long list in pages. Writes are synchronous into the entry (memory only: the archive pump);
/// the caller's yield sends them.
/// </summary>
internal sealed class PageWriter : IDisposable
{
    private readonly StreamWriter _w;
    private enum Open { None, Dl, Ul }
    private Open _open = Open.None;
    private bool _ended;

    public PageWriter(Stream entry, string title, string? homeLink)
    {
        _w = new StreamWriter(entry, new UTF8Encoding(false), 16 * 1024, leaveOpen: true) { NewLine = "\n" };
        _w.Write("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n");
        _w.Write("<meta http-equiv=\"Content-Security-Policy\" content=\"" + ExportPages.Csp + "\">\n");
        _w.Write("<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        _w.Write("<meta name=\"referrer\" content=\"no-referrer\">\n");
        _w.Write("<title>" + ExportText.Html(title) + " - Tether</title>\n");
        _w.Write("<style>" + ExportPages.Style + "</style>\n</head>\n<body>\n");
        if (homeLink is not null) _w.Write("<nav><a href=\"" + homeLink + "\">All your data</a></nav>\n");
        _w.Write("<main>\n<h1>" + ExportText.Html(title) + "</h1>\n");
    }

    public void Add(ExportBlock block)
    {
        switch (block)
        {
            case ExportBlock.KeyValue kv:
                Want(Open.Dl);
                _w.Write("<dt>" + ExportText.Html(kv.Key) + "</dt><dd>" + ExportPages.Lines(kv.Value) + "</dd>\n");
                return;
            case ExportBlock.BulletList l:
                if (l.Items.Count == 0) return;
                Want(Open.Ul);
                foreach (var item in l.Items) _w.Write("<li>" + ExportPages.Lines(item) + "</li>\n");
                return;
        }
        Want(Open.None);
        switch (block)
        {
            case ExportBlock.Heading h:
                var level = Math.Clamp(h.Level, 2, 4);
                _w.Write("<h" + level + ">" + ExportText.Html(h.Text) + "</h" + level + ">\n");
                break;
            case ExportBlock.Paragraph p:
                _w.Write("<p>" + ExportPages.Lines(p.Text) + "</p>\n");
                break;
            case ExportBlock.TimedLine t:
                _w.Write("<p><span class=\"ts\">" + ExportText.Offset(t.StartMs) + "</span> " + ExportPages.Lines(t.Text) + "</p>\n");
                break;
            case ExportBlock.MadeByAiLabel:
                _w.Write("<p class=\"ai\"><strong>" + ExportPages.AiLabel + "</strong></p>\n");
                break;
            case ExportBlock.MadeByDemoLabel:
                _w.Write("<p class=\"ai\"><strong>" + ExportPages.DemoLabel + "</strong></p>\n");
                break;
            case ExportBlock.CopiedFromTranscriptLabel:
                _w.Write("<p class=\"ai\"><strong>" + ExportPages.CopiedLabel + "</strong></p>\n");
                break;
        }
    }

    /// <summary>Markup this class's caller generated itself (index links): never data.</summary>
    public void Trusted(string html)
    {
        Want(Open.None);
        _w.Write(html);
    }

    /// <summary>Closes an open list, so whatever comes next starts cleanly (used before a "could not be shown" line).</summary>
    public void Settle() => Want(Open.None);

    public void Flush() => _w.Flush();

    public void End()
    {
        if (_ended) return;
        _ended = true;
        Want(Open.None);
        _w.Write("</main>\n</body>\n</html>\n");
        _w.Flush();
    }

    private void Want(Open next)
    {
        if (_open == next) return;
        if (_open == Open.Dl) _w.Write("</dl>\n");
        if (_open == Open.Ul) _w.Write("</ul>\n");
        if (next == Open.Dl) _w.Write("<dl>\n");
        if (next == Open.Ul) _w.Write("<ul>\n");
        _open = next;
    }

    public void Dispose() => _w.Dispose();
}
