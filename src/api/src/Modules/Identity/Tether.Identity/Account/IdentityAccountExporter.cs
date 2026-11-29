using System.Data.Common;
using System.Text.Json.Nodes;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;

namespace Tether.Identity.Account;

/// <summary>
/// Identity's part of the export (account.v1 section 4): <c>data/account.json</c> member <c>account</c> with the display name, the email address,
/// when the account was made, the sign-in provider and <c>schoolOrWorkAccount</c> (the stored <c>hosted_domain_present</c>), and the same as the
/// "Your account" block on the index page. The provider is derived in SQL from the subject's prefix, so the external subject itself never
/// leaves the database. Login sessions, sign-ins in flight and the key ring are excluded (the README says so in plain words); nothing here
/// reads them.
/// </summary>
internal sealed class IdentityAccountExporter : IAccountDataExporter
{
    public string Module => "identity";

    public async Task<ExportMeasure> MeasureAsync(DbTransaction transaction, Guid userId, IReadOnlyList<ExportItem> items, CancellationToken ct) =>
        new(await ExportSql.ScalarLongAsync(transaction, "SELECT coalesce(sum(octet_length(email) + octet_length(display_name)), 0) FROM identity.users WHERE id = @u", userId, null, ct), 0);

    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction transaction, Guid userId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ExportItem>>([]);

    public Task WriteItemAsync(DbTransaction transaction, Guid userId, ExportItem item, IExportWriter writer, CancellationToken ct) => Task.CompletedTask;

    private sealed record Row(string Name, string Email, DateTimeOffset Created, string Provider, bool? School);

    public async Task WriteAccountAsync(DbTransaction transaction, Guid userId, IExportWriter writer, CancellationToken ct)
    {
        if (writer.File != ExportFile.Account) return;
        var rows = await ExportSql.RowsAsync(transaction,
            "SELECT display_name, email, created_at, starts_with(external_subject, 'google:'), starts_with(external_subject, 'dev:'), hosted_domain_present " +
            "FROM identity.users WHERE id = @u", userId, null,
            r => new Row(r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2),
                r.GetBoolean(3) ? "google" : r.GetBoolean(4) ? "dev" : throw new InvalidOperationException("The account has a sign-in provider the export does not know."),
                r.IsDBNull(5) ? null : r.GetBoolean(5)), ct);
        var a = rows.SingleOrDefault() ?? throw new InvalidOperationException("The account row is not in the snapshot (erased before the export began).");
        if (writer.Part == ExportPart.Json)
        {
            writer.Member("account", new JsonObject
            {
                ["displayName"] = a.Name, ["email"] = a.Email, ["createdAt"] = JsonValue.Create(a.Created), ["signInProvider"] = a.Provider,
                ["schoolOrWorkAccount"] = a.School is { } s ? JsonValue.Create(s) : null,
            });
            return;
        }
        if (a.Name.Length > 0) writer.Block(new ExportBlock.KeyValue("Name", a.Name));
        writer.Block(new ExportBlock.KeyValue("Email address", a.Email));
        writer.Block(new ExportBlock.KeyValue("Joined", ExportText.Instant(a.Created)));
        writer.Block(new ExportBlock.KeyValue("You sign in with", a.Provider == "google" ? "Google" : "the development sign-in (test accounts only)"));
        writer.Block(new ExportBlock.KeyValue("School or work account", a.School switch { true => "yes, Google said so", false => "no", null => "not known" }));
    }
}
