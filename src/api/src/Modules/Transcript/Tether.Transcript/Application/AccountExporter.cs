using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Transcript.Application;

/// <summary>
/// Transcript's part of the export (account.v1 section 4; ADR-021 section 3.1): the lecture member <c>transcript</c>, every stored event in seq
/// order (final segments, corrections that keep the final they correct, gaps with their reason), and the page's transcript with [mm:ss]
/// offsets, each final shown in its latest corrected wording and each gap as "audio unavailable". Its measure carries the transcript text and
/// the row count of the largest lecture (the 20,000-row cap). Partial segments are never stored; the accepted-audio counter is not exported.
/// Raw SQL on Identity's read-only snapshot, every statement filtered on <c>user_id</c>.
/// </summary>
internal sealed class TranscriptAccountExporter : IAccountDataExporter
{
    public string Module => "transcript";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var bytes = await ExportSql.ScalarLongAsync(tx, "SELECT coalesce(sum(coalesce(octet_length(text), 0)), 0) FROM transcript.transcript_events WHERE user_id = @u", userId, null, ct);
        var largest = await ExportSql.ScalarLongAsync(tx,
            "SELECT coalesce(max(n), 0) FROM (SELECT count(*) AS n FROM transcript.transcript_events WHERE user_id = @u GROUP BY session_id) per_lecture", userId, null, ct);
        return new ExportMeasure(bytes, largest);
    }

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportAccountWriter writer, CancellationToken ct) => Task.CompletedTask;

    private sealed record Row(long Seq, string Kind, int? SegmentNo, int? Revision, int? Supersedes, long? StartMs, long? EndMs, string? Text, double? Confidence,
        string? Provider, long? FromMs, long? ToMs, string? GapReason, DateTimeOffset At);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        var rows = await ExportSql.RowsAsync(tx,
            "SELECT seq, kind, segment_no, revision, supersedes, start_ms, end_ms, text, confidence, provider, from_ms, to_ms, gap_reason, occurred_at " +
            "FROM transcript.transcript_events WHERE session_id = @id AND user_id = @u ORDER BY seq", userId, item.Id,
            r => new Row(r.GetInt64(0), r.GetString(1), Int(r, 2), Int(r, 3), Int(r, 4), Long(r, 5), Long(r, 6), Str(r, 7),
                r.IsDBNull(8) ? null : r.GetDouble(8), Str(r, 9), Long(r, 10), Long(r, 11), Str(r, 12), r.GetFieldValue<DateTimeOffset>(13)), ct);

        writer.AddMember("transcript", new JsonObject { ["events"] = new JsonArray([.. rows.Select(Event)]) });

        writer.AddBlock(new ExportBlock.Heading(2, "Transcript"));
        if (rows.Count == 0) { writer.AddBlock(new ExportBlock.Paragraph("No transcript was kept for this lecture.")); return; }
        // the wording a student saw last: each segment's highest correction revision
        var latest = rows.Where(r => r.Kind == "Correction").GroupBy(r => r.SegmentNo!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Revision).First().Text ?? "");
        foreach (var r in rows)
        {
            if (r.Kind == "Final")
                writer.AddBlock(new ExportBlock.TimedLine(r.StartMs ?? 0,
                    latest.TryGetValue(r.SegmentNo!.Value, out var corrected) ? corrected + " (corrected)" : r.Text ?? ""));
            else if (r.Kind == "Gap")
                writer.AddBlock(new ExportBlock.TimedLine(r.FromMs ?? 0, $"(audio unavailable until {ExportText.Offset(r.ToMs ?? 0)}: {GapWord(r.GapReason)})"));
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
