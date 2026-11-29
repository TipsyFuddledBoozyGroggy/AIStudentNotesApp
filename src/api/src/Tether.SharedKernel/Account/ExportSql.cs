using System.Data.Common;

namespace Tether.SharedKernel.Account;

/// <summary>
/// Raw, parameterised reads for <see cref="IAccountDataExporter"/> implementations on the export's shared read-only transaction: the user id is
/// always parameter <c>@u</c> (every statement must filter on it; the EF query filters do not see raw SQL) and an item id, when given, <c>@id</c>.
/// Each read is buffered to the end and its reader closed before the call returns, so one reader at a time is open on the connection.
/// </summary>
public static class ExportSql
{
    public static DbCommand Command(DbTransaction tx, string sql, Guid userId, Guid? id)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Add(cmd, "u", userId);
        if (id is { } v) Add(cmd, "id", v);
        return cmd;
    }

    private static void Add(DbCommand cmd, string name, Guid value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    public static async Task<long> ScalarLongAsync(DbTransaction tx, string sql, Guid userId, Guid? id, CancellationToken ct)
    {
        await using var cmd = Command(tx, sql, userId, id);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    public static async Task<List<T>> RowsAsync<T>(DbTransaction tx, string sql, Guid userId, Guid? id, Func<DbDataReader, T> map, CancellationToken ct)
    {
        var rows = new List<T>();
        await using var cmd = Command(tx, sql, userId, id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(map(r));
        return rows;
    }
}
