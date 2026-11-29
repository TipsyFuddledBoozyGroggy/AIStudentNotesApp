using System.Text.Json;
using Tether.Identity.Persistence;
using Tether.SharedKernel;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tether.Identity.Account;

/// <summary>
/// The three account.v1 routes (contract section 2). The host pipeline answers the first three checks of section 1 (Origin 403, the rate
/// buckets 429, the session 401, in that order); these handlers do the rest in the contract's order. Both POST routes read their body with the
/// counted reader (<see cref="JsonBody"/>), never by framework binding, so only the codes of section 6 can come back.
/// </summary>
internal static class AccountEndpoints
{
    public static void Map(IEndpointRouteBuilder api, AccountOptions options)
    {
        api.MapGet("/me/data-controls", DataControlsAsync); // the general per-user read bucket
        api.MapPost("/me/export", ExportAsync).WithSeparateRateBucket(AccountArea.ExportBucket, options.ExportPermitPerMinute);
        api.MapPost("/me/erasure", EraseAsync).WithSeparateRateBucket(AccountArea.ErasureBucket, options.ErasurePermitPerMinute);
    }

    // ---------------------------------------------------------------- GET /me/data-controls

    private static async Task<IResult> DataControlsAsync(HttpContext http, IdentityDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (Caller(http) is not { } caller) return AccountProblems.Unauthenticated();
        var age = await LoginSessionAgeAsync(db, clock, caller, ct);
        if (age is null) return AccountProblems.Unauthenticated();
        var live = http.RequestServices.GetService<IAccountLiveLecture>() is { } probe ? await probe.FindLiveAsync(caller.UserId, ct) : null;
        var fresh = IsFresh(age.Value);
        var secondsLeft = fresh ? (int)Math.Clamp(Math.Floor(AccountArea.RecentSignInWindowSeconds - age.Value.TotalSeconds), 0, AccountArea.RecentSignInWindowSeconds) : 0;
        return Results.Json(new DataControlsDto(
            new RecentSignInDto(fresh, secondsLeft, AccountArea.RecentSignInWindowSeconds),
            live is { } id ? new LiveLectureDto(id.ToString("D")) : null,
            GoogleCopiesPossible: false), JsonBody.Out);
    }

    // ---------------------------------------------------------------- POST /me/export

    private static async Task<IResult> ExportAsync(HttpContext http, ExportLimiter limiter, ExportService export, CancellationToken ct)
    {
        if (Caller(http) is not { } caller) return AccountProblems.Unauthenticated();
        if (IsCrossSiteFetch(http.Request)) return AccountProblems.CsrfFailed(); // step 4, the syllabus export rule
        var (body, problem) = await ReadBodyAsync(http, ct);                    // steps 5 to 7
        if (problem is not null) return problem;
        using (body)
        {
            if (body!.RootElement.ValueKind != JsonValueKind.Object || body.RootElement.EnumerateObject().Any()) return AccountProblems.Validation();
        }
        // step 8, contract section 4 "before the first byte": the per-user limits first (section 5), then the service's size pre-check
        var decision = limiter.TryAcquire(caller.UserId);
        if (decision.Lease is not { } lease)
        {
            http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return AccountProblems.RateLimited();
        }
        using (lease) return await export.RunAsync(http, caller.UserId);
    }

    // ---------------------------------------------------------------- POST /me/erasure

    private static async Task<IResult> EraseAsync(HttpContext http, IdentityDbContext db, TimeProvider clock, ErasureService erasure, CancellationToken ct)
    {
        if (Caller(http) is not { } caller) return AccountProblems.Unauthenticated();
        var (body, problem) = await ReadBodyAsync(http, ct);                    // steps 5 to 7
        if (problem is not null) return problem;
        using (body)
        {
            if (!IsDeleteEverything(body!.RootElement)) return AccountProblems.Validation();
        }

        // (a) the live check first: a new sign-in revokes this login session and so would close its audio socket mid-recording.
        if (http.RequestServices.GetService<IAccountLiveLecture>() is { } live && await live.FindLiveAsync(caller.UserId, ct) is not null)
            return Problems.InvalidState();
        // (b) a sign-in within the last 600 seconds (PO-20cl 1).
        var age = await LoginSessionAgeAsync(db, clock, caller, ct);
        if (age is null) return AccountProblems.Unauthenticated();
        if (!IsFresh(age.Value)) return AccountProblems.ReauthRequired();

        var result = await erasure.EraseAsync(caller.UserId, http.RequestAborted);
        switch (result)
        {
            case ErasureResult.Deleted or ErasureResult.AlreadyGone:
                await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme); // the cookie is expired in this response
                return Results.Json(new ErasureResponseDto("deleted"), JsonBody.Out);
            case ErasureResult.LiveLecture:
                return Problems.InvalidState();
            case ErasureResult.Conflict:
                return AccountProblems.ConcurrencyConflict();
            default:
                // The COMMIT got no answer and could not be read back: the web treats a 5xx as "no answer" and asks GET /me later (section 3).
                return new ApiProblemResult(StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong on our side.");
        }
    }

    // ---------------------------------------------------------------- helpers

    private readonly record struct CallerIds(Guid UserId, Guid LoginSessionId);

