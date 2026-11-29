using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Transcript.Application;

/// <summary>
/// Transcript's part of the export (account.v1 section 4; ADR-021 section 3.1): the lecture member <c>transcript</c>, every stored event in seq
/// order (final segments, corrections that keep the final they correct, gaps with their reason), and the page's transcript with [mm:ss]
/// offsets, each final shown in its latest corrected wording and each gap as "audio unavailable". Its measure carries the transcript text and
/// the row count of the largest lecture (the 20,000-row cap), read through the listed lecture ids on the <c>(session_id, seq)</c> key, never a
/// scan by user (AXR-03). Events are read and written in pages of <see cref="ExportSql.PageSize"/> (contract section 4, "Memory"). Partial
/// segments are never stored; the accepted-audio counter is not exported. Raw SQL on Identity's read-only snapshot, filtered on <c>user_id</c>.
/// </summary>
internal sealed class TranscriptAccountExporter : IAccountDataExporter
{
    public string Module => "transcript";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct)
    {
        var ids = items.Where(i => i.Kind == ExportItemKind.Lecture).Select(i => i.Id).ToArray();
        if (ids.Length == 0) return ExportMeasure.None;
        var row = await ExportSql.RowsAsync(tx,
            "SELECT coalesce(sum(b), 0), coalesce(max(n), 0) FROM (SELECT sum(coalesce(octet_length(text), 0)) AS b, count(*) AS n " +
            "FROM transcript.transcript_events WHERE session_id = ANY(@ids) AND user_id = @u GROUP BY session_id) per_lecture", userId, null,
            r => (Bytes: Convert.ToInt64(r.GetValue(0)), Rows: Convert.ToInt64(r.GetValue(1))), ct, ("ids", ids));
        return new ExportMeasure(row[0].Bytes, row[0].Rows);
    }

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportWriter writer, CancellationToken ct) => Task.CompletedTask;

    private sealed record Row(long Seq, string Kind, int? SegmentNo, int? Revision, int? Supersedes, long? StartMs, long? EndMs, string? Text, double? Confidence,
        string? Provider, long? FromMs, long? ToMs, string? GapReason, DateTimeOffset At);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("transcript");
            json.WriteStartObject();
            json.WriteStartArray("events");
            await PagesAsync(tx, userId, item.Id, null, async page => { foreach (var r in page) Event(r).WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        writer.Block(new ExportBlock.Heading(2, "Transcript"));
        var any = false;
        await PagesAsync(tx, userId, item.Id, ["Final", "Gap"], async page =>
        {
            any = true;
            // the wording a student saw last: each segment's highest correction revision, for the finals of this page (the (session_id, segment_no) key)
            var segments = page.Where(r => r.Kind == "Final" && r.SegmentNo is not null).Select(r => r.SegmentNo!.Value).Distinct().ToArray();
            var latest = segments.Length == 0 ? [] : (await ExportSql.RowsAsync(tx,
                "SELECT DISTINCT ON (segment_no) segment_no, text FROM transcript.transcript_events " +
                "WHERE session_id = @id AND user_id = @u AND kind = 'Correction' AND segment_no = ANY(@segs) ORDER BY segment_no, revision DESC", userId, item.Id,
                r => (Segment: r.GetInt32(0), Text: r.IsDBNull(1) ? "" : r.GetString(1)), ct, ("segs", segments))).ToDictionary(x => x.Segment, x => x.Text);
            foreach (var r in page)
            {
                if (r.Kind == "Final")
                    writer.Block(new ExportBlock.TimedLine(r.StartMs ?? 0,
                        r.SegmentNo is { } s && latest.TryGetValue(s, out var corrected) ? corrected + " (corrected)" : r.Text ?? ""));
                else
                    writer.Block(new ExportBlock.TimedLine(r.FromMs ?? 0, $"(audio unavailable until {ExportText.Offset(r.ToMs ?? 0)}: {GapWord(r.GapReason)})"));
            }
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("No transcript was kept for this lecture."));
    }

    /// <summary>Keyset pages over <c>(session_id, seq)</c>; <paramref name="kinds"/> narrows the rows (the page needs no corrections in order).</summary>
    private static async Task PagesAsync(DbTransaction tx, Guid userId, Guid lecture, string[]? kinds, Func<List<Row>, Task> onPage, CancellationToken ct)
    {
        long after = 0;
        while (true)
        {
            (string, object)[] extra = kinds is null
                ? [("after", after), ("page", ExportSql.PageSize)]
                : [("after", after), ("page", ExportSql.PageSize), ("kinds", kinds)];
            var page = await ExportSql.RowsAsync(tx,
                "SELECT seq, kind, segment_no, revision, supersedes, start_ms, end_ms, text, confidence, provider, from_ms, to_ms, gap_reason, occurred_at " +
                "FROM transcript.transcript_events WHERE session_id = @id AND user_id = @u AND seq > @after " + (kinds is null ? "" : "AND kind = ANY(@kinds) ") +
                "ORDER BY seq LIMIT @page", userId, lecture,
                r => new Row(r.GetInt64(0), r.GetString(1), Int(r, 2), Int(r, 3), Int(r, 4), Long(r, 5), Long(r, 6), Str(r, 7),
                    r.IsDBNull(8) ? null : r.GetDouble(8), Str(r, 9), Long(r, 10), Long(r, 11), Str(r, 12), r.GetFieldValue<DateTimeOffset>(13)), ct, extra);
            if (page.Count > 0) await onPage(page);
            if (page.Count < ExportSql.PageSize) return;
            after = page[^1].Seq;
        }
    }

    private static JsonNode Event(Row r) => r.Kind switch
    {
        "Final" => new JsonObject
        {
            ["seq"] = r.Seq, ["kind"] = r.Kind, ["segmentNo"] = r.SegmentNo, ["startMs"] = r.StartMs, ["endMs"] = r.EndMs, ["text"] = r.Text,
            ["confidence"] = r.Confidence, ["provider"] = r.Provider, ["occurredAt"] = JsonValue.Create(r.At),
        },
        "Correction" => new JsonObject
        {
            ["seq"] = r.Seq, ["kind"] = r.Kind, ["segmentNo"] = r.SegmentNo, ["revision"] = r.Revision, ["supersedes"] = r.Supersedes, ["text"] = r.Text,
            ["occurredAt"] = JsonValue.Create(r.At),
        },
        _ => new JsonObject
        {
            ["seq"] = r.Seq, ["kind"] = r.Kind, ["fromMs"] = r.FromMs, ["toMs"] = r.ToMs, ["reason"] = r.GapReason, ["occurredAt"] = JsonValue.Create(r.At),
        },
    };

    private static string GapWord(string? reason) => reason switch
    {
        "paused" => "recording was paused", "network" => "the connection dropped", "device" => "the microphone stopped", "provider" => "the speech service stopped",
        _ => "no audio",
    };

    private static int? Int(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    private static long? Long(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
