using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Tether.SharedKernel.Http;

/// <summary>
/// Reads a JSON request body with a streaming cap, a read deadline and strict parsing (API_CONTRACTS_P2 section 2.1). Moved here from the Docs
/// module unchanged (account.v1 section 1): a route that reads its body with this, never by framework binding, can only answer the codes it maps
/// the <see cref="Failure"/> values to, so the host's own <c>payload_too_large</c> and <c>unsupported_media_type</c> never reach it by accident.
/// </summary>
public static class JsonBody
{
    public enum Failure { None, TooLarge, Unsupported, TimedOut }

    public static readonly JsonSerializerOptions Out = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default,
    };

    public static bool IsJson(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        var semi = contentType.IndexOf(';');
        return string.Equals((semi < 0 ? contentType : contentType[..semi]).Trim(), "application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads at most <paramref name="cap"/> bytes (counted while reading; Content-Length is never trusted) within <paramref name="readTimeout"/>.</summary>
    public static async Task<(byte[]? Bytes, Failure Failure)> ReadBytesAsync(HttpContext http, int cap, TimeSpan readTimeout, CancellationToken ct)
    {
        if (!IsJson(http.Request.ContentType)) return (null, Failure.Unsupported);
        if (http.Request.ContentLength is { } cl && cl > cap) return (null, Failure.TooLarge);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(readTimeout);
        using var ms = new MemoryStream();
        var buffer = new byte[1024];
        try
        {
            int n;
            while ((n = await http.Request.Body.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (ms.Length + n > cap) return (null, Failure.TooLarge);
                ms.Write(buffer, 0, n);
            }
        }
        catch (BadHttpRequestException b) when (b.StatusCode == 413) { return (null, Failure.TooLarge); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, Failure.TimedOut); }
        catch (BadHttpRequestException b) when (b.StatusCode == 408) { return (null, Failure.TimedOut); }
        return (ms.ToArray(), Failure.None);
    }

    /// <summary>Strict parse: duplicate members, comments, trailing commas, invalid UTF-8 and deep nesting are all a failure (null), never an exception.</summary>
    public static JsonDocument? TryParse(byte[] body)
    {
        if (body.Length == 0) return null;
        try
        {
            return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, AllowDuplicateProperties = false });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }
}
