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
/// <c>records.json</c> member <c>docs</c> (the content-free docs audit, read in pages and counted in the pre-check). Nothing here is in a Google
/// account. The idempotency keys and the "next target" pointer are not exported. Raw SQL on Identity's read-only snapshot, filtered on
/// <c>user_id</c> (every query on an index that starts with it).
/// </summary>
internal sealed class DocsAccountExporter : IAccountDataExporter
{
    public string Module => "docs";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction tx, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct) =>
        new(await ExportSql.ScalarLongAsync(tx, "SELECT coalesce(sum(octet_length(title) + octet_length(blocks::text)), 0) FROM docs.demo_docs WHERE user_id = @u", userId, null, ct), 0,
            await ExportSql.ScalarLongAsync(tx, "SELECT count(*) FROM docs.audit_events WHERE user_id = @u", userId, null, ct));

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction tx, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExportItem>>([]);

    private sealed record Doc(Guid Id, DateTimeOffset Created, JsonObject Node);
    private sealed record Export(Guid Id, DateTimeOffset Created, JsonObject Node);

    public async Task WriteItemAsync(DbTransaction tx, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Lecture) return;
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("docs");
            json.WriteStartObject();
            json.WriteStartArray("demoDocs");
            await DocPagesAsync(tx, userId, item.Id, async page => { foreach (var d in page) d.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteStartArray("exports");
            await ExportPagesAsync(tx, userId, item.Id, async page => { foreach (var e in page) e.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }

        writer.Block(new ExportBlock.Heading(2, "Demo Docs"));
        var docs = 0;
        await DocPagesAsync(tx, userId, item.Id, async page =>
        {
            if (docs == 0) writer.Block(new ExportBlock.Paragraph("A Demo Doc is a stand-in document kept inside Tether. Nothing was written to a Google account. Its full text is in this lecture's file in the data folder."));
            docs += page.Count;
            writer.Block(new ExportBlock.BulletList([.. page.Select(d =>
                $"\"{d.Node["title"]!.GetValue<string>()}\", version {d.Node["version"]!.GetValue<int>()}, last changed {ExportText.Instant(d.Node["updatedAt"]!.GetValue<DateTimeOffset>())}")]));
            await writer.YieldAsync(ct);
        }, ct);
        var exports = 0;
        await ExportPagesAsync(tx, userId, item.Id, async page =>
        {
            if (exports == 0) writer.Block(new ExportBlock.Heading(3, "Each time you exported these notes"));
            exports += page.Count;
            writer.Block(new ExportBlock.BulletList([.. page.Select(e =>
                $"{ExportText.Instant(e.Created)}: {OutcomeWord(e.Node["outcome"]!.GetValue<string>())}" +
                (e.Node["errorCode"] is JsonValue c ? $" ({ErrorWord(c.GetValue<string>())})" : ""))]));
            await writer.YieldAsync(ct);
        }, ct);
        if (docs == 0 && exports == 0) writer.Block(new ExportBlock.Paragraph("These notes were not exported to a Demo Doc."));
    }

    public async Task WriteAccountAsync(DbTransaction tx, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Records) return;
        const string Sql =
            "SELECT id, session_id, export_id, action, provider, error_code, notes_revision, block_count, attempt, at FROM docs.audit_events " +
            "WHERE user_id = @u AND (at, id) > (@after_t, @after_id) ORDER BY at, id LIMIT @page";
        static (Guid Id, DateTimeOffset At, JsonObject Node) Map(DbDataReader r) => (r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(9), new JsonObject
        {
            ["lectureId"] = r.GetGuid(1).ToString("D"), ["exportId"] = r.IsDBNull(2) ? null : WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(2)),
            ["action"] = r.GetString(3), ["provider"] = r.GetString(4), ["errorCode"] = r.IsDBNull(5) ? null : r.GetString(5),
            ["notesRevision"] = r.IsDBNull(6) ? null : r.GetInt32(6), ["blockCount"] = r.GetInt32(7), ["attempt"] = r.GetInt32(8),
            ["at"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(9)),
        });
        if (writer.Part == ExportPart.Json)
        {
            var json = writer.BeginMember("docs");
            json.WriteStartObject();
            json.WriteStartArray("audit");
            await ExportSql.PagesAsync(tx, Sql, userId, null, Map, x => (x.At, x.Id), async page => { foreach (var x in page) x.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
            json.WriteEndArray();
            json.WriteEndObject();
            return;
        }
        writer.Block(new ExportBlock.Heading(2, "Exports to Demo Docs"));
        var any = false;
        await ExportSql.PagesAsync(tx, Sql, userId, null, Map, x => (x.At, x.Id), async page =>
        {
            any = true;
            writer.Block(new ExportBlock.BulletList([.. page.Select(a => $"{ExportText.Instant(a.At)}: {ActionWord(a.Node["action"]!.GetValue<string>())}")]));
            await writer.YieldAsync(ct);
        }, ct);
        if (!any) writer.Block(new ExportBlock.Paragraph("Nothing yet."));
    }

    private static Task DocPagesAsync(DbTransaction tx, Guid userId, Guid lecture, Func<List<Doc>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT id, title, blocks::text, version, created_at, updated_at, origin_export_id FROM docs.demo_docs " +
            "WHERE user_id = @u AND session_id = @id AND (created_at, id) > (@after_t, @after_id) ORDER BY created_at, id LIMIT @page", userId, lecture,
            r => new Doc(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(4), new JsonObject
            {
                ["id"] = WireId.Format(DocsConstants.DocPrefix, r.GetGuid(0)), ["title"] = r.GetString(1), ["blocks"] = JsonNode.Parse(r.GetString(2)),
                ["version"] = r.GetInt32(3), ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(4)), ["updatedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(5)),
                ["originExportId"] = r.IsDBNull(6) ? null : WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(6)),
            }), d => (d.Created, d.Id), onPage, ct);

    private static Task ExportPagesAsync(DbTransaction tx, Guid userId, Guid lecture, Func<List<Export>, Task> onPage, CancellationToken ct) =>
        ExportSql.PagesAsync(tx,
            "SELECT id, notes_id, provider, mode, status, outcome, content_digest, doc_id, doc_version, attempt, error_code, created_at, completed_at " +
            "FROM docs.doc_exports WHERE user_id = @u AND session_id = @id AND (created_at, id) > (@after_t, @after_id) ORDER BY created_at, id LIMIT @page", userId, lecture,
            r => new Export(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(11), new JsonObject
            {
                ["id"] = WireId.Format(DocsConstants.ExportPrefix, r.GetGuid(0)), ["notesId"] = "nt_" + r.GetGuid(1).ToString("N"), ["provider"] = r.GetString(2),
                ["mode"] = r.GetString(3), ["status"] = r.GetString(4), ["outcome"] = r.GetString(5), ["contentDigest"] = r.GetString(6),
                ["docId"] = r.IsDBNull(7) ? null : WireId.Format(DocsConstants.DocPrefix, r.GetGuid(7)), ["docVersion"] = r.IsDBNull(8) ? null : r.GetInt32(8),
                ["attempt"] = r.GetInt32(9), ["errorCode"] = r.IsDBNull(10) ? null : r.GetString(10),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(11)), ["completedAt"] = r.IsDBNull(12) ? null : JsonValue.Create(r.GetFieldValue<DateTimeOffset>(12)),
            }), e => (e.Created, e.Id), onPage, ct);

    private static string OutcomeWord(string outcome) => outcome switch
    {
        "created" => "a Demo Doc was made", "updated" => "the Demo Doc was updated", "unchanged" => "nothing had changed", "failed" => "the export did not work",
        _ => "an export",
    };

    private static string ErrorWord(string code) => code switch
    {
        "provider_unavailable" => "the Demo Doc store was not available", "rate_limited" => "too many exports in a short time",
        "provider_rejected" => "the Demo Doc store refused it", "reconnect_required" => "the connection had to be renewed",
        "doc_changed_outside" => "the Demo Doc had been changed elsewhere", "quota_exceeded" => "the Demo Doc limit was reached", _ => "another problem",
    };

    private static string ActionWord(string action) => action switch
    {
        "export_created" => "notes exported to a new Demo Doc", "export_updated" => "a Demo Doc updated", "export_unchanged" => "an export found nothing to change",
        "export_failed" => "an export did not work", "doc_deleted" => "a Demo Doc was deleted", _ => "a Demo Doc action",
    };
}
