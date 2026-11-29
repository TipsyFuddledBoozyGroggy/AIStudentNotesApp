using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using Tether.Ai.Provider;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Ai.Application;

/// <summary>
/// AI's part of the export (account.v1 section 4; ADR-021 section 3.1): the lecture member <c>ai</c> (every TL;DR revision, Draft and Final,
/// every Quick recap as it was shown, every notes press with its sections and citations, each with its model, prompt and notice versions),
/// and the <c>records.json</c> member <c>ai</c> (the usage ledger, WITHOUT the rows that only reserved budget: <c>outcome = 'reserved'</c>,
/// contract section 4). Lists are read in pages and written as they come; the usage rows are counted in the pre-check; the measure goes
/// through the listed lecture ids on the <c>session_id</c> keys (AXR-03).
/// <para>Provenance on the page (contract section 4, AXR-02): "made by AI from your transcript" only for what an AI provider made; output of
/// the Demo stand-in (a mock model) says so; a Quick recap of kind <c>Extractive</c> is transcript lines copied without AI and says that. Each
/// label follows its item's heading. Stored jsonb is read with tolerant helpers: a value of an unexpected shape is left out of the page, never
/// a failed export (AXR-07); the JSON file carries it as stored.</para>
/// </summary>
internal sealed class AiAccountExporter : IAccountDataExporter
{
    public const string Label = "made by AI from your transcript";

