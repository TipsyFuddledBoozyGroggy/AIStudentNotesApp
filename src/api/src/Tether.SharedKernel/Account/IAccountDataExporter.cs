using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tether.SharedKernel.Account;

/// <summary>
/// A module's part of "Download a copy of your data" (account.v1 section 4; ADR-021 D3 as ruled in LD-2026-11-29 (7)). Identity owns the archive
/// (file names, encoding, HTML, the manifest) and one <c>REPEATABLE READ, READ ONLY</c> transaction; it never sees a module table, and a module
/// never emits HTML or a file name.
/// <para>Call order, all on the one transaction, exporters one at a time: every exporter's <see cref="ListItemsAsync"/> (each lists only its own
/// kinds), then every exporter's <see cref="MeasureAsync"/> with the whole list (the size pre-check; listing and measuring together answer within
/// 10 seconds, before any byte is sent); then the files. Each file is written in one or two PASSES: <see cref="ExportPart.Json"/> (the JSON
/// file) and <see cref="ExportPart.Page"/> (the readable page). Account-wide: Account (JSON, then the index's account block), Courses (JSON),
/// Records (JSON, then the page). Per item: a course gets a page pass only (its blocks go on the index); a lecture or syllabus gets the JSON
/// pass then the page pass. A module answers each pass by writing what <see cref="IExportWriter.File"/> and <see cref="IExportWriter.Part"/>
/// ask for, or nothing.</para>
/// <para>Memory (contract section 4): nothing is built as one string. A long list is read in PAGES (keyset, a few thousand rows at most per
/// statement); each page is written through the writer and followed by <see cref="IExportWriter.YieldAsync"/>, which lets the server send
/// what has been written. So an export holds about one page at a time, whatever the account's size.</para>
/// <para>Rules: raw SQL on the given transaction only, every statement filtered on <c>user_id</c> (the EF query filters do not see raw SQL);
/// one open reader at a time on the shared connection (each page is read to the end and its reader closed before anything is written); never a
/// login-session id, ticket hash, idempotency hash, cookie, key-ring entry or another user's id. Nothing may be written: the transaction is
/// read-only.</para>
/// </summary>
public interface IAccountDataExporter
{
    /// <summary>Content-free module label ("courses", "lectures", ...). Lower-case ASCII; it names the module in the table classification.</summary>
    string Module { get; }

    /// <summary>The items of the kinds this module owns (Courses lists courses, Lectures lectures, Syllabus syllabi); others return none.</summary>
    Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct);

    /// <summary>
    /// The size pre-check (contract section 4) for this module: aggregates only (<c>sum(octet_length(..))</c>, <c>count(*)</c>), cheap and on
    /// indexed paths. <paramref name="items"/> is the whole list, so a module can measure through the item ids it does not own (a lecture's
    /// transcript through the lecture ids) instead of scanning by user.
    /// </summary>
    Task<ExportMeasure> MeasureAsync(DbTransaction transaction, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct);

    /// <summary>
    /// Writes this module's part of one item for the pass <see cref="IExportWriter.Part"/>: its member of the item's JSON file, or its blocks on
    /// the item's page. A module that owns a part writes its member even when it is empty (empty arrays), so every file of a kind has the same
    /// members.
    /// </summary>
    Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct);

    /// <summary>Writes this module's part of the account-wide file <see cref="IExportWriter.File"/> for the pass <see cref="IExportWriter.Part"/>.</summary>
    Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportWriter writer, CancellationToken ct);
}

/// <summary>
/// One module's answer to the size pre-check. <paramref name="StoredTextBytes"/> is the UTF-8 size of the text it would export;
/// <paramref name="LargestLectureTranscriptRows"/> the row count of the user's lecture with the most transcript rows, or 0;
/// <paramref name="RecordRows"/> the rows it writes into <c>data/records.json</c> (audit, consent and usage records: no other cap covers them).
/// </summary>
public sealed record ExportMeasure(long StoredTextBytes, long LargestLectureTranscriptRows, long RecordRows = 0)
{
    public static readonly ExportMeasure None = new(0, 0, 0);
}

