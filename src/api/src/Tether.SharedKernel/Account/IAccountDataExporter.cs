using System.Data.Common;
using System.Text.Json.Nodes;

namespace Tether.SharedKernel.Account;

/// <summary>
/// A module's part of "Download a copy of your data" (account.v1 section 4; ADR-021 D3 as ruled in LD-2026-11-29 (7)). SEAM ONLY: no
/// implementation exists until the export slice. Identity owns the archive (file names, encoding, HTML, the manifest) and one
/// <c>REPEATABLE READ, READ ONLY</c> transaction; it never sees a module table, and a module never emits HTML or a file name.
/// <para>Call order: every exporter's <see cref="ListItemsAsync"/> (each lists only its own kinds), then for every item in order every
/// exporter's <see cref="WriteItemAsync"/>, then every exporter's <see cref="WriteAccountAsync"/>.</para>
/// <para>Rules: raw SQL on the given transaction only, every statement filtered on <c>user_id</c>; one open reader at a time on the shared
/// connection (load one unit, close the reader, then write); never a login-session id, ticket hash, idempotency hash, cookie, key-ring entry or
/// another user's id.</para>
/// </summary>
public interface IAccountDataExporter
{
    /// <summary>Content-free module label ("courses", "lectures", ...). Lower-case ASCII; it becomes the member name in shared files.</summary>
    string Module { get; }

    /// <summary>The items of the kinds this module owns (Courses lists courses, Lectures lectures, Syllabus syllabi); others return none.</summary>
    Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct);

    /// <summary>Adds this module's member to the item's JSON file and its blocks to the item's page. A module with nothing for the item adds nothing.</summary>
    Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct);

    /// <summary>Adds this module's account-wide members (account, courses list, records).</summary>
    Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportAccountWriter writer, CancellationToken ct);
}

/// <summary>The three kinds of item that get their own JSON file and page.</summary>
public enum ExportItemKind { Course, Lecture, Syllabus }

/// <summary>
/// One exportable unit. <paramref name="TitleForSlug"/> is used only to build an ASCII slug (<c>[a-z0-9-]{0,40}</c>); it never becomes a raw
/// path. <paramref name="SortKey"/> orders items of the same kind inside their parent; <paramref name="Date"/> is the UTC date in a lecture's
/// file name.
/// </summary>
public sealed record ExportItem(ExportItemKind Kind, Guid Id, Guid? ParentId, string SortKey, string? TitleForSlug, DateOnly? Date);

/// <summary>Where a module writes for one item. Identity encodes everything; the module passes plain values.</summary>
public interface IExportItemWriter
{
    /// <summary>Adds one top-level member to the item's JSON file (for a lecture: lecture, consent, transcript, ai, docs). A name may be added once.</summary>
    void AddMember(string name, JsonNode? value);

    /// <summary>Appends one block to the item's readable page, in call order.</summary>
    void AddBlock(ExportBlock block);
}

/// <summary>The account-wide files a module can add members to.</summary>
public enum ExportAccountFile { Account, Courses, Records }

/// <summary>Where a module writes account-wide data.</summary>
public interface IExportAccountWriter
{
    /// <summary>Adds one top-level member to <paramref name="file"/>. A name may be added once per file.</summary>
    void AddMember(ExportAccountFile file, string name, JsonNode? value);

    /// <summary>Appends one block to the records page (<c>records.html</c>).</summary>
    void AddRecordsBlock(ExportBlock block);
}

/// <summary>
/// The closed set of readable blocks (LD-2026-11-29 (7)): no module emits HTML. The constructor is private, so the six nested records are the
/// only kinds that can exist; Identity renders each one with every string HTML-encoded and control and bidi format characters removed.
/// </summary>
public abstract record ExportBlock
{
    private ExportBlock() { }

    /// <summary>A heading; <paramref name="Level"/> is 2 to 4 (the page title is level 1 and belongs to Identity).</summary>
    public sealed record Heading(int Level, string Text) : ExportBlock;

    /// <summary>A paragraph of plain text. URLs inside stay plain text.</summary>
    public sealed record Paragraph(string Text) : ExportBlock;

    /// <summary>A bulleted list of plain-text entries.</summary>
    public sealed record BulletList(IReadOnlyList<string> Items) : ExportBlock;

    /// <summary>A transcript-style line with its offset from the start of the lecture, shown as [mm:ss].</summary>
    public sealed record TimedLine(long StartMs, string Text) : ExportBlock;

    /// <summary>A labelled value ("Started", "Consent text version", ...).</summary>
    public sealed record KeyValue(string Key, string Value) : ExportBlock;

    /// <summary>The fixed label "made by AI from your transcript", placed before every AI-made item.</summary>
    public sealed record MadeByAiLabel : ExportBlock;
}
