using System.Data.Common;

namespace Tether.SharedKernel.Account;

/// <summary>
/// Raw, parameterised reads for <see cref="IAccountDataExporter"/> implementations on the export's shared read-only transaction: the user id is
/// always parameter <c>@u</c> (every statement must filter on it; the EF query filters do not see raw SQL), an item id, when given, <c>@id</c>,
/// and any extra parameters by name (keyset positions <c>@after_*</c>, id arrays <c>@ids</c>). Each read is buffered to the end and its reader
/// closed before the call returns, so one reader at a time is open on the connection. Long lists go through <see cref="PageSize"/>-row pages.
/// </summary>
public static class ExportSql
{
    /// <summary>The most rows one statement returns for a long list (transcript events, records). About a few MiB of strings at the caps.</summary>
    public const int PageSize = 1000;

    public static DbCommand Command(DbTransaction tx, string sql, Guid userId, Guid? id, params (string Name, object Value)[] extra)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Add(cmd, "u", userId);
        if (id is { } v) Add(cmd, "id", v);
        foreach (var (name, value) in extra) Add(cmd, name, value);
        return cmd;
    }

    private static void Add(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    public static async Task<long> ScalarLongAsync(DbTransaction tx, string sql, Guid userId, Guid? id, CancellationToken ct, params (string Name, object Value)[] extra)
    {
        await using var cmd = Command(tx, sql, userId, id, extra);
        var o = await cmd.ExecuteScalarAsync(ct);
        return o is null or DBNull ? 0 : Convert.ToInt64(o);
    }

    public static async Task<List<T>> RowsAsync<T>(DbTransaction tx, string sql, Guid userId, Guid? id, Func<DbDataReader, T> map, CancellationToken ct,
        params (string Name, object Value)[] extra)
    {
        var rows = new List<T>();
        await using var cmd = Command(tx, sql, userId, id, extra);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(map(r));
        return rows;
    }

    /// <summary>
    /// Keyset paging over <c>(occurred_at, id)</c>-style keys. <paramref name="sql"/> must filter on <c>(time_column, id) &gt; (@after_t, @after_id)</c>,
    /// order by the same two columns and end with <c>LIMIT @page</c>; <paramref name="key"/> returns a row's key. Each page is read, closed,
    /// then handed to <paramref name="onPage"/> (which writes it and yields), and the next page starts after the last key.
    /// </summary>
    public static async Task PagesAsync<T>(DbTransaction tx, string sql, Guid userId, Guid? id, Func<DbDataReader, T> map, Func<T, (DateTimeOffset, Guid)> key,
        Func<List<T>, Task> onPage, CancellationToken ct, params (string Name, object Value)[] extra)
    {
        var after = (DateTimeOffset.MinValue, Guid.Empty);
        while (true)
        {
            var page = await RowsAsync(tx, sql, userId, id, map, ct,
                [.. extra, ("after_t", after.Item1), ("after_id", after.Item2), ("page", PageSize)]);
            if (page.Count == 0) return;
            await onPage(page);
            if (page.Count < PageSize) return;
            after = key(page[^1]);
        }
    }
}
