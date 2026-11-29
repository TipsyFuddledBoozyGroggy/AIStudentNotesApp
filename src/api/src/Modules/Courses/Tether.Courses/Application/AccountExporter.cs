using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Courses.Application;

/// <summary>
/// Courses' part of the export (account.v1 section 4; ADR-021 section 3.1): every course of the account, archived ("hidden") ones included,
/// oldest first, into <c>data/courses.json</c> (read in keyset pages); and one item per course, so Identity can give each course its folder of
/// pages and its lectures and syllabi a parent, with the course's details as blocks on the index page. Raw SQL on Identity's read-only
/// snapshot, every statement filtered on <c>user_id</c> (the EF query filter does not see raw SQL). The row version (xmin) is not exported.
/// </summary>
internal sealed class CoursesAccountExporter : IAccountDataExporter
{
    public string Module => "courses";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction transaction, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct) =>
        new(await ExportSql.ScalarLongAsync(transaction,
            "SELECT coalesce(sum(octet_length(name) + coalesce(octet_length(code), 0) + coalesce(octet_length(term), 0) + " +
            "coalesce(octet_length(instructor), 0) + coalesce(octet_length(color), 0)), 0) FROM courses.courses WHERE user_id = @u", userId, null, ct), 0);

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        var n = 0;
        return await ExportSql.RowsAsync(transaction, "SELECT id, name FROM courses.courses WHERE user_id = @u ORDER BY created_at, id", userId, null,
            r => new ExportItem(ExportItemKind.Course, r.GetGuid(0), null, (n++).ToString("D6"), r.GetString(1), null), ct);
    }

    /// <summary>A course has no JSON file of its own; its details are blocks under its heading on the index page.</summary>
    public async Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct)
    {
        if (item.Kind != ExportItemKind.Course || writer.Part != ExportPart.Page) return;
        var rows = await ExportSql.RowsAsync(transaction, "SELECT code, term, instructor, archived_at FROM courses.courses WHERE id = @id AND user_id = @u", userId, item.Id,
            r => (Code: r.IsDBNull(0) ? null : r.GetString(0), Term: r.IsDBNull(1) ? null : r.GetString(1), Instructor: r.IsDBNull(2) ? null : r.GetString(2),
                Archived: r.IsDBNull(3) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(3)), ct);
        var c = rows.Single();
        if (c.Code is { } code) writer.Block(new ExportBlock.KeyValue("Code", code));
        if (c.Term is { } term) writer.Block(new ExportBlock.KeyValue("Term", term));
        if (c.Instructor is { } instructor) writer.Block(new ExportBlock.KeyValue("Instructor", instructor));
        if (c.Archived is { } at) writer.Block(new ExportBlock.KeyValue("Hidden", "archived on " + ExportText.Instant(at)));
    }

    public async Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Courses || writer.Part != ExportPart.Json) return;
        var json = writer.BeginMember("courses");
        json.WriteStartArray();
        await ExportSql.PagesAsync(transaction,
            "SELECT id, name, code, term, instructor, color, created_at, updated_at, archived_at FROM courses.courses " +
            "WHERE user_id = @u AND (created_at, id) > (@after_t, @after_id) ORDER BY created_at, id LIMIT @page", userId, null,
            r => (Key: (r.GetFieldValue<DateTimeOffset>(6), r.GetGuid(0)), Node: new JsonObject
            {
                ["id"] = r.GetGuid(0).ToString("D"),
                ["name"] = r.GetString(1),
                ["code"] = Text(r, 2),
                ["term"] = Text(r, 3),
                ["instructor"] = Text(r, 4),
                ["color"] = Text(r, 5),
                ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(6)),
                ["updatedAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(7)),
                ["archivedAt"] = r.IsDBNull(8) ? null : JsonValue.Create(r.GetFieldValue<DateTimeOffset>(8)),
            }), x => x.Key,
            async page => { foreach (var x in page) x.Node.WriteTo(json); await writer.YieldAsync(ct); }, ct);
        json.WriteEndArray();
    }

    private static JsonNode? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetString(i));
}
