using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Lectures.Application;

/// <summary>
/// Lectures' part of the export (account.v1 section 4; ADR-021 section 3.1). One item per lecture (parent: its course; date: the UTC day it
/// started) with the members <c>lecture</c> (title, state, times, Demo source, the state history) and <c>consent</c> (that lecture's consent
/// records and Start/Pause/Resume/Stop events: versions and times, never consent text); and the account-wide <c>records.json</c> member
/// <c>lectures</c>: the content-free audit and EVERY consent record and event of the account, including those of lectures since deleted,
/// which survive a lecture or course delete (PO-20aw). Raw SQL on Identity's read-only snapshot, every statement filtered on <c>user_id</c>;
/// each query is read to the end and its reader closed before the next. Audio tickets, idempotency keys, the sequence counter and the audit's
/// subject id are never read.
/// </summary>
internal sealed class LecturesAccountExporter : IAccountDataExporter
{
    public string Module => "lectures";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var bytes = await ExportSql.ScalarLongAsync(tx, "SELECT coalesce(sum(coalesce(octet_length(title), 0)), 0) FROM lectures.lecture_sessions WHERE user_id = @u", userId, null, ct);
        return new ExportMeasure(bytes, 0);
    }

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var n = 0;
        return await ExportSql.RowsAsync(tx, "SELECT id, course_id, title, started_at FROM lectures.lecture_sessions WHERE user_id = @u ORDER BY started_at, id", userId, null,
            r => new ExportItem(ExportItemKind.Lecture, r.GetGuid(0), r.GetGuid(1), (n++).ToString("D6"), r.IsDBNull(2) ? null : r.GetString(2),
                DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(3).UtcDateTime)), ct);
    }

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        var lecture = (await ExportSql.RowsAsync(tx,
            "SELECT id, course_id, title, state, started_at, stopped_at, demo_source FROM lectures.lecture_sessions WHERE id = @id AND user_id = @u", userId, item.Id,
            r => new
            {
                Id = r.GetGuid(0), Course = r.GetGuid(1), Title = r.IsDBNull(2) ? null : r.GetString(2), State = r.GetString(3),
                Started = r.GetFieldValue<DateTimeOffset>(4), Stopped = r.IsDBNull(5) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(5), Demo = r.GetBoolean(6),
            }, ct)).Single();
        var history = await ExportSql.RowsAsync(tx,
            "SELECT seq, state, reason, occurred_at FROM lectures.session_events WHERE session_id = @id AND user_id = @u ORDER BY seq", userId, item.Id,
            r => (Seq: r.GetInt64(0), State: r.GetString(1), Reason: r.IsDBNull(2) ? null : r.GetString(2), At: r.GetFieldValue<DateTimeOffset>(3)), ct);
        var records = await ExportSql.RowsAsync(tx,
            "SELECT id, kind, text_version, course_attested, acknowledged_at FROM lectures.consent_records WHERE session_id = @id AND user_id = @u ORDER BY acknowledged_at, id", userId, item.Id,
            r => (Id: r.GetGuid(0), Kind: r.GetString(1), Version: r.GetString(2), Attested: r.GetBoolean(3), At: r.GetFieldValue<DateTimeOffset>(4)), ct);
        var events = await ExportSql.RowsAsync(tx,
            "SELECT id, consent_record_id, kind, text_version, occurred_at FROM lectures.consent_events WHERE session_id = @id AND user_id = @u ORDER BY occurred_at, id", userId, item.Id,
            r => (Id: r.GetGuid(0), Record: r.GetGuid(1), Kind: r.GetString(2), Version: r.GetString(3), At: r.GetFieldValue<DateTimeOffset>(4)), ct);

        writer.AddMember("lecture", new JsonObject
        {
            ["id"] = lecture.Id.ToString("D"),
            ["courseId"] = lecture.Course.ToString("D"),
            ["title"] = lecture.Title,
            ["state"] = lecture.State,
            ["startedAt"] = JsonValue.Create(lecture.Started),
            ["stoppedAt"] = lecture.Stopped is { } s ? JsonValue.Create(s) : null,
            ["demoSource"] = lecture.Demo,
            ["stateHistory"] = new JsonArray([.. history.Select(h => (JsonNode)new JsonObject
            {
                ["seq"] = h.Seq, ["state"] = h.State, ["reason"] = h.Reason, ["occurredAt"] = JsonValue.Create(h.At),
            })]),
        });
        writer.AddMember("consent", new JsonObject
        {
            ["records"] = new JsonArray([.. records.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id.ToString("D"), ["kind"] = c.Kind, ["textVersion"] = c.Version, ["courseAttested"] = c.Attested, ["acknowledgedAt"] = JsonValue.Create(c.At),
            })]),
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode)new JsonObject
            {
                ["id"] = e.Id.ToString("D"), ["consentRecordId"] = e.Record.ToString("D"), ["kind"] = e.Kind, ["textVersion"] = e.Version, ["occurredAt"] = JsonValue.Create(e.At),
            })]),
        });

        writer.AddBlock(new ExportBlock.KeyValue("Started", ExportText.Instant(lecture.Started)));
        writer.AddBlock(new ExportBlock.KeyValue("Stopped", lecture.Stopped is { } st ? ExportText.Instant(st)
            : "not stopped: it was still recording when this copy was made, so it is copied up to that moment"));
        writer.AddBlock(new ExportBlock.KeyValue("State", StateWord(lecture.State)));
        writer.AddBlock(new ExportBlock.KeyValue("Audio", lecture.Demo ? "the Demo source replay (no microphone)" : "your microphone"));
        writer.AddBlock(new ExportBlock.Heading(2, "Recording consent"));
        if (records.Count == 0) writer.AddBlock(new ExportBlock.Paragraph("No consent record is kept for this lecture."));
        foreach (var c in records)
            writer.AddBlock(new ExportBlock.KeyValue("You agreed to record", $"{ExportText.Instant(c.At)} (consent text version {c.Version})"));
        if (events.Count > 0)
            writer.AddBlock(new ExportBlock.BulletList([.. events.Select(e => $"{ExportText.Instant(e.At)}: {ConsentWord(e.Kind)}")]));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        var audit = await ExportSql.RowsAsync(tx,
            "SELECT session_id, action, notice_version, occurred_at FROM lectures.audit_events WHERE user_id = @u ORDER BY occurred_at, id", userId, null,
            r => (Lecture: r.IsDBNull(0) ? (Guid?)null : r.GetGuid(0), Action: r.GetString(1), Notice: r.IsDBNull(2) ? null : r.GetString(2), At: r.GetFieldValue<DateTimeOffset>(3)), ct);
        var records = await ExportSql.RowsAsync(tx,
            "SELECT id, session_id, course_id, kind, text_version, course_attested, acknowledged_at FROM lectures.consent_records WHERE user_id = @u ORDER BY acknowledged_at, id", userId, null,
            r => (Id: r.GetGuid(0), Lecture: r.GetGuid(1), Course: r.GetGuid(2), Kind: r.GetString(3), Version: r.GetString(4), Attested: r.GetBoolean(5), At: r.GetFieldValue<DateTimeOffset>(6)), ct);
        var events = await ExportSql.RowsAsync(tx,
            "SELECT id, consent_record_id, session_id, kind, text_version, occurred_at FROM lectures.consent_events WHERE user_id = @u ORDER BY occurred_at, id", userId, null,
            r => (Id: r.GetGuid(0), Record: r.GetGuid(1), Lecture: r.GetGuid(2), Kind: r.GetString(3), Version: r.GetString(4), At: r.GetFieldValue<DateTimeOffset>(5)), ct);

        writer.AddMember(ExportAccountFile.Records, "lectures", new JsonObject
        {
            ["audit"] = new JsonArray([.. audit.Select(a => (JsonNode)new JsonObject
            {
                ["lectureId"] = a.Lecture?.ToString("D"), ["action"] = a.Action, ["noticeVersion"] = a.Notice, ["occurredAt"] = JsonValue.Create(a.At),
            })]),
            ["consentRecords"] = new JsonArray([.. records.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id.ToString("D"), ["lectureId"] = c.Lecture.ToString("D"), ["courseId"] = c.Course.ToString("D"), ["kind"] = c.Kind,
                ["textVersion"] = c.Version, ["courseAttested"] = c.Attested, ["acknowledgedAt"] = JsonValue.Create(c.At),
            })]),
            ["consentEvents"] = new JsonArray([.. events.Select(e => (JsonNode)new JsonObject
            {
                ["id"] = e.Id.ToString("D"), ["consentRecordId"] = e.Record.ToString("D"), ["lectureId"] = e.Lecture.ToString("D"), ["kind"] = e.Kind,
                ["textVersion"] = e.Version, ["occurredAt"] = JsonValue.Create(e.At),
            })]),
        });

        writer.AddRecordsBlock(new ExportBlock.Heading(2, "Your lectures: what happened and when"));
        writer.AddRecordsBlock(audit.Count == 0 ? new ExportBlock.Paragraph("Nothing yet.")
            : new ExportBlock.BulletList([.. audit.Select(a => $"{ExportText.Instant(a.At)}: {ActionWord(a.Action)}" + (a.Notice is { } n ? $" (notice version {n})" : ""))]));
        writer.AddRecordsBlock(new ExportBlock.Heading(2, "Recording consent"));
        writer.AddRecordsBlock(events.Count == 0 ? new ExportBlock.Paragraph("Nothing yet.")
            : new ExportBlock.BulletList([.. events.Select(e => $"{ExportText.Instant(e.At)}: {ConsentWord(e.Kind)} (consent text version {e.Version})")]));
    }

    private static string StateWord(string state) => state switch
    {
        "Active" => "recording", "Paused" => "paused", "Stopped" => "stopped", "Failed" => "stopped by a fault", _ => state,
    };

    private static string ConsentWord(string kind) => kind switch
    {
        "Start" => "you started recording", "Pause" => "recording paused", "Resume" => "recording resumed", "Stop" => "recording stopped", _ => kind,
    };

    private static string ActionWord(string action) => action switch
    {
        "session.start" => "a lecture started", "session.pause" => "a lecture was paused", "session.resume" => "a lecture was resumed",
        "session.stop" => "a lecture stopped", "session.delete" => "a lecture was deleted", "audio_ticket.issued" => "an audio connection was opened",
        "audio_ticket.rejected" => "an audio connection was refused", "notes.requested" => "you asked for notes", _ => action,
    };
}
