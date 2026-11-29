using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.Docs.Domain;
using Tether.SharedKernel;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Docs.Application;

/// <summary>
/// Docs' part of the export (account.v1 section 4; ADR-021 section 3.1): the lecture member <c>docs</c> (the Demo Docs made from that
/// lecture's notes, which are in-database stand-ins, and every export attempt with its outcome, content digest and notes id) and the
/// <c>records.json</c> member <c>docs</c> (the content-free docs audit). Nothing here is in a Google account. The idempotency keys and the
/// "next target" pointer are not exported. Raw SQL on Identity's read-only snapshot, every statement filtered on <c>user_id</c>.
/// </summary>
internal sealed class DocsAccountExporter : IAccountDataExporter
{
    public string Module => "docs";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, CancellationToken ct) =>
        new(await ExportSql.ScalarLongAsync(tx, "SELECT coalesce(sum(octet_length(title) + octet_length(blocks::text)), 0) FROM docs.demo_docs WHERE user_id = @u", userId, null, ct), 0);

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        var docs = await ExportSql.RowsAsync(tx,
            "SELECT id, title, blocks::text, version, created_at, updated_at, origin_export_id FROM docs.demo_docs WHERE session_id = @id AND user_id = @u ORDER BY created_at, id", userId, item.Id,
            r => new JsonObject
            {
                ["id"] = WireId.Format(DocsConstants.DocPrefix, r.GetGuid(0)), ["title"] = r.GetString(1), ["blocks"] = JsonNode.Parse(r.GetString(2)),
                ["version"] = r.GetInt32(3), ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(4)), ["updatedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(5)),
                ["originExportId"] = r.IsDBNull(6) ? null : WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(6)),
            }, ct);
        var exports = await ExportSql.RowsAsync(tx,
            "SELECT id, notes_id, provider, mode, status, outcome, content_digest, doc_id, doc_version, attempt, error_code, created_at, completed_at " +
            "FROM docs.doc_exports WHERE session_id = @id AND user_id = @u ORDER BY created_at, id", userId, item.Id,
            r => new JsonObject
            {
                ["id"] = WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(0)), ["notesId"] = "nt_" + r.GetGuid(1).ToString("N"), ["provider"] = r.GetString(2),
                ["mode"] = r.GetString(3), ["status"] = r.GetString(4), ["outcome"] = r.GetString(5), ["contentDigest"] = r.GetString(6),
                ["docId"] = r.IsDBNull(7) ? null : WireId.Format(DocsConstants.DocPrefix, r.GetGuid(7)), ["docVersion"] = r.IsDBNull(8) ? null : r.GetInt32(8),
                ["attempt"] = r.GetInt32(9), ["errorCode"] = r.IsDBNull(10) ? null : r.GetString(10),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(11)), ["completedAt"] = r.IsDBNull(12) ? null : JsonValue.Create(r.GetFieldValue<DateTimeOffset>(12)),
            }, ct);
        writer.AddMember("docs", new JsonObject { ["demoDocs"] = new JsonArray([.. docs]), ["exports"] = new JsonArray([.. exports]) });

        writer.AddBlock(new ExportBlock.Heading(2, "Demo Docs"));
        if (docs.Count == 0 && exports.Count == 0) { writer.AddBlock(new ExportBlock.Paragraph("These notes were not exported to a Demo Doc.")); return; }
        writer.AddBlock(new ExportBlock.Paragraph("A Demo Doc is a stand-in document kept inside Tether. Nothing was written to a Google account."));
        if (docs.Count > 0)
            writer.AddBlock(new ExportBlock.BulletList([.. docs.Select(d =>
                $"\"{d["title"]!.GetValue<string>()}\", version {d["version"]!.GetValue<int>()}, last changed {ExportText.Instant(d["updatedAt"]!.GetValue<DateTimeOffset>())}")]));
        if (exports.Count > 0)
            writer.AddBlock(new ExportBlock.BulletList([.. exports.Select(e =>
                $"{ExportText.Instant(e["createdAt"]!.GetValue<DateTimeOffset>())}: {OutcomeWord(e["outcome"]!.GetValue<string>())}" +
                (e["errorCode"] is JsonValue c ? $" ({c.GetValue<string>()})" : ""))]));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        var audit = await ExportSql.RowsAsync(tx,
            "SELECT session_id, export_id, action, provider, error_code, notes_revision, block_count, attempt, at FROM docs.audit_events WHERE user_id = @u ORDER BY at, id", userId, null,
            r => new JsonObject
            {
                ["lectureId"] = r.GetGuid(0).ToString("D"), ["exportId"] = r.IsDBNull(1) ? null : WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(1)),
                ["action"] = r.GetString(2), ["provider"] = r.GetString(3), ["errorCode"] = r.IsDBNull(4) ? null : r.GetString(4),
                ["notesRevision"] = r.IsDBNull(5) ? null : r.GetInt32(5), ["blockCount"] = r.GetInt32(6), ["attempt"] = r.GetInt32(7),
                ["at"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(8)),
            }, ct);
        writer.AddMember(ExportAccountFile.Records, "docs", new JsonObject { ["audit"] = new JsonArray([.. audit]) });

        writer.AddRecordsBlock(new ExportBlock.Heading(2, "Exports to Demo Docs"));
        writer.AddRecordsBlock(audit.Count == 0 ? new ExportBlock.Paragraph("Nothing yet.")
            : new ExportBlock.BulletList([.. audit.Select(a => $"{ExportText.Instant(a["at"]!.GetValue<DateTimeOffset>())}: {ActionWord(a["action"]!.GetValue<string>())}")]));
    }

    private static string OutcomeWord(string outcome) => outcome switch
    {
        "created" => "a Demo Doc was made", "updated" => "the Demo Doc was updated", "unchanged" => "nothing had changed", "failed" => "the export did not work",
        _ => outcome,
    };

    private static string ActionWord(string action) => action switch
    {
        "export_created" => "notes exported to a new Demo Doc", "export_updated" => "a Demo Doc updated", "export_unchanged" => "an export found nothing to change",
        "export_failed" => "an export did not work", "doc_deleted" => "a Demo Doc was deleted", _ => action,
    };
}