/// <summary>The three kinds of item that get their own JSON file and page (a course: blocks on the index only).</summary>
public enum ExportItemKind { Course, Lecture, Syllabus }

/// <summary>
/// One exportable unit. <paramref name="TitleForSlug"/> builds an ASCII slug (<c>[a-z0-9-]{0,40}</c>) and is shown, encoded, as the item's
/// name on its page and on the index; it never becomes a raw path. <paramref name="SortKey"/> orders items of the same kind inside their
/// parent; <paramref name="Date"/> is the UTC date in a lecture's file name.
/// </summary>
public sealed record ExportItem(ExportItemKind Kind, Guid Id, Guid? ParentId, string SortKey, string? TitleForSlug, DateOnly? Date);

/// <summary>Which file a pass writes. <see cref="Item"/> is the file of the item given with the call.</summary>
public enum ExportFile { Item, Account, Courses, Records }

/// <summary>The two kinds of pass: the JSON file, or the readable page.</summary>
public enum ExportPart { Json, Page }

/// <summary>
/// Where a module writes during one pass. Identity encodes everything; the module passes plain values. In a <see cref="ExportPart.Json"/>
/// pass the writer is positioned inside the file's top-level object: <see cref="Member"/> writes a small member at once, <see cref="BeginMember"/>
/// hands over the JSON writer for a member the module writes in pages. In a <see cref="ExportPart.Page"/> pass only <see cref="Block"/> may be
/// called. A call that does not fit the pass is a bug and fails the export.
/// </summary>
public interface IExportWriter
{
    ExportFile File { get; }
    ExportPart Part { get; }

    /// <summary>JSON pass: one top-level member, written now. A name may be used once per file.</summary>
    void Member(string name, JsonNode? value);

    /// <summary>
    /// JSON pass: starts a top-level member and returns the writer positioned for its value. The module writes exactly one value (an object or
    /// an array, in as many steps and pages as it likes) before its next call to this writer other than <see cref="YieldAsync"/>.
    /// </summary>
    Utf8JsonWriter BeginMember(string name);

    /// <summary>Page pass: appends one block to the page, in call order.</summary>
    void Block(ExportBlock block);

    /// <summary>Hands what was written so far to the archive and lets the server send it. Call after each page of rows.</summary>
    ValueTask YieldAsync(CancellationToken ct);
}

/// <summary>
/// The closed set of readable blocks (LD-2026-11-29 (7)): no module emits HTML. The constructor is private, so the nested records are the
/// only kinds that can exist; Identity renders each one with every string HTML-encoded and control and bidi format characters removed.
/// </summary>
public abstract record ExportBlock
{
    private ExportBlock() { }

    /// <summary>A heading; <paramref name="Level"/> is 2 to 4 (the page title is level 1 and belongs to Identity).</summary>
    public sealed record Heading(int Level, string Text) : ExportBlock;

    /// <summary>A paragraph of plain text. URLs inside stay plain text.</summary>
    public sealed record Paragraph(string Text) : ExportBlock;

    /// <summary>A bulleted list of plain-text entries. Consecutive lists are drawn as one list, so a module may give a long list in pages.</summary>
    public sealed record BulletList(IReadOnlyList<string> Items) : ExportBlock;

    /// <summary>A transcript-style line with its offset from the start of the lecture, shown as [mm:ss].</summary>
    public sealed record TimedLine(long StartMs, string Text) : ExportBlock;

    /// <summary>A labelled value ("Started", "Consent text version", ...).</summary>
    public sealed record KeyValue(string Key, string Value) : ExportBlock;

    /// <summary>The fixed label "made by AI from your transcript", placed after the heading of an item an AI provider made.</summary>
    public sealed record MadeByAiLabel : ExportBlock;

    /// <summary>The fixed label for an item the Demo stand-in made (a mock, not a language model), placed like <see cref="MadeByAiLabel"/>.</summary>
    public sealed record MadeByDemoLabel : ExportBlock;

    /// <summary>The fixed label for transcript lines copied without AI (a Quick recap of kind Extractive).</summary>
    public sealed record CopiedFromTranscriptLabel : ExportBlock;
}
