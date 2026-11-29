using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Ai.Application;

/// <summary>
/// AI's part of the export (account.v1 section 4; ADR-021 section 3.1): the lecture member <c>ai</c> (every TL;DR revision, Draft and Final,
/// every Quick recap as it was shown, every notes press with its sections and citations, each with its model, prompt and notice versions),
/// and the <c>records.json</c> member <c>ai</c> (the usage ledger, WITHOUT the rows that only reserved budget: <c>outcome = 'reserved'</c>,
/// contract section 4). On the page every AI-made item follows the fixed label "made by AI from your transcript". Idempotency keys and press
/// ids are never read; the service-wide spend total is not the student's. Raw SQL on Identity's read-only snapshot, filtered on <c>user_id</c>.
/// </summary>
internal sealed class AiAccountExporter : IAccountDataExporter
{
    public const string Label = "made by AI from your transcript";

    public string Module => "ai";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, CancellationToken ct)
    {
        var bytes = await ExportSql.ScalarLongAsync(tx,
            "SELECT (SELECT coalesce(sum(octet_length(tldr) + octet_length(topics::text) + octet_length(terms::text) + octet_length(citations::text)), 0) FROM ai.summary_revisions WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(result::text)), 0) FROM ai.catch_ups WHERE user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(sections::text)), 0) FROM ai.lecture_notes WHERE user_id = @u)", userId, null, ct);
        return new ExportMeasure(bytes, 0);
    }

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        var summaries = await ExportSql.RowsAsync(tx,
            "SELECT revision, kind, status, based_on_seq, source_from_seq, source_to_seq, covered_from_ms, covered_to_ms, tldr, topics::text, terms::text, citations::text, " +
            "model, prompt_version, created_at FROM ai.summary_revisions WHERE session_id = @id AND user_id = @u ORDER BY revision", userId, item.Id,
            r => new JsonObject
            {
                ["revision"] = r.GetInt32(0), ["kind"] = r.GetString(1), ["status"] = r.GetString(2), ["basedOnSeq"] = r.GetInt64(3), ["sourceFromSeq"] = r.GetInt64(4),
                ["sourceToSeq"] = r.GetInt64(5), ["coveredFromMs"] = r.GetInt64(6), ["coveredToMs"] = r.GetInt64(7), ["tldr"] = r.GetString(8),
                ["topics"] = JsonNode.Parse(r.GetString(9)), ["terms"] = JsonNode.Parse(r.GetString(10)), ["citations"] = JsonNode.Parse(r.GetString(11)),
                ["model"] = r.GetString(12), ["promptVersion"] = r.GetString(13), ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(14)),
            }, ct);
        var recaps = await ExportSql.RowsAsync(tx,
            "SELECT result::text, model, prompt_version, created_at, updated_at FROM ai.catch_ups WHERE session_id = @id AND user_id = @u ORDER BY created_at, id", userId, item.Id,
            r => new JsonObject
            {
                ["recap"] = JsonNode.Parse(r.GetString(0)), ["model"] = Str(r, 1), ["promptVersion"] = Str(r, 2),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(3)), ["updatedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(4)),
            }, ct);
        var notes = await ExportSql.RowsAsync(tx,
            "SELECT id, revision, state, requested_at, started_at, completed_at, sections::text, covered_from_ms, covered_to_ms, source_from_seq, source_to_seq, truncated, " +
            "final_summary_revision, final_summary_state, model, prompt_version, notice_version FROM ai.lecture_notes WHERE session_id = @id AND user_id = @u ORDER BY revision, id", userId, item.Id,
            r => new JsonObject
            {
                ["id"] = "nt_" + r.GetGuid(0).ToString("N"), ["revision"] = r.GetInt32(1), ["state"] = r.GetString(2),
                ["requestedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(3)), ["startedAt"] = Instant(r, 4), ["completedAt"] = Instant(r, 5),
                ["sections"] = JsonNode.Parse(r.GetString(6)), ["coveredFromMs"] = Long(r, 7), ["coveredToMs"] = Long(r, 8), ["sourceFromSeq"] = Long(r, 9),
                ["sourceToSeq"] = Long(r, 10), ["truncated"] = r.GetBoolean(11), ["finalSummaryRevision"] = r.IsDBNull(12) ? null : r.GetInt32(12),
                ["finalSummaryState"] = Str(r, 13), ["model"] = Str(r, 14), ["promptVersion"] = Str(r, 15), ["noticeVersion"] = r.GetString(16),
            }, ct);

        writer.AddMember("ai", new JsonObject
        {
            ["label"] = Label,
            ["summaries"] = new JsonArray([.. summaries]),
            ["recaps"] = new JsonArray([.. recaps]),
            ["notes"] = new JsonArray([.. notes]),
        });

        // ---- the page: the latest ready notes, the latest summary (Final if there is one), every recap that has text
        writer.AddBlock(new ExportBlock.Heading(2, "Notes"));
        var ready = notes.LastOrDefault(n => n["state"]!.GetValue<string>() == "Ready");
        if (ready is null) writer.AddBlock(new ExportBlock.Paragraph("No notes were made for this lecture."));
        else
        {
            writer.AddBlock(new ExportBlock.MadeByAiLabel());
            foreach (var section in ready["sections"]!.AsArray())
            {
                writer.AddBlock(new ExportBlock.Heading(3, Text(section, "heading")));
                writer.AddBlock(new ExportBlock.BulletList([.. section!["bullets"]!.AsArray().Select(b => Text(b, "text") + Cited(b!["citations"]))]));
            }
        }
        writer.AddBlock(new ExportBlock.Heading(2, "Summary"));
        var summary = summaries.LastOrDefault(s => s["status"]!.GetValue<string>() == "Final") ?? summaries.LastOrDefault();
        if (summary is null) writer.AddBlock(new ExportBlock.Paragraph("No summary was made for this lecture."));
        else
        {
            writer.AddBlock(new ExportBlock.MadeByAiLabel());
            writer.AddBlock(new ExportBlock.Paragraph(summary["tldr"]!.GetValue<string>()));
            var topics = summary["topics"]!.AsArray().Select(t => Text(t, "text") + Cited(t!["citations"])).Where(t => t.Length > 0).ToList();
            if (topics.Count > 0) writer.AddBlock(new ExportBlock.BulletList(topics));
        }
        writer.AddBlock(new ExportBlock.Heading(2, "Quick recaps"));
        var shown = recaps.Where(r => Text(r["recap"], "text").Length > 0).ToList();
        if (shown.Count == 0) writer.AddBlock(new ExportBlock.Paragraph("No Quick recap was asked for in this lecture."));
        foreach (var r in shown)
        {
            var recap = r["recap"]!;
            writer.AddBlock(new ExportBlock.MadeByAiLabel());
            writer.AddBlock(new ExportBlock.Heading(3,
                $"The last {recap["windowMinutes"]!.GetValue<int>()} minutes, asked at {ExportText.Instant(r["createdAt"]!.GetValue<DateTimeOffset>())}"));
            writer.AddBlock(new ExportBlock.Paragraph(Text(recap, "text")));
        }
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        var usage = await ExportSql.RowsAsync(tx,
            "SELECT workflow, scope_kind, session_id, scope_id, model, prompt_version, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at " +
            "FROM ai.ai_usage WHERE user_id = @u AND outcome <> 'reserved' ORDER BY created_at, id", userId, null,
            r => new JsonObject
            {
                ["workflow"] = r.GetString(0), ["scopeKind"] = r.GetString(1),
                ["lectureId"] = r.GetString(1) == "lecture" && !r.IsDBNull(2) ? r.GetGuid(2).ToString("D") : null,
                ["syllabusId"] = r.GetString(1) == "syllabus" ? "syl_" + r.GetGuid(3).ToString("D") : null,
                ["model"] = r.GetString(4), ["promptVersion"] = r.GetString(5), ["inputTokens"] = r.GetInt32(6), ["cachedTokens"] = r.GetInt32(7),
                ["outputTokens"] = r.GetInt32(8), ["estCostMicros"] = r.GetInt64(9), ["latencyMs"] = r.GetInt32(10), ["outcome"] = r.GetString(11),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(12)),
            }, ct);
        writer.AddMember(ExportAccountFile.Records, "ai", new JsonObject { ["usage"] = new JsonArray([.. usage]) });

        writer.AddRecordsBlock(new ExportBlock.Heading(2, "How much AI was used"));
        if (usage.Count == 0) { writer.AddRecordsBlock(new ExportBlock.Paragraph("Tether has not used AI for you yet.")); return; }
        writer.AddRecordsBlock(new ExportBlock.BulletList([.. usage.GroupBy(u => u["workflow"]!.GetValue<string>()).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
            $"{WorkflowWord(g.Key)}: {g.Count()} time(s), {g.Sum(u => (long)u["inputTokens"]!.GetValue<int>() + u["outputTokens"]!.GetValue<int>())} tokens")]));
        writer.AddRecordsBlock(new ExportBlock.Paragraph("Each use, with its model, prompt version, tokens and outcome, is in data/records.json."));
    }

    private static string WorkflowWord(string w) => w switch
    {
        "RollingSummary" => "Live summary", "Compaction" => "Summary tidy-up", "QuickRecap" => "Quick recap", "Notes" => "Notes",
        "FinalSummary" => "Final summary", "SyllabusExtract" => "Reading a syllabus", _ => w,
    };

    private static string Text(JsonNode? node, string member) => node?[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>" [mm:ss]" for each cited transcript moment, so a reader can find it in the transcript below.</summary>
    private static string Cited(JsonNode? citations) =>
        citations is JsonArray a && a.Count > 0
            ? " " + string.Join(" ", a.Select(c => c?["startMs"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ExportText.Offset(ms) : "").Where(s => s.Length > 0))
            : "";

    private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long? Long(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    private static JsonNode? Instant(DbDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetFieldValue<DateTimeOffset>(i));
}
