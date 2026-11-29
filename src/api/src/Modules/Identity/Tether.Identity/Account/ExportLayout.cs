using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Tether.SharedKernel.Account;

namespace Tether.Identity.Account;

/// <summary>
/// Layout <c>tether.export.v1</c> (account.v1 section 4): every entry name is generated here from ids, counters and dates, never from a title;
/// a slug is <c>[a-z0-9-]{0,40}</c>. Also the JSON writer settings and the fixed <c>README.txt</c>.
/// </summary>
internal static class ExportLayout
{
    public const string Format = "tether.export.v1";
    public const string Readme = "README.txt";
    public const string Manifest = "manifest.json";
    public const string AccountJson = "data/account.json";
    public const string CoursesJson = "data/courses.json";
    public const string RecordsJson = "data/records.json";

    public static string LectureJson(Guid id) => $"data/lectures/{id:D}.json";
    /// <summary>The syllabus.v1 wire id form (<c>syl_</c> + the hyphenated GUID), as the syllabus file's own <c>syllabus.id</c>.</summary>
    public static string SyllabusJson(Guid id) => $"data/syllabi/syl_{id:D}.json";
    public const string IndexHtml = "index.html";
    public const string RecordsHtml = "records.html";

    public static string FileName(DateTimeOffset exportedAt) =>
        "tether-data-" + exportedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".zip";

    /// <summary>
    /// ASCII slug of at most 40 characters: letters folded to lower case and stripped of accents, every other run of characters one hyphen,
    /// no hyphen at either end. Anything that leaves nothing gives the empty slug. Never contains a dot, a slash or a reserved name.
    /// </summary>
    public static string Slug(string? title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        var decomposed = title.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(40);
        var pendingHyphen = false;
        foreach (var ch in decomposed)
        {
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                var hyphen = pendingHyphen && sb.Length > 0;
                if (sb.Length + (hyphen ? 2 : 1) > 40) break; // never past 40, and never a hyphen as the last character
                if (hyphen) sb.Append('-');
                pendingHyphen = false;
                sb.Append(c);
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) pendingHyphen = true;
        }
        return sb.ToString().TrimEnd('-');
    }

    /// <summary>
    /// The JSON files: indented, camelCase from the modules, and every non-ASCII letter written as itself, while the characters that matter in
    /// HTML (&lt; &gt; &amp; ' ") and control characters are still escaped, so a file opened in a viewer can never turn into markup.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    public static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString(Json) + "\n");

    /// <summary>
    /// README.txt (contract section 4: what is and is not included, in plain words). DRAFT wording, like every student-facing string of this
    /// feature (PO-20by, PO-20cl). Plain ASCII, CRLF line ends so it opens cleanly in any editor. Carries nothing about the person.
    /// </summary>
    public static byte[] ReadmeText(DateTimeOffset exportedAt)
    {
        var lines = new[]
        {
            "Tether: a copy of your data",
            "",
            "Made on " + exportedAt.UtcDateTime.ToString("yyyy-MM-dd 'at' HH:mm 'UTC'", CultureInfo.InvariantCulture) + ". Format: " + Format + ".",
            "",
            "WHAT THIS IS",
            "A copy of what Tether keeps about you, made when you asked for it. Making it did not change or delete anything in Tether.",
            "",
            "HOW TO OPEN IT",
            "Open index.html in a web browser to read your courses and lectures. The folder \"data\" holds the same information as JSON files,",
            "for other programs. manifest.json is always the last file: it lists every other file with its size and its SHA-256 check value.",
            "If manifest.json is missing, the download did not finish. Download it again.",
            "",
            "WHAT IS INCLUDED",
            "- Your account: your name, your email address, when you joined, how you sign in, and whether Google said it is a school or work account.",
            "- Your courses, including hidden (archived) ones.",
            "- Each lecture: its title and times, your recording consent (which version you agreed to and when, not the text itself), and the",
            "  transcript with its corrections and the gaps where no audio was heard.",
            "- What AI made from your transcripts: summaries, Quick recaps and notes. Each one is marked \"made by AI from your transcript\" and",
            "  shows which parts of the transcript it came from.",
            "- Your syllabi: the items and dates, your decisions, the text Tether read (or the date the 180-day rule removed it), and the",
            "  Demo calendar entries.",
            "- Your Demo Docs, and each time you exported notes to one.",
            "- Records: when your lectures started, paused and stopped, how much AI was used, and the records of your syllabus and",
            "  document actions.",
            "",
            "WHAT IS NOT INCLUDED",
            "- Audio. Tether never stores lecture audio.",
            "- Words that were still being heard. Tether keeps only finished transcript lines.",
            "- Sign-in security details: your sign-in sessions, the short-lived tickets for the audio connection, browser cookies and Tether's",
            "  encryption keys. These protect your account; they are not your content.",
            "- Sign-ins that were still in progress. They are not linked to any account.",
            "- Tether's internal bookkeeping: counters, job queues, retry records and the checks against repeated requests.",
            "- The earlier suggestions the AI made for a syllabus. The current items and your decisions are included.",
            "- Tether's total AI spending, which is not about you.",
            "- Drafts and settings kept only in a web browser on one of your devices.",
            "- Anything in your Google account or held by another company. Tether does not hold it.",
            "",
        };
        return Encoding.ASCII.GetBytes(string.Join("\r\n", lines));
    }
}

/// <summary>Collects one item's JSON members and page blocks (Identity encodes; modules pass plain values).</summary>
internal sealed class ItemWriter(ExportItem item, string module) : IExportItemWriter
{
    private readonly JsonObject _members = new();
    private string _module = module;

    public ExportItem Item { get; } = item;
    public JsonObject Members => _members;
    /// <summary>The page blocks in call order, each with the module that wrote it (pages order them by module, see ExportService).</summary>
    public List<(string Module, ExportBlock Block)> Blocks { get; } = [];

    /// <summary>Which module is writing now (for the "added twice" message only).</summary>
    public void For(string module) => _module = module;

    public void AddMember(string name, JsonNode? value)
    {
        if (Item.Kind == ExportItemKind.Course)
            throw new InvalidOperationException($"{_module}: a course has no JSON file of its own (layout {ExportLayout.Format}); write account-wide members instead.");
        if (!_members.TryAdd(name, value)) throw new InvalidOperationException($"{_module}: member '{name}' was added twice.");
    }

    public void AddBlock(ExportBlock block) => Blocks.Add((_module, block ?? throw new ArgumentNullException(nameof(block))));
}

/// <summary>Collects the account-wide members (account.json, courses.json, records.json) and the records page blocks.</summary>
internal sealed class AccountWriter : IExportAccountWriter
{
    private readonly Dictionary<ExportAccountFile, JsonObject> _files = new()
    {
        [ExportAccountFile.Account] = new JsonObject(), [ExportAccountFile.Courses] = new JsonObject(), [ExportAccountFile.Records] = new JsonObject(),
    };
    private string _module = "";

    public List<(string Module, ExportBlock Block)> RecordsBlocks { get; } = [];
    public JsonObject File(ExportAccountFile file) => _files[file];
    public void For(string module) => _module = module;

    public void AddMember(ExportAccountFile file, string name, JsonNode? value)
    {
        if (!_files[file].TryAdd(name, value)) throw new InvalidOperationException($"{_module}: member '{name}' was added twice to {file}.");
    }

    public void AddRecordsBlock(ExportBlock block) => RecordsBlocks.Add((_module, block ?? throw new ArgumentNullException(nameof(block))));
}
