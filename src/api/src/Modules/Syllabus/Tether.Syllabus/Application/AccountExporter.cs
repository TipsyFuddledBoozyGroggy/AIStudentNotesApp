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
/// decision audit of the account, including syllabi since deleted.
/// <para>To reuse that mapping, the reads go through a <see cref="SyllabusDbContext"/> made for this call on Identity's connection and joined
/// to its read-only snapshot transaction (never a second connection), with the query filter bound to the exporting user and an explicit
/// <c>user_id</c> condition on every query as well. Each query is buffered to the end before the next. Unlike the route, the export writes no
/// "exported" audit row: the transaction is read-only. AI proposal history, jobs, sync runs, idempotency keys and counters are not read.</para>
/// </summary>
internal sealed class SyllabusAccountExporter(TimeProvider clock, SyllabusETag etags, SyllabusKeys keys, SyllabusOptions options) : IAccountDataExporter
{
    public string Module => "syllabus";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, CancellationToken ct) =>
        new(await ExportSql.ScalarLongAsync(tx,
            "SELECT (SELECT coalesce(sum(octet_length(text)), 0) FROM syllabus.canonical_texts WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(coalesce(octet_length(title), 0)), 0) FROM syllabus.syllabi WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(title) + coalesce(octet_length(notes), 0) + coalesce(octet_length(snippet_text), 0) + coalesce(octet_length(context_text), 0)), 0) FROM syllabus.items WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(coalesce(octet_length(snippet_text), 0) + coalesce(octet_length(context_text), 0)), 0) FROM syllabus.unclaimed_dates WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(title)), 0) FROM syllabus.calendar_events WHERE user_id = @u)", userId, null, ct), 0);

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var n = 0;
        return await ExportSql.RowsAsync(tx, "SELECT id, course_id, title FROM syllabus.syllabi WHERE user_id = @u ORDER BY created_at, id", userId, null,
            r => new ExportItem(ExportItemKind.Syllabus, r.GetGuid(0), r.GetGuid(1), (n++).ToString("D6"), r.IsDBNull(2) ? null : r.GetString(2), null), ct);
    }

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Syllabus) return;
        await using var db = await JoinAsync(tx, userId, ct);
        var user = new ExportingUser(userId);
        var core = new SyllabusCore(db, user, clock, etags, keys, options);
        var sid = item.Id;
        var s = await db.Syllabi.AsNoTracking().SingleAsync(x => x.Id == sid && x.UserId == userId, ct);
        var items = await db.Items.AsNoTracking().Where(i => i.SyllabusId == sid && i.UserId == userId).OrderBy(i => i.SortDate).ThenBy(i => i.Id).Take(options.MaxItems).ToListAsync(ct);
        var unclaimed = await db.Unclaimed.AsNoTracking().Where(u => u.SyllabusId == sid && u.UserId == userId).OrderBy(u => u.SnippetStart).ThenBy(u => u.Id).Take(200).ToListAsync(ct);
        var events = await db.Events.AsNoTracking().Where(e => e.SyllabusId == sid && e.UserId == userId).OrderBy(e => e.StartDate).ThenBy(e => e.Id).Take(options.MaxEventsPerSyllabus).ToListAsync(ct);
        var text = await db.CanonicalTexts.AsNoTracking().Where(c => c.SyllabusId == sid && c.UserId == userId)
            .Select(c => new { c.Text, c.ExtractorVersion, c.CreatedAt }).SingleOrDefaultAsync(ct);
        var audit = await db.Audit.AsNoTracking().Where(a => a.SyllabusId == sid && a.UserId == userId).OrderBy(a => a.OccurredAt).ThenBy(a => a.Id)
            .Select(a => new { a.Action, a.ItemId, a.ItemRevision, a.ItemCount, a.NoticeVersion, a.OccurredAt }).ToListAsync(ct);

        var dto = new ExportDto("syllabus.v1", core.Now(), await core.RepresentAsync(s, ct), await core.RepresentItemsAsync(items, ct),
            [.. unclaimed.Select(u => new UnclaimedDto(WireId.Format(Ids2.Unclaimed, u.Id),
                Mapping.Snippet(u.SnippetStart, u.SnippetEnd, u.SnippetPage, u.SnippetPrecision, u.SnippetText, u.ContextText, u.ContextStart, u.ContextEnd)!))],
            [.. events.Select(e => e.ToDto())]);
        var export = JsonSerializer.SerializeToNode(dto, JsonBody.Out)!;
        writer.AddMember("syllabus", export);
        if (text is not null)
            writer.AddMember("canonicalText", new JsonObject
            {
                ["text"] = text.Text, ["extractorVersion"] = text.ExtractorVersion, ["createdAt"] = JsonValue.Create(text.CreatedAt),
            });
        else if (s.CanonicalTextPurgedAt is { } removed)
            writer.AddMember("canonicalTextRemovedAt", JsonValue.Create(removed));
        writer.AddMember("audit", new JsonArray([.. audit.Select(a => (JsonNode)new JsonObject
        {
            ["action"] = a.Action, ["itemId"] = a.ItemId is { } i ? Ids2.Itm(i) : null, ["itemRevision"] = a.ItemRevision, ["itemCount"] = a.ItemCount,
            ["noticeVersion"] = a.NoticeVersion, ["occurredAt"] = JsonValue.Create(a.OccurredAt),
        })]));

        // ---- the page
        writer.AddBlock(new ExportBlock.KeyValue("Added", ExportText.Instant(s.CreatedAt)));
        writer.AddBlock(new ExportBlock.KeyValue("Status", s.Status));
        writer.AddBlock(new ExportBlock.Paragraph(s.AiSource == "model"
            ? "AI found these items in your syllabus. Check each date against the syllabus itself."
            : "The Demo extractor (a stand-in, not a language model) found these items in your syllabus. Check each date against the syllabus itself."));
        writer.AddBlock(new ExportBlock.Heading(2, "Items"));
        var itemNodes = export["items"]!.AsArray();
        if (itemNodes.Count == 0) writer.AddBlock(new ExportBlock.Paragraph("No items."));
        foreach (var i in itemNodes)
        {
            writer.AddBlock(new ExportBlock.Heading(3, Str(i, "title") is { Length: > 0 } t ? t : "Untitled item"));
            var when = i!["when"];
            writer.AddBlock(new ExportBlock.KeyValue("When", Str(when, "date") is { } d ? d + (Str(when, "time") is { } tm ? " " + tm : "") : "date not known"));
            writer.AddBlock(new ExportBlock.KeyValue("Your decision", Str(i, "decision") ?? ""));
            writer.AddBlock(new ExportBlock.KeyValue("Kind", Str(i, "kind") ?? ""));
            if (Str(i, "notes") is { Length: > 0 } notes) writer.AddBlock(new ExportBlock.KeyValue("Notes", notes));
            if (Str(i["snippet"], "text") is { Length: > 0 } snippet) writer.AddBlock(new ExportBlock.KeyValue("From the syllabus", snippet));
        }
        writer.AddBlock(new ExportBlock.Heading(2, "Dates Tether could not place"));
        var dates = export["unclaimedDates"]!.AsArray().Select(u => Str(u!["snippet"], "text") ?? "").Where(x => x.Length > 0).ToList();
        writer.AddBlock(dates.Count == 0 ? new ExportBlock.Paragraph("None.") : new ExportBlock.BulletList(dates));
        writer.AddBlock(new ExportBlock.Heading(2, "Demo calendar entries"));
        var entries = export["calendarEvents"]!.AsArray()
            .Select(e => $"{Str(e!["start"], "date")}{(Str(e["start"], "time") is { } t ? " " + t : "")}: {Str(e, "title")}").ToList();
        writer.AddBlock(entries.Count == 0 ? new ExportBlock.Paragraph("None. (The Demo calendar is inside Tether; nothing was written to a Google calendar.)")
            : new ExportBlock.BulletList(entries));
        writer.AddBlock(new ExportBlock.Heading(2, "The text Tether read"));
        writer.AddBlock(new ExportBlock.Paragraph(text is not null ? text.Text
            : s.CanonicalTextPurgedAt is { } gone ? $"Removed on {ExportText.Instant(gone)} by the 180-day rule." : "No text was kept for this syllabus."));
        writer.AddBlock(new ExportBlock.Heading(2, "Your decisions"));
        writer.AddBlock(audit.Count == 0 ? new ExportBlock.Paragraph("Nothing yet.")
            : new ExportBlock.BulletList([.. audit.Select(a => $"{ExportText.Instant(a.OccurredAt)}: {ActionWord(a.Action)}")]));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        var audit = await ExportSql.RowsAsync(tx,
            "SELECT syllabus_id, action, item_id, item_revision, item_count, notice_version, occurred_at FROM syllabus.decision_audit WHERE user_id = @u ORDER BY occurred_at, id", userId, null,
            r => new JsonObject
            {
                ["syllabusId"] = Ids2.Syl(r.GetGuid(0)), ["action"] = r.GetString(1), ["itemId"] = r.IsDBNull(2) ? null : Ids2.Itm(r.GetGuid(2)),
                ["itemRevision"] = r.IsDBNull(3) ? null : r.GetInt32(3), ["itemCount"] = r.IsDBNull(4) ? null : r.GetInt32(4),
                ["noticeVersion"] = r.IsDBNull(5) ? null : r.GetString(5), ["occurredAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(6)),
            }, ct);
        writer.AddMember(ExportAccountFile.Records, "syllabus", new JsonObject { ["audit"] = new JsonArray([.. audit]) });
        writer.AddRecordsBlock(new ExportBlock.Heading(2, "Your syllabus decisions"));
        writer.AddRecordsBlock(audit.Count == 0 ? new ExportBlock.Paragraph("Nothing yet.")
            : new ExportBlock.BulletList([.. audit.Select(a => $"{ExportText.Instant(a["occurredAt"]!.GetValue<DateTimeOffset>())}: {ActionWord(a["action"]!.GetValue<string>())}")]));
    }

    /// <summary>A context on the export's own connection, enlisted in its snapshot transaction. Disposing it leaves the connection open.</summary>
    private static async Task<SyllabusDbContext> JoinAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var o = new DbContextOptionsBuilder<SyllabusDbContext>().UseNpgsql(tx.Connection!).Options;
        var db = new SyllabusDbContext(o, new ExportingUser(userId));
        await db.Database.UseTransactionAsync(tx, ct);
        return db;
    }

    private sealed class ExportingUser(Guid id) : ICurrentUser { public Guid? UserId => id; }

    private static string? Str(JsonNode? node, string member) => node?[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string ActionWord(string action) => action switch
    {
        "syllabus_created" => "a syllabus was added", "approved" => "you approved an item", "skipped" => "you skipped an item",
        "undecided" => "you set an item back to undecided", "batch_approved" => "you approved several items at once",
        "synced" => "items were added to the Demo calendar", "sync_removed" => "items were removed from the Demo calendar", "item_deleted" => "an item was deleted",
        "syllabus_deleted" => "a syllabus was deleted", "exported" => "you downloaded a syllabus", _ => action,
    };
}
