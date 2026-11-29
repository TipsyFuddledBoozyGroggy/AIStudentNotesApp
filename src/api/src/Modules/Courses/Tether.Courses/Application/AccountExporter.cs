using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;

namespace Tether.Courses.Application;

/// <summary>
/// Courses' part of the export (account.v1 section 4; ADR-021 section 3.1): every course of the account, archived ("hidden") ones included,
/// oldest first, into <c>data/courses.json</c>; and one item per course, so Identity can give each course its folder of pages and place its
/// lectures and syllabi under it. Raw SQL on Identity's read-only snapshot transaction, every statement filtered on <c>user_id</c> (the EF
/// query filter does not see raw SQL). The row version (xmin) is internal and not exported.
/// </summary>
internal sealed class CoursesAccountExporter : IAccountDataExporter
{
    private const string Columns = "id, name, code, term, instructor, color, created_at, updated_at, archived_at";

    public string Module => "courses";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using var cmd = Command(transaction,
            "SELECT coalesce(sum(octet_length(name) + coalesce(octet_length(code), 0) + coalesce(octet_length(term), 0) + " +
            "coalesce(octet_length(instructor), 0) + coalesce(octet_length(color), 0)), 0) FROM courses.courses WHERE user_id = @u", userId);
        return new ExportMeasure(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)), 0);
    }

    public async Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        var items = new List<ExportItem>();
        await using var cmd = Command(transaction, "SELECT id, name, created_at FROM courses.courses WHERE user_id = @u ORDER BY created_at, id", userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var n = 0;
        while (await r.ReadAsync(ct))
            items.Add(new ExportItem(ExportItemKind.Course, r.GetGuid(0), null, (n++).ToString("D6"), r.GetString(1), null));
        return items;
    }

    public Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct) =>
        Task.CompletedTask; // the course page's blocks come with the HTML pages (run 2); a course has no JSON file of its own

    public async Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        var courses = new JsonArray();
        await using (var cmd = Command(transaction, $"SELECT {Columns} FROM courses.courses WHERE user_id = @u ORDER BY created_at, id", userId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                courses.Add(new JsonObject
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
                });
        } // the reader is closed before anything is handed on
        writer.AddMember(ExportAccountFile.Courses, "courses", courses);
    }

    private static JsonNode? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetString(i));

    private static DbCommand Command(DbTransaction tx, string sql, Guid userId)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var p = cmd.CreateParameter();
        p.ParameterName = "u";
        p.Value = userId;
        cmd.Parameters.Add(p);
        return cmd;
    }
}
