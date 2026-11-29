using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Lectures.Application;

/// <summary>
/// Lectures' part of the export (account.v1 section 4; ADR-021 section 3.1). One item per lecture (parent: its course; date: the UTC day it
/// started) with the members <c>lecture</c> (title, state, times, Demo source, the state history) and <c>consent</c> (that lecture's consent
/// records and Start/Pause/Resume/Stop events: versions and times, never consent text); and the account-wide <c>records.json</c> member
/// <c>lectures</c>: the content-free audit and EVERY consent record and event of the account, including those of lectures since deleted,
/// which survive a lecture or course delete (PO-20aw). Every list is read in keyset pages and written as it comes (contract section 4,
/// "Memory"); the records rows are counted in the pre-check. Raw SQL on Identity's read-only snapshot, every statement filtered on
/// <c>user_id</c>. Audio tickets, idempotency keys, the sequence counter and the audit's subject id are never read.
/// </summary>
internal sealed class LecturesAccountExporter : IAccountDataExporter
{
    public string Module => "lectures";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct)
    {
        var bytes = await ExportSql.ScalarLongAsync(tx, "SELECT coalesce(sum(coalesce(octet_length(title), 0)), 0) FROM lectures.lecture_sessions WHERE user_id = @u", userId, null, ct);
        var rows = await ExportSql.ScalarLongAsync(tx,
            "SELECT (SELECT count(*) FROM lectures.audit_events WHERE user_id = @u) + (SELECT count(*) FROM lectures.consent_records WHERE user_id = @u) " +
            "+ (SELECT count(*) FROM lectures.consent_events WHERE user_id = @u)", userId, null, ct);
        return new ExportMeasure(bytes, 0, rows);
    }

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var n = 0;
        return await ExportSql.RowsAsync(tx, "SELECT id, course_id, title, started_at FROM lectures.lecture_sessions WHERE user_id = @u ORDER BY started_at, id", userId, null,
            r => new ExportItem(ExportItemKind.Lecture, r.GetGuid(0), r.GetGuid(1), (n++).ToString("D6"), r.IsDBNull(2) ? null : r.GetString(2),
                DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(3).UtcDateTime)), ct);
    }

    private sealed record Lecture(Guid Id, Guid Course, string? Title, string State, DateTimeOffset Started, DateTimeOffset? Stopped, bool Demo);
    private sealed record History(long Seq, string State, string? Reason, DateTimeOffset At);
    private sealed record ConsentRecord(Guid Id, Guid Lecture, Guid Course, string Kind, string Version, bool Attested, DateTimeOffset At);
    private sealed record ConsentEvent(Guid Id, Guid Record, Guid Lecture, string Kind, string Version, DateTimeOffset At);
    private sealed record Audit(Guid Id, Guid? Lecture, string Action, string? Notice, DateTimeOffset At, string? Title, DateTimeOffset? Started);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        var l = (await ExportSql.RowsAsync(tx,
            "SELECT id, course_id, title, state, started_at, stopped_at, demo_source FROM lectures.lecture_sessions WHERE id = @id AND user_id = @u", userId, item.Id,
            r => new Lecture(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4),
                r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.GetBoolean(6)), ct)).Single();

        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("lecture");
            json.WriteStartObject();
            json.WriteString("id", l.Id.ToString("D"));
            json.WriteString("courseId", l.Course.ToString("D"));
            if (l.Title is null) json.WriteNull("title"); else json.WriteString("title", l.Title);
            json.WriteString("state", l.State);
            json.WriteString("startedAt", l.Started);
            if (l.Stopped is { } s) json.WriteString("stoppedAt", s); else json.WriteNull("stoppedAt");
            json.WriteBoolean("demoSource", l.Demo);
            json.WriteStartArray("stateHistory");
            await HistoryPagesAsync(tx, userId, item.Id, async page =>
            {
                foreach (var h in page)
                    new JsonObject { ["seq"] = h.Seq, ["state"] = h.State, ["reason"] = h.Reason, ["occurredAt"] = JsonValue.Create(h.At) }.WriteTo(json);
                await writer.YieldAsync(ct);
            }, ct);
            json.WriteEndArray();
            json.WriteEndObject();

            json = writer.BeginMember("consent");
            json.WriteStartObject();
            json.WriteStartArray("records");
            await RecordPagesAsync(tx, userId, item.Id, async page => { foreach (var c in page) RecordNode(c, withLinks: false).WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteStartArray("events");
            await EventPagesAsync(tx, userId, item.Id, async page => { foreach (var e in page) EventNode(e, withLecture: false).WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        writer.Block(new ExportBlock.KeyValue("Started", ExportText.Instant(l.Started)));
        writer.Block(new ExportBlock.KeyValue("Stopped", l.Stopped is { } st ? ExportText.Instant(st)
            : "not stopped: it was still recording when this copy was made, so it is copied up to that moment"));
        writer.Block(new ExportBlock.KeyValue("State", StateWord(l.State)));
        writer.Block(new ExportBlock.KeyValue("Audio", l.Demo ? "the Demo source replay (no microphone)" : "your microphone"));
        writer.Block(new ExportBlock.Heading(2, "Recording consent"));
        var any = false;
        await RecordPagesAsync(tx, userId, item.Id, async page =>
        {
            foreach (var c in page) { any = true; writer.Block(new ExportBlock.KeyValue("You agreed to record", $"{ExportText.Instant(c.At)} (consent text version {c.Version})")); }
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("No consent record is kept for this lecture."));
        await EventPagesAsync(tx, userId, item.Id, async page =>
        {
            writer.Block(new ExportBlock.BulletList([.. page.Select(e => $"{ExportText.Instant(e.At)}: {ConsentWord(e.Kind)}")]));
            await writer.YieldAsync(ct);
        }, ct);
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Records) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("lectures");
            json.WriteStartObject();
            json.WriteStartArray("audit");
            await AuditPagesAsync(tx, userId, async page =>
            {
                foreach (var a in page)
                    new JsonObject { ["lectureId"] = a.Lecture?.ToString("D"), ["action"] = a.Action, ["noticeVersion"] = a.Notice, ["occurredAt"] = JsonValue.Create(a.At) }.WriteTo(json);
                await writer.YieldAsync(ct);
            }, ct);
            json.WriteEndArray();
            json.WriteStartArray("consentRecords");
            await RecordPagesAsync(tx, userId, null, async page => { foreach (var c in page) RecordNode(c, withLinks: true).WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteStartArray("consentEvents");
            await EventPagesAsync(tx, userId, null, async page => { foreach (var e in page) EventNode(e, withLecture: true).WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        writer.Block(new ExportBlock.Heading(2, "Your lectures: what happened and when"));
        var any = false;
        await AuditPagesAsync(tx, userId, async page =>
        {
            any = true;
            writer.Block(new ExportBlock.BulletList([.. page.Select(a =>
                $"{ExportText.Instant(a.At)}: {ActionWord(a.Action)}, {Which(a)}" + (a.Notice is { } n ? $" (notice version {n})" : ""))]));
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("Nothing yet."));
        writer.Block(new ExportBlock.Heading(2, "Recording consent"));
        any = false;
        await EventPagesAsync(tx, userId, null, async page =>
        {
            any = true;
            writer.Block(new ExportBlock.BulletList([.. page.Select(e => $"{ExportText.Instant(e.At)}: {ConsentWord(e.Kind)} (consent text version {e.Version})")]));
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("Nothing yet."));
    }

    // ---- keyset pages, each read to the end before it is handed on

    private static async Task HistoryPagesAsync(DbTransaction tx, Guid userId, Guid lecture, Func<List<History>, Task> onPage, CancellationToken ct)
    {
        long after = 0;
        while (true)
        {
            var page = await ExportSql.RowsAsync(tx,
                "SELECT seq, state, reason, occurred_at FROM lectures.session_events WHERE session_id = @id AND user_id = @u AND seq > @after ORDER BY seq LIMIT @page",
                userId, lecture, r => new History(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)), ct,
                ("after", after), ("page", ExportSql.PageSize));
            if (page.Count > 0) await onPage(page);
            if (page.Count < ExportSql.PageSize) return;
            after = page[^1].Seq;
        }
    }

    private static Task RecordPagesAsync(DbTransaction tx, Guid userId, Guid? lecture, Func<List<ConsentRecord>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT id, session_id, course_id, kind, text_version, course_attested, acknowledged_at FROM lectures.consent_records WHERE user_id = @u " +
            (lecture is null ? "" : "AND session_id = @id ") + "AND (acknowledged_at, id) > (@after_t, @after_id) ORDER BY acknowledged_at, id LIMIT @page", userId, lecture,
            r => new ConsentRecord(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetFieldValue<DateTimeOffset>(6)),
            c => (c.At, c.Id), onPage, ct);

    private static Task EventPagesAsync(DbTransaction tx, Guid userId, Guid? lecture, Func<List<ConsentEvent>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT id, consent_record_id, session_id, kind, text_version, occurred_at FROM lectures.consent_events WHERE user_id = @u " +
            (lecture is null ? "" : "AND session_id = @id ") + "AND (occurred_at, id) > (@after_t, @after_id) ORDER BY occurred_at, id LIMIT @page", userId, lecture,
            r => new ConsentEvent(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)),
            e => (e.At, e.Id), onPage, ct);

    private static Task AuditPagesAsync(DbTransaction tx, Guid userId, Func<List<Audit>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT a.id, a.session_id, a.action, a.notice_version, a.occurred_at, l.title, l.started_at FROM lectures.audit_events a " +
            "LEFT JOIN lectures.lecture_sessions l ON l.id = a.session_id AND l.user_id = a.user_id " +
            "WHERE a.user_id = @u AND (a.occurred_at, a.id) > (@after_t, @after_id) ORDER BY a.occurred_at, a.id LIMIT @page", userId, null,
            r => new Audit(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetFieldValue<DateTimeOffset>(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6)),
            a => (a.At, a.Id), onPage, ct);

    private static JsonObject RecordNode(ConsentRecord c, bool withLinks)
    {
        var o = new JsonObject { ["id"] = c.Id.ToString("D") };
        if (withLinks) { o["lectureId"] = c.Lecture.ToString("D"); o["courseId"] = c.Course.ToString("D"); }
        o["kind"] = c.Kind; o["textVersion"] = c.Version; o["courseAttested"] = c.Attested; o["acknowledgedAt"] = JsonValue.Create(c.At);
        return o;
    }

    private static JsonObject EventNode(ConsentEvent e, bool withLecture)
    {
        var o = new JsonObject { ["id"] = e.Id.ToString("D"), ["consentRecordId"] = e.Record.ToString("D") };
        if (withLecture) o["lectureId"] = e.Lecture.ToString("D");
        o["kind"] = e.Kind; o["textVersion"] = e.Version; o["occurredAt"] = JsonValue.Create(e.At);
        return o;
    }

    /// <summary>Which lecture a record line is about (AXR-11), by title and start date, or that it has since been deleted.</summary>
    private static string Which(Audit a) =>
        a.Lecture is null ? "no lecture" : a.Started is { } s
            ? $"lecture \"{(a.Title is { Length: > 0 } t ? t : "Untitled lecture")}\" of {s.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : "a lecture since deleted";

    private static string StateWord(string state) => state switch
    {
        "Active" => "recording", "Paused" => "paused", "Stopped" => "stopped", "Failed" => "stopped by a fault", _ => "in another state",
    };

    private static string ConsentWord(string kind) => kind switch
    {
        "Start" => "you started recording", "Pause" => "recording paused", "Resume" => "recording resumed", "Stop" => "recording stopped", _ => "a consent event",
    };

    private static string ActionWord(string action) => action switch
    {
        "session.start" => "a lecture started", "session.pause" => "a lecture was paused", "session.resume" => "a lecture was resumed",
        "session.stop" => "a lecture stopped", "session.delete" => "a lecture was deleted", "audio_ticket.issued" => "an audio connection was opened",
        "audio_ticket.rejected" => "an audio connection was refused", "notes.requested" => "you asked for notes", _ => "something happened",
    };
}