    public string Module => "ai";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct)
    {
        var ids = items.Where(i => i.Kind == ExportItemKind.Lecture).Select(i => i.Id).ToArray();
        var bytes = ids.Length == 0 ? 0 : await ExportSql.ScalarLongAsync(tx,
            "SELECT (SELECT coalesce(sum(octet_length(tldr) + octet_length(topics::text) + octet_length(terms::text) + octet_length(citations::text)), 0) " +
            "        FROM ai.summary_revisions WHERE session_id = ANY(@ids) AND user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(result::text)), 0) FROM ai.catch_ups WHERE session_id = ANY(@ids) AND user_id = @u) " +
            "+ (SELECT coalesce(sum(octet_length(sections::text)), 0) FROM ai.lecture_notes WHERE session_id = ANY(@ids) AND user_id = @u)", userId, null, ct, ("ids", ids));
        var rows = await ExportSql.ScalarLongAsync(tx, "SELECT count(*) FROM ai.ai_usage WHERE user_id = @u AND outcome <> 'reserved'", userId, null, ct);
        return new ExportMeasure(bytes, 0, rows);
    }

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    private sealed record Summary(int Revision, JsonObject Node);
    private sealed record Recap(Guid Id, DateTimeOffset Created, int Window, string Kind, JsonObject Node);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("ai");
            json.WriteStartObject();
            json.WriteString("label", Label);
            json.WriteStartArray("summaries");
            await SummaryPagesAsync(tx, userId, item.Id, async page => { foreach (var s in page) s.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteStartArray("recaps");
            await RecapPagesAsync(tx, userId, item.Id, async page => { foreach (var r in page) r.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteStartArray("notes");
            foreach (var n in await NotesAsync(tx, userId, item.Id, null, ct)) n.WriteTo(json);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        // ---- the page: the latest ready notes, the latest summary (Final if there is one), every recap that has text
        writer.Block(new ExportBlock.Heading(2, "Notes"));
        var ready = (await NotesAsync(tx, userId, item.Id, "Ready", ct)).LastOrDefault();
        if (ready is null) writer.Block(new ExportBlock.Paragraph("No notes were made for this lecture."));
        else
        {
            Made(writer, Str(ready, "model"));
            writer.Block(new ExportBlock.Paragraph("Times in brackets, like [12:05], are places in the transcript further down this page. Earlier versions of the notes and of the summary are in this lecture's file in the data folder."));
            foreach (var section in Arr(ready["sections"]))
            {
                writer.Block(new ExportBlock.Heading(3, Str(section, "heading") is { Length: > 0 } h ? h : "Notes"));
                var bullets = Arr(Get(section, "bullets")).Select(b => (Str(b, "text") ?? "") + Cited(Get(b, "citations"))).Where(b => b.Trim().Length > 0).ToList();
                if (bullets.Count > 0) writer.Block(new ExportBlock.BulletList(bullets));
            }
        }
        writer.Block(new ExportBlock.Heading(2, "Summary"));
        var summary = await LatestSummaryAsync(tx, userId, item.Id, ct);
        if (summary is null) writer.Block(new ExportBlock.Paragraph("No summary was made for this lecture."));
        else
        {
            Made(writer, Str(summary, "model"));
            writer.Block(new ExportBlock.Paragraph(Str(summary, "tldr") ?? ""));
            var topics = Arr(summary["topics"]).Select(t => (Str(t, "text") ?? "") + Cited(Get(t, "citations"))).Where(t => t.Trim().Length > 0).ToList();
            if (topics.Count > 0) writer.Block(new ExportBlock.BulletList(topics));
        }
        writer.Block(new ExportBlock.Heading(2, "Quick recaps"));
        var shown = 0;
        await RecapPagesAsync(tx, userId, item.Id, async page =>
        {
            foreach (var r in page)
            {
                var recap = r.Node["recap"];
                if (Str(recap, "text") is not { Length: > 0 } text) continue;
                shown++;
                writer.Block(new ExportBlock.Heading(3, $"The last {r.Window} minutes, asked at {ExportText.Instant(r.Created)}"));
                if (r.Kind == "Ai") Made(writer, Str(r.Node, "model"));
                else writer.Block(new ExportBlock.CopiedFromTranscriptLabel());
                writer.Block(new ExportBlock.Paragraph(text));
            }
            await writer.YieldAsync(ct);
        }, ct);
        if (shown == 0) writer.Block(new ExportBlock.Paragraph("No Quick recap was asked for in this lecture."));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Records) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("ai");
            json.WriteStartObject();
            json.WriteStartArray("usage");
            await ExportSql.PagesAsync(tx,
                "SELECT id, workflow, scope_kind, session_id, scope_id, model, prompt_version, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at " +
                "FROM ai.ai_usage WHERE user_id = @u AND outcome <> 'reserved' AND (created_at, id) > (@after_t, @after_id) ORDER BY created_at, id LIMIT @page", userId, null,
                r => (Key: (r.GetFieldValue<DateTimeOffset>(13), r.GetGuid(0)), Node: new JsonObject
                {
                    ["workflow"] = r.GetString(1), ["scopeKind"] = r.GetString(2),
                    ["lectureId"] = r.GetString(2) == "lecture" && !r.IsDBNull(3) ? r.GetGuid(3).ToString("D") : null,
                    ["syllabusId"] = r.GetString(2) == "syllabus" ? "syl_" + r.GetGuid(4).ToString("D") : null,
                    ["model"] = r.GetString(5), ["promptVersion"] = r.GetString(6), ["inputTokens"] = r.GetInt32(7), ["cachedTokens"] = r.GetInt32(8),
                    ["outputTokens"] = r.GetInt32(9), ["estCostMicros"] = r.GetInt64(10), ["latencyMs"] = r.GetInt32(11), ["outcome"] = r.GetString(12),
                    ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(13)),
                }), x => x.Key, async page => { foreach (var x in page) x.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        writer.Block(new ExportBlock.Heading(2, "How much AI was used"));
        var totals = await ExportSql.RowsAsync(tx,
            "SELECT workflow, count(*), coalesce(sum(input_tokens::bigint + output_tokens), 0) FROM ai.ai_usage WHERE user_id = @u AND outcome <> 'reserved' GROUP BY workflow ORDER BY workflow",
            userId, null, r => (Workflow: r.GetString(0), Count: r.GetInt64(1), Tokens: r.GetInt64(2)), ct);
        if (totals.Count == 0) { writer.Block(new ExportBlock.Paragraph("Tether has not used AI for you yet.")); return; }
        writer.Block(new ExportBlock.BulletList([.. totals.Select(t =>
            $"{WorkflowWord(t.Workflow)}: used {t.Count.ToString("N0", CultureInfo.InvariantCulture)} {(t.Count == 1 ? "time" : "times")}, " +
            $"{t.Tokens.ToString("N0", CultureInfo.InvariantCulture)} tokens")]));
        writer.Block(new ExportBlock.Paragraph("Tokens are the small pieces of text an AI reads and writes; 100 tokens are about 75 English words. Each use, with its model, prompt version, tokens and outcome, is in data/records.json."));
    }

    /// <summary>The provenance label after an AI item's heading: the Demo stand-in for a mock model, AI for any other, and the model by name.</summary>
    private static void Made(IExportWriter writer, string? model)
    {
        writer.Block(AiSource.Of(model) == AiSource.Mock ? new ExportBlock.MadeByDemoLabel() : new ExportBlock.MadeByAiLabel());
        if (model is { Length: > 0 }) writer.Block(new ExportBlock.KeyValue("Model", model));
    }

    // ---- reads (pages for the lists that can be long)

    private static async Task SummaryPagesAsync(DbTransaction tx, Guid userId, Guid lecture, Func<List<Summary>, Task> onPage, CancellationToken ct)
    {
        var after = 0;
        while (true)
        {
            var page = await ExportSql.RowsAsync(tx,
                "SELECT revision, kind, status, based_on_seq, source_from_seq, source_to_seq, covered_from_ms, covered_to_ms, tldr, topics::text, terms::text, citations::text, " +
                "model, prompt_version, created_at FROM ai.summary_revisions WHERE session_id = @id AND user_id = @u AND revision > @after ORDER BY revision LIMIT @page",
                userId, lecture, r => new Summary(r.GetInt32(0), SummaryNode(r)), ct, ("after", after), ("page", ExportSql.PageSize));
            if (page.Count > 0) await onPage(page);
            if (page.Count < ExportSql.PageSize) return;
            after = page[^1].Revision;
        }
    }

    private static async Task<JsonObject?> LatestSummaryAsync(DbTransaction tx, Guid userId, Guid lecture, CancellationToken ct) =>
        (await ExportSql.RowsAsync(tx,
            "SELECT revision, kind, status, based_on_seq, source_from_seq, source_to_seq, covered_from_ms, covered_to_ms, tldr, topics::text, terms::text, citations::text, " +
            "model, prompt_version, created_at FROM ai.summary_revisions WHERE session_id = @id AND user_id = @u " +
            "ORDER BY (status = 'Final') DESC, revision DESC LIMIT 1", userId, lecture, SummaryNode, ct)).SingleOrDefault();

    private static JsonObject SummaryNode(DbDataReader r) => new()
    {
        ["revision"] = r.GetInt32(0), ["kind"] = r.GetString(1), ["status"] = r.GetString(2), ["basedOnSeq"] = r.GetInt64(3), ["sourceFromSeq"] = r.GetInt64(4),
        ["sourceToSeq"] = r.GetInt64(5), ["coveredFromMs"] = r.GetInt64(6), ["coveredToMs"] = r.GetInt64(7), ["tldr"] = r.GetString(8),
        ["topics"] = JsonNode.Parse(r.GetString(9)), ["terms"] = JsonNode.Parse(r.GetString(10)), ["citations"] = JsonNode.Parse(r.GetString(11)),
        ["model"] = r.GetString(12), ["promptVersion"] = r.GetString(13), ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(14)),
    };

    private static Task RecapPagesAsync(DbTransaction tx, Guid userId, Guid lecture, Func<List<Recap>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT id, result::text, model, prompt_version, created_at, updated_at, window_minutes, kind FROM ai.catch_ups " +
            "WHERE session_id = @id AND user_id = @u AND (created_at, id) > (@after_t, @after_id) ORDER BY created_at, id LIMIT @page", userId, lecture,
            r => new Recap(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(4), r.GetInt32(6), r.GetString(7), new JsonObject
            {
                ["recap"] = JsonNode.Parse(r.GetString(1)), ["model"] = Str(r, 2), ["promptVersion"] = Str(r, 3),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(4)), ["updatedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(5)),
            }), x => (x.Created, x.Id), onPage, ct);

    /// <summary>Notes presses of a lecture (a handful: one per "Make notes" press), oldest first; <paramref name="state"/> narrows them.</summary>
    private static Task<List<JsonObject>> NotesAsync(DbTransaction tx, Guid userId, Guid lecture, string? state, CancellationToken ct) =>
        ExportSql.RowsAsync(tx,
            "SELECT id, revision, state, requested_at, started_at, completed_at, sections::text, covered_from_ms, covered_to_ms, source_from_seq, source_to_seq, truncated, " +
            "final_summary_revision, final_summary_state, model, prompt_version, notice_version FROM ai.lecture_notes WHERE session_id = @id AND user_id = @u " +
            (state is null ? "" : "AND state = @state ") + "ORDER BY revision, id", userId, lecture,
            r => new JsonObject
            {
                ["id"] = "nt_" + r.GetGuid(0).ToString("N"), ["revision"] = r.GetInt32(1), ["state"] = r.GetString(2),
                ["requestedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(3)), ["startedAt"] = Instant(r, 4), ["completedAt"] = Instant(r, 5),
                ["sections"] = JsonNode.Parse(r.GetString(6)), ["coveredFromMs"] = Long(r, 7), ["coveredToMs"] = Long(r, 8), ["sourceFromSeq"] = Long(r, 9),
                ["sourceToSeq"] = Long(r, 10), ["truncated"] = r.GetBoolean(11), ["finalSummaryRevision"] = r.IsDBNull(12) ? null : r.GetInt32(12),
                ["finalSummaryState"] = Str(r, 13), ["model"] = Str(r, 14), ["promptVersion"] = Str(r, 15), ["noticeVersion"] = r.GetString(16),
            }, ct, state is null ? [] : [("state", state)]);

    private static string WorkflowWord(string w) => w switch
    {
        "RollingSummary" => "Live summary", "Compaction" => "Summary tidy-up", "QuickRecap" => "Quick recap", "Notes" => "Notes",
        "FinalSummary" => "Final summary", "SyllabusExtract" => "Reading a syllabus", _ => "Other AI work",
    };

    // ---- tolerant jsonb reads (AXR-07): a value of the wrong shape is skipped on the page, never an exception

    private static string? Str(JsonNode? node, string member) => node is JsonObject o && o[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static IEnumerable<JsonNode?> Arr(JsonNode? node) => node is JsonArray a ? a : [];

    /// <summary>A member of an object, or null for anything that is not an object (indexing a JsonValue or JsonArray by name throws).</summary>
    private static JsonNode? Get(JsonNode? node, string member) => node is JsonObject o ? o[member] : null;

    /// <summary>" [mm:ss]" for each cited transcript moment, so a reader can find it in the transcript below.</summary>
    private static string Cited(JsonNode? citations) =>
        string.Concat(Arr(citations).Select(c => c is JsonObject o && o["startMs"] is JsonValue v && v.TryGetValue<long>(out var ms) ? " " + ExportText.Offset(ms) : ""));

    private static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long? Long(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    private static JsonNode? Instant(DbDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetFieldValue<DateTimeOffset>(i));
}
