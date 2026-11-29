using System.Security.Cryptography;
using System.Text;
using Tether.SharedKernel.Security;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tether.Identity.Account;

/// <summary>
/// account.v1 (docs/API_CONTRACTS_ACCOUNT.md, frozen): "Your data" routes. Registration and limits for the area; the routes are in
/// <see cref="AccountEndpoints"/>, erasure in <see cref="ErasureService"/>, the export in <see cref="ExportService"/>. Everything here is
/// internal to Identity.
/// </summary>
internal static class AccountArea
{
    /// <summary>Contract section 2: a login session is "fresh" for erasure while it was created at most this long ago (PO-20cl 1).</summary>
    public const int RecentSignInWindowSeconds = 600;

    public const string ErasureBucket = "account-erasure";
    public const string ExportBucket = "account-export";

    /// <summary>Contract section 5 defaults (configuration keys with the RateLimiting: prefix), for the host's N-05 check and warning.</summary>
    public static readonly IReadOnlyList<(string Key, int Default)> RateLimitDefaults =
    [
        ("RateLimiting:AccountErasurePermitPerMinute", 3),
        ("RateLimiting:AccountExportPermitPerMinute", 2),
        // contract section 5: the export's in-process limits (ExportLimiter); 1 in flight per user is fixed, not configurable
        ("RateLimiting:AccountExportInFlightTotal", 2),
        ("RateLimiting:AccountExportPerHour", 5),
    ];

    public static void AddServices(IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(AccountOptions.From(config));
        services.AddSingleton<ExportAbortRegistry>();
        services.AddSingleton(ExportOptions.From(config));
        services.AddSingleton<ExportLimiter>();
        services.AddScoped<ExportService>();
        services.AddScoped<Tether.SharedKernel.Account.IAccountDataExporter, IdentityAccountExporter>();
        services.AddSingleton(sp => new ErasureLedger(sp.GetRequiredService<DerivedKeys>().Derive(DerivedKeys.Labels.ErasureLedger)));
        services.AddScoped<ErasureService>();
    }

    public static void Map(IEndpointRouteBuilder api, IServiceProvider services) =>
        AccountEndpoints.Map(api, services.GetRequiredService<AccountOptions>());
}

internal sealed record AccountOptions(int ErasurePermitPerMinute, int ExportPermitPerMinute)
{
    /// <summary>Contract section 1 step 6: the body cap of both POST routes.</summary>
    public const int BodyBytes = 1024;
    /// <summary>A body that has not arrived by then is <c>400 validation_failed</c> (contract section 1), as in Docs.</summary>
    public static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(10);

    public static AccountOptions From(IConfiguration c)
    {
        int Positive(string key, int fallback)
        {
            var v = c.GetValue(key, fallback);
            return v > 0 ? v : throw new InvalidOperationException($"{key} must be a positive number (was {v}).");
        }
        return new AccountOptions(
            Positive(AccountArea.RateLimitDefaults[0].Key, AccountArea.RateLimitDefaults[0].Default),
            Positive(AccountArea.RateLimitDefaults[1].Key, AccountArea.RateLimitDefaults[1].Default));
    }
}

/// <summary>
/// Contract section 3: <c>subjectHmac</c> = HMAC-SHA256, under the derived key <see cref="DerivedKeys.Labels.ErasureLedger"/>, of the old user id
/// (its lower-case hyphenated text in UTF-8), as lower-case hex. Lets an operator re-erase an account a database restore brought back, without
/// the log ever holding the id. Plays no part in sign-in (PO-20cl 2, LD-2026-11-29 (10)). Holds key material: never log the key.
/// </summary>
internal sealed class ErasureLedger(byte[] key)
{
    public string SubjectHmac(Guid userId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(userId.ToString("D"))));
}