    private static CallerIds? Caller(HttpContext http) =>
        AuthClaims.UserIdOf(http.User) is { } u && AuthClaims.SessionIdOf(http.User) is { } s ? new CallerIds(u, s) : null;

    private static bool IsFresh(TimeSpan age) => age <= TimeSpan.FromSeconds(AccountArea.RecentSignInWindowSeconds);

    /// <summary>Age of the login session behind the request by the server clock (<c>identity.sessions.created_at</c>, never changed by the sliding refresh).</summary>
    private static async Task<TimeSpan?> LoginSessionAgeAsync(IdentityDbContext db, TimeProvider clock, CallerIds caller, CancellationToken ct)
    {
        var created = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == caller.LoginSessionId && s.UserId == caller.UserId && s.RevokedAt == null)
            .Select(s => (DateTimeOffset?)s.CreatedAt).FirstOrDefaultAsync(ct);
        if (created is null) return null;
        // created_at is stored to the microsecond; truncate "now" the same way so a sign-in exactly 600 s ago reads 600 s, not 600.0000009 s
        var now = clock.GetUtcNow();
        var age = now.AddTicks(-(now.Ticks % 10)) - created.Value;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    /// <summary>Contract section 1 step 4 (the syllabus export rule): <c>Sec-Fetch-Site</c>, when present, appears once and is exactly same-origin or none.</summary>
    private static bool IsCrossSiteFetch(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"];
        if (site.Count == 0) return false;
        return site.Count != 1 || !(string.Equals(site[0], "same-origin", StringComparison.Ordinal) || string.Equals(site[0], "none", StringComparison.Ordinal));
    }

    /// <summary>Steps 5 to 7 of contract section 1: media type (415), the 1 KB cap (413) and a strict parse (400). A read that times out is 400.</summary>
    private static async Task<(JsonDocument? Body, IResult? Problem)> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        var (bytes, failure) = await JsonBody.ReadBytesAsync(http, AccountOptions.BodyBytes, AccountOptions.BodyReadTimeout, ct);
        switch (failure)
        {
            case JsonBody.Failure.Unsupported: return (null, AccountProblems.UnsupportedMediaType());
            case JsonBody.Failure.TooLarge: return (null, AccountProblems.PayloadTooLarge());
            case JsonBody.Failure.TimedOut: return (null, AccountProblems.Validation());
        }
        var doc = JsonBody.TryParse(bytes!);
        return doc is null ? (null, AccountProblems.Validation()) : (doc, null);
    }

    /// <summary>Exactly <c>{"confirm":{"deleteEverything":true}}</c>: no other member at either level, the JSON literal true (duplicates were refused by the parse).</summary>
    private static bool IsDeleteEverything(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        var members = root.EnumerateObject().ToList();
        if (members is not [{ Name: "confirm" } confirm] || confirm.Value.ValueKind != JsonValueKind.Object) return false;
        var inner = confirm.Value.EnumerateObject().ToList();
        return inner is [{ Name: "deleteEverything" } flag] && flag.Value.ValueKind == JsonValueKind.True;
    }

    private sealed record DataControlsDto(RecentSignInDto RecentSignIn, LiveLectureDto? LiveLecture, bool GoogleCopiesPossible);
    private sealed record RecentSignInDto(bool Fresh, int SecondsLeft, int WindowSeconds);
    private sealed record LiveLectureDto(string SessionId);
    private sealed record ErasureResponseDto(string State);
}

/// <summary>
/// The closed problem set of contract section 6, each with its fixed text as both title and detail. The texts are the host's own
/// (<see cref="Problems"/>), so a host-made 401, 403, 405, 413, 415 or 429 and a route-made one read the same.
/// </summary>
internal static class AccountProblems
{
    public const string ValidationText = "The request was invalid.";
    public const string UnauthenticatedText = "Please sign in.";
    public const string CsrfText = "Request origin was not accepted.";
    public const string ReauthText = "Sign in again to continue.";
    public const string ConflictText = "The resource was changed by another request.";
    public const string PayloadTooLargeText = "The request body is too large.";
    public const string UnsupportedText = "Unsupported media type.";
    public const string ExportTooLargeText = "Your data is too large to download in one file.";

    private static IResult P(int status, string code, string text) => new ApiProblemResult(status, code, text, text);

    public static IResult Validation() => P(400, "validation_failed", ValidationText);
    public static IResult Unauthenticated() => P(401, "unauthenticated", UnauthenticatedText);
    public static IResult CsrfFailed() => P(403, "csrf_failed", CsrfText);
    public static IResult ReauthRequired() => P(403, "reauth_required", ReauthText);
    public static IResult ConcurrencyConflict() => P(409, "concurrency_conflict", ConflictText);
    public static IResult PayloadTooLarge() => P(413, "payload_too_large", PayloadTooLargeText);
    public static IResult UnsupportedMediaType() => P(415, "unsupported_media_type", UnsupportedText);
    public static IResult ExportTooLarge() => P(413, "export_too_large", ExportTooLargeText);
    /// <summary>The host's own 429 body (no detail), so an in-process export refusal reads like a bucket refusal; the caller sets Retry-After.</summary>
    public static IResult RateLimited() => Problems.ForStatus(StatusCodes.Status429TooManyRequests);
}
