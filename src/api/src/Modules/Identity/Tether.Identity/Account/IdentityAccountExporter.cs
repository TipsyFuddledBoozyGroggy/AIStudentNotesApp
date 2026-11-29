using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;

namespace Tether.Identity.Account;

/// <summary>
/// Identity's part of the export (account.v1 section 4): <c>data/account.json</c> member <c>account</c> with the display name, the email address,
/// when the account was made, the sign-in provider and <c>schoolOrWorkAccount</c> (the stored <c>hosted_domain_present</c>). The provider is
/// derived in SQL from the subject's prefix, so the external subject itself never leaves the database. Login sessions, sign-ins in flight and
/// the key ring are excluded (the README says so in plain words); nothing here reads them.
/// </summary>
internal sealed class IdentityAccountExporter : IAccountDataExporter
{
    public string Module => "identity";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using var cmd = Command(transaction, "SELECT coalesce(sum(octet_length(email) + octet_length(display_name)), 0) FROM identity.users WHERE id = @u", userId);
        return new ExportMeasure(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)), 0);
    }

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportItemWriter writer, CancellationToken ct) => Task.CompletedTask;

    public async Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportAccountWriter writer, CancellationToken ct)
    {
        JsonObject? account = null;
        await using (var cmd = Command(transaction,
            "SELECT display_name, email, created_at, starts_with(external_subject, 'google:'), starts_with(external_subject, 'dev:'), hosted_domain_present " +
            "FROM identity.users WHERE id = @u", userId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                var provider = r.GetBoolean(3) ? "google" : r.GetBoolean(4) ? "dev"
                    : throw new InvalidOperationException("The account has a sign-in provider the export does not know.");
                account = new JsonObject
                {
                    ["displayName"] = r.GetString(0),
                    ["email"] = r.GetString(1),
                    ["createdAt"] = JsonValue.Create(r.GetFieldValue<DateTimeOffset>(2)),
                    ["signInProvider"] = provider,
                    ["schoolOrWorkAccount"] = r.IsDBNull(5) ? null : JsonValue.Create(r.GetBoolean(5)),
                };
            }
        } // the reader is closed before anything is handed on
        writer.AddMember(ExportAccountFile.Account, "account",
            account ?? throw new InvalidOperationException("The account row is not in the snapshot (erased before the export began)."));
    }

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
