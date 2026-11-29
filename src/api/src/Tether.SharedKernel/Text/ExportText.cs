using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace Tether.SharedKernel.Text;

/// <summary>
/// The export's text rules (account.v1 section 4, C-28), shared by the Identity page renderer and the module exporters. <see cref="Clean"/>
/// removes exactly what the web's <c>plainText</c> removes (src/web/src/lib/lecture/plainText.ts): C0 and C1 control characters except tab,
/// line feed and carriage return, and the Unicode bidirectional marks, embeddings, overrides and isolates. <see cref="Html"/> then encodes
/// for HTML text and attribute values. Test vectors: src/shared/contracts/account.v1/export-text-vectors.json (a test also pins the web's two
/// character classes to the ones here, so both sides strip the same set).
/// </summary>
public static partial class ExportText
{
    /// <summary>The web's CONTROL class, character for character.</summary>
    public const string ControlClass = "[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]";
    /// <summary>The web's BIDI class, character for character.</summary>
    public const string BidiClass = "[‪-‮⁦-⁩‎‏؜]";

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>Removes control and bidi format characters. Null gives the empty string. Nothing else changes.</summary>
    public static string Clean(string? value) =>
        string.IsNullOrEmpty(value) ? "" : Bidi().Replace(Control().Replace(value, ""), "");

    /// <summary><see cref="Clean"/>, then HTML-encoded (&lt; &gt; &amp; " ' and every character the encoder does not allow), safe in text and in a quoted attribute.</summary>
    public static string Html(string? value) => Encoder.Encode(Clean(value));

    /// <summary>A server instant as the pages show it: "2026-11-29 10:15 UTC".</summary>
    public static string Instant(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>An offset from the start of a lecture as the pages show it: "[mm:ss]", or "[h:mm:ss]" from one hour on.</summary>
    public static string Offset(long ms)
    {
        // AXR-07: clamped to 0 .. 9,999 hours, so no stored value can make the page fail (TimeSpan overflows near 9.2e14 ms)
        var t = TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 9_999L * 3_600_000));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"[{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}]")
            : string.Create(CultureInfo.InvariantCulture, $"[{t.Minutes:00}:{t.Seconds:00}]");
    }

    [GeneratedRegex(ControlClass)]
    private static partial Regex Control();

    [GeneratedRegex(BidiClass)]
    private static partial Regex Bidi();
}
