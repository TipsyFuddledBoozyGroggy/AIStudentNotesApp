using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tether.SharedKernel;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Http;
using Tether.SharedKernel.Text;
using Tether.Syllabus.Domain;
using Tether.Syllabus.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Tether.Syllabus.Application;

/// <summary>
/// Syllabus' part of the export (account.v1 section 4; ADR-021 section 3.1). One item per syllabus (parent: its course) whose JSON file has
/// <c>syllabus</c> (the existing syllabus.v1 syllabus-export document, built by the same mapping as <c>GET /syllabi/{id}/export</c>, so the two
/// can never drift), <c>canonicalText</c> while the text is kept or <c>canonicalTextRemovedAt</c> once the retention rule removed it, and
/// <c>audit</c> (the decision record; its keyed content hash is never read); plus the <c>records.json</c> member <c>syllabus</c>, the whole
/// decision audit of the account, including syllabi since deleted (read in pages, counted in the pre-check).
/// <para>To reuse that mapping, the reads go through a <see cref="SyllabusDbContext"/> made for this call on Identity's connection and joined
/// to its read-only snapshot transaction (never a second connection). Its query filter is bound to the exporting user. The queries written
/// here also carry an explicit <c>user_id</c> condition; the four reused from <see cref="SyllabusCore"/> (the counts and the alternative dates)
/// rely on that filter and on syllabus and item ids that were already read for this user (pinned by AccountExportModuleTests). Each query is
/// buffered to the end before the next. A syllabus is bounded by the write caps (300 items, 200 unclaimed dates, 1,000 events, 50,000
/// characters of text), so one syllabus file is written as one node. The export writes no "exported" audit row: the transaction is read-only.
/// AI proposal history, jobs, sync runs, idempotency keys and counters are not read.</para>
/// <para>Page wording (AXR-02, AXR-11; DRAFT): every item says who made it ("Found by AI in your syllabus", "Found by the Demo extractor in
/// your syllabus (a stand-in, not a language model)", "Entered by you", each "then edited by you" when edited); values are shown as words.</para>
/// </summary>
internal sealed class SyllabusAccountExporter(TimeProvider clock, SyllabusETag etags, SyllabusKeys keys, SyllabusOptions options) : IAccountDataExporter
{
    public string Module => "syllabus";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct)
    {
        var ids = items.Where(i => i.Kind == ExportItemKind.Syllabus).Select(i => i.Id).ToArray();
        var bytes = ids.Length == 0 ? 0 : await ExportSql.ScalarLongAsync(tx,
            "SELECT (SELECT coalesce(sum(octet_length(text)), 0) FROM syllabus.canonical_texts WHERE syllabus_id = ANY(@ids) AND user_id = @u) " +
            "+ (SELECT coalesce(sum(coalesce(octet_length(title), 0)), 0) FROM syllabus.syllabi WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(title) + coalesce(octet_length(notes), 0) + coalesce(octet_length(snippet_text), 0) + coalesce(octet_length(context_text), 0)), 0) FROM syllabus.items WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(coalesce(octet_length(snippet_text), 0) + coalesce(octet_length(context_text), 0)), 0) FROM syllabus.unclaimed_dates WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(title)), 0) FROM syllabus.calendar_events WHERE user_id = @u)", userId, null, ct, ("ids", ids));
        var rows = await ExportSql.ScalarLongAsync(tx, "SELECT count(*) FROM syllabus.decision_audit WHERE user_id = @u", userId, null, ct);
        return new ExportMeasure(bytes, 0, rows);
    }

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var n = 0;
        return await ExportSql.RowsAsync(tx, "SELECT id, course_id, title FROM syllabus.syllabi WHERE user_id = @u ORDER BY created_at, id", userId, null,
            r => new ExportItem(ExportItemKind.Syllabus, r.GetGuid(0), r.GetGuid(1), (n++).ToString("D6"), r.IsDBNull(2) ? null : r.GetString(2), null), ct);
    }

    private sealed record Loaded(SyllabusDoc Syllabus, JsonNode Export, (string Text, string ExtractorVersion, DateTimeOffset CreatedAt)? Text);

    private async Task<Loaded> LoadAsync(DbTransaction tx, Guid userId, Guid sid, CancellationToken ct)
    {
        await using var db = await JoinAsync(tx, userId, ct);
        var core = new SyllabusCore(db, new ExportingUser(userId), clock, etags, keys, options);
        var s = await db.Syllabi.AsNoTracking().SingleAsync(x => x.Id == sid && x.UserId == userId, ct);
        var items = await db.Items.AsNoTracking().Where(i => i.SyllabusId == sid && i.UserId == userId).OrderBy(i => i.SortDate).ThenBy(i => i.Id).Take(options.MaxItems).ToListAsync(ct);
        var unclaimed = await db.Unclaimed.AsNoTracking().Where(u => u.SyllabusId == sid && u.UserId == userId).OrderBy(u => u.SnippetStart).ThenBy(u => u.Id).Take(200).ToListAsync(ct);
        var events = await db.Events.AsNoTracking().Where(e => e.SyllabusId == sid && e.UserId == userId).OrderBy(e => e.StartDate).ThenBy(e => e.Id).Take(options.MaxEventsPerSyllabus).ToListAsync(ct);
        var text = await db.CanonicalTexts.AsNoTracking().Where(c => c.SyllabusId == sid && c.UserId == userId)
            .Select(c => new { c.Text, c.ExtractorVersion, c.CreatedAt }).SingleOrDefaultAsync(ct);
        var dto = new ExportDto("syllabus.v1", core.Now(), await core.RepresentAsync(s, ct), await core.RepresentItemsAsync(items, ct),
            [.. unclaimed.Select(u => new UnclaimedDto(WireId.Format(Ids2.Unclaimed, u.Id),
                Mapping.Snippet(u.SnippetStart, u.SnippetEnd, u.SnippetPage, u.SnippetPrecision, u.SnippetText, u.ContextText, u.ContextStart, u.ContextEnd)!))],
            [.. events.Select(e => e.ToDto())]);
        return new Loaded(s, JsonSerializer.SerializeToNode(dto, JsonBody.Out)!, text is null ? null : (text.Text, text.ExtractorVersion, text.CreatedAt));
    }

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Syllabus) return;
        var l = await LoadAsync(tx, userId, item.Id, ct);
        if (writer.Part == ExportPart.Json)
        {
            writer.Member("syllabus", l.Export);
            if (l.Text is { } t)
                writer.Member("canonicalText", new JsonObject { ["text"] = t.Text, ["extractorVersion"] = t.ExtractorVersion, ["createdAt"] = JsonValue.Create(t.CreatedAt) });
            else if (l.Syllabus.CanonicalTextPurgedAt is { } removed)
                writer.Member("canonicalTextRemovedAt", JsonValue.Create(removed));
            var json = writer.BeginMember("audit");
            json.WriteStartArray();
            await AuditPagesAsync(tx, userId, item.Id, async page => { foreach (var a in page) a.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            return;
        }

        var s = l.Syllabus;
        writer.Block(new ExportBlock.KeyValue("Added", ExportText.Instant(s.CreatedAt)));
        writer.Block(new ExportBlock.KeyValue("Status", StatusWord(s.Status)));
        writer.Block(new ExportBlock.Paragraph("Each item says who found it or entered it. Check each date against the syllabus itself."));
        writer.Block(new ExportBlock.Heading(2, "Items"));
        var itemNodes = Arr(l.Export["items"]).ToList();
        if (itemNodes.Count == 0) writer.Block(new ExportBlock.Paragraph("No items."));
        foreach (var i in itemNodes)
        {
            writer.Block(new ExportBlock.Heading(3, Str(i, "title") is { Length: > 0 } title ? title : "Untitled item"));
            writer.Block(new ExportBlock.KeyValue("Origin", OriginLine(Str(i, "origin"), Bool(i, "edited"), s.AiSource)));
            writer.Block(new ExportBlock.KeyValue("When", WhenLine(Get(i, "when"))));
            writer.Block(new ExportBlock.KeyValue("Your decision", DecisionWord(Str(i, "decision"))));
            writer.Block(new ExportBlock.KeyValue("Kind", KindWord(Str(i, "kind"))));
            if (Str(i, "notes") is { Length: > 0 } notes) writer.Block(new ExportBlock.KeyValue("Notes", notes));
            if (Str(Get(i, "snippet"), "text") is { Length: > 0 } snippet) writer.Block(new ExportBlock.KeyValue("From the syllabus", snippet));
        }
        writer.Block(new ExportBlock.Heading(2, "Dates Tether could not place"));
        var dates = Arr(l.Export["unclaimedDates"]).Select(u => Str(Get(u, "snippet"), "text") ?? "").Where(x => x.Length > 0).ToList();
        writer.Block(dates.Count == 0 ? new ExportBlock.Paragraph("None.") : new ExportBlock.BulletList(dates));
        writer.Block(new ExportBlock.Heading(2, "Demo calendar entries"));
        var entries = Arr(l.Export["calendarEvents"])
            .Select(e => $"{Str(Get(e, "start"), "date")}{(Str(Get(e, "start"), "time") is { } tm ? " " + tm : "")}: {Str(e, "title")}").ToList();
        writer.Block(entries.Count == 0 ? new ExportBlock.Paragraph("None. (The Demo calendar is inside Tether; nothing was written to a Google calendar.)")
            : new ExportBlock.BulletList(entries));
        writer.Block(new ExportBlock.Heading(2, "The text Tether read"));
        writer.Block(new ExportBlock.Paragraph(l.Text is { } kept ? kept.Text
            : s.CanonicalTextPurgedAt is { } gone ? $"Removed on {ExportText.Instant(gone)} by the 180-day rule." : "No text was kept for this syllabus."));
        writer.Block(new ExportBlock.Heading(2, "Your decisions"));
        var any = false;
        await AuditPagesAsync(tx, userId, item.Id, async page =>
        {
            any = true;
            writer.Block(new ExportBlock.BulletList([.. page.Select(a => $"{ExportText.Instant(a.At)}: {ActionWord(a.Action)}")]));
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("Nothing yet."));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Records) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("syllabus");
            json.WriteStartObject();
            json.WriteStartArray("audit");
            await AuditPagesAsync(tx, userId, null, async page =>
            {
                foreach (var a in page) { a.Node["syllabusId"] = Ids2.Syl(a.Syllabus); Reorder(a.Node).WriteTo(json); }
                await writer.YieldAsync(ct);
            }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }
        writer.Block(new ExportBlock.Heading(2, "Your syllabus decisions"));
        var any = false;
        await AuditPagesAsync(tx, userId, null, async page =>
        {
            any = true;
            writer.Block(new ExportBlock.BulletList([.. page.Select(a => $"{ExportText.Instant(a.At)}: {ActionWord(a.Action)}, {Which(a)}")]));
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("Nothing yet."));
    }

    private sealed record AuditRow(Guid Id, Guid Syllabus, string Action, DateTimeOffset At, string? Title, JsonObject Node);

    /// <summary>The decision audit in keyset pages; <paramref name="syllabus"/> narrows it to one syllabus. The title is joined in for the records page.</summary>
    private static Task AuditPagesAsync(DbTransaction tx, Guid userId, Guid? syllabus, Func<List<AuditRow>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT a.id, a.syllabus_id, a.action, a.item_id, a.item_revision, a.item_count, a.notice_version, a.occurred_at, s.title, s.id IS NOT NULL " +
            "FROM syllabus.decision_audit a LEFT JOIN syllabus.syllabi s ON s.id = a.syllabus_id AND s.user_id = a.user_id WHERE a.user_id = @u " +
            (syllabus is null ? "" : "AND a.syllabus_id = @id ") + "AND (a.occurred_at, a.id) > (@after_t, @after_id) ORDER BY a.occurred_at, a.id LIMIT @page", userId, syllabus,
            r => new AuditRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(7),
                r.GetBoolean(9) ? (r.IsDBNull(8) ? "" : r.GetString(8)) : null, new JsonObject
                {
                    ["action"] = r.GetString(2), ["itemId"] = r.IsDBNull(3) ? null : Ids2.Itm(r.GetGuid(3)), ["itemRevision"] = r.IsDBNull(4) ? null : r.GetInt32(4),
                    ["itemCount"] = r.IsDBNull(5) ? null : r.GetInt32(5), ["noticeVersion"] = r.IsDBNull(6) ? null : r.GetString(6),
                    ["occurredAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(7)),
                }), a => (a.At, a.Id), onPage, ct);

    /// <summary>records.json lists the syllabus id first, as its schema does.</summary>
    private static JsonObject Reorder(JsonObject o)
    {
        var copy = new JsonObject { ["syllabusId"] = o["syllabusId"]!.DeepClone() };
        foreach (var (k, v) in o) if (k != "syllabusId") copy[k] = v?.DeepClone();
        return copy;
    }

    /// <summary>A context on the export's own connection, enlisted in its snapshot transaction. Disposing it leaves the connection open.</summary>
    internal static async Task<SyllabusDbContext> JoinAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var o = new DbContextOptionsBuilder<SyllabusDbContext>().UseNpgsql(tx.Connection!).Options;
        var db = new SyllabusDbContext(o, new ExportingUser(userId));
        await db.Database.UseTransactionAsync(tx, ct);
        return db;
    }

    internal sealed class ExportingUser(Guid id) : ICurrentUser { public Guid? UserId => id; }

    // ---- words for stored values (AXR-11): never a raw enum on a page

    private static string OriginLine(string? origin, bool edited, string aiSource)
    {
        var found = origin switch
        {
            "student" => "Entered by you",
            "ai" when aiSource == "model" => "Found by AI in your syllabus",
            "ai" => "Found by the Demo extractor in your syllabus (a stand-in, not a language model)",
            _ => "Added to your syllabus",
        };
        return edited && origin != "student" ? found + ", then edited by you" : found;
    }

    private static string WhenLine(JsonNode? when)
    {
        if (Str(when, "date") is { } d) return d + (Str(when, "time") is { } t ? " " + t : "") + (Str(when, "endDate") is { } e && e != d ? " to " + e : "");
        var alternatives = Arr(Get(when, "alternatives")).Select(a => Str(a, "date") is { } ad ? ad + (Str(a, "time") is { } at ? " " + at : "") : null).OfType<string>().ToList();
        if (alternatives.Count > 0) return "not settled: the syllabus gives " + string.Join(" or ", alternatives);
        return Str(when, "status") == "not_applicable" ? "no date (not a dated item)" : "date not known";
    }

    private static string DecisionWord(string? d) => d switch
    {
        "approved" => "approved", "skipped" => "skipped", "undecided" => "not decided yet", _ => "not recorded",
    };

    private static string KindWord(string? k) => k switch
    {
        "assignment" => "assignment", "exam" => "exam or quiz", "reading" => "reading", "office_hours" => "office hours", "policy" => "course policy",
        _ => "other",
    };

    private static string StatusWord(string s) => s switch
    {
        "queued" or "extracting" or "proposing" => "still being read when this copy was made", "ready" => "read",
        "needs_text" => "Tether could not read text in it", "partial" => "partly read", "failed" => "could not be read", _ => "in another state",
    };

    private static string Which(AuditRow a) => a.Title is null ? "a syllabus since deleted" : $"syllabus \"{(a.Title.Length > 0 ? a.Title : "Untitled syllabus")}\"";

    private static string ActionWord(string action) => action switch
    {
        "syllabus_created" => "a syllabus was added", "approved" => "you approved an item", "skipped" => "you skipped an item",
        "undecided" => "you set an item back to not decided", "batch_approved" => "you approved several items at once",
        "synced" => "items were added to the Demo calendar", "sync_removed" => "items were removed from the Demo calendar", "item_deleted" => "an item was deleted",
        "syllabus_deleted" => "a syllabus was deleted", "exported" => "you downloaded a syllabus", _ => "a syllabus action",
    };

    private static string? Str(JsonNode? node, string member) => node is JsonObject o && o[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool Bool(JsonNode? node, string member) => node is JsonObject o && o[member] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static IEnumerable<JsonNode?> Arr(JsonNode? node) => node is JsonArray a ? a : [];

    /// <summary>A member of an object, or null for anything that is not an object (indexing a JsonValue or JsonArray by name throws).</summary>
    private static JsonNode? Get(JsonNode? node, string member) => node is JsonObject o ? o[member] : null;
}
