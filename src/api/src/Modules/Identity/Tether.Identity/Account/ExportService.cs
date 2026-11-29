using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Tether.Identity.Persistence;
using Tether.SharedKernel.Account;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Tether.Identity.Account;

/// <summary>
/// account.v1 section 4, "Download a copy of your data", after the route's checks and the limiter (<see cref="AccountEndpoints"/>):
/// <list type="number">
/// <item>registers with <see cref="ExportAbortRegistry"/> (an erasure of the same user aborts it) under one budget of 120 seconds;</item>
/// <item>opens ONE <c>REPEATABLE READ, READ ONLY</c> transaction on one connection, shared by every exporter (raw SQL, one reader at a time);</item>
/// <item>the size pre-check inside that snapshot, within 10 seconds: over the caps is <c>413 export_too_large</c> and nothing is streamed;</item>
/// <item>only then the headers, <c>README.txt</c> first (so the first bytes leave at once), the account-wide files, one file per item,
/// <c>data/records.json</c>, and <c>manifest.json</c> last with the size and SHA-256 of every other entry; a flush after every entry and never
/// more than 10 seconds of work between two flushes (the web proxy drops an upstream silent for 30 seconds).</item>
/// </list>
/// Any failure, the budget, the flush-gap watchdog or an erasure ends it by aborting the connection without the end record, whether or not a
/// byte was sent (so only the codes of section 6 or a cut connection can come back, never a 500). One content-free log line either way.
/// <para>Run 1 builds the JSON part only; the readable HTML pages and the other modules' exporters are run 2 (the item blocks are collected and
/// not yet rendered).</para>
/// </summary>
internal sealed class ExportService(
    IdentityDbContext db, IEnumerable<IAccountDataExporter> exporters, ExportOptions options, ExportAbortRegistry aborts, TimeProvider clock,
    ILogger<ExportService> log)
{
    /// <summary>The fixed order exporters run in (and so the order of members in shared files). Unknown modules come after, by name.</summary>
    private static readonly string[] ModuleOrder = ["identity", "courses", "lectures", "transcript", "ai", "syllabus", "docs"];

    private enum Stage { Opening, PreCheck, Listing, Streaming }

    public async Task<IResult> RunAsync(HttpContext http, Guid userId)
    {
        var ordered = exporters.OrderBy(e => Array.IndexOf(ModuleOrder, e.Module) is var i && i >= 0 ? i : int.MaxValue)
            .ThenBy(e => e.Module, StringComparer.Ordinal).ToList();
        var started = Stopwatch.GetTimestamp();
        // an erasure of this user cancels "erased" (after its commit); the budget, the client and the erasure all end the export
        using var erased = new CancellationTokenSource();
        using var registration = aborts.Register(userId, erased);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, erased.Token);
        budget.CancelAfter(options.Budget);
        // The flush-gap watchdog: armed while the server works, paused while it waits for the client to take bytes.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        var ct = idle.Token;
        var stage = Stage.Opening;
        var conn = db.Database.GetDbConnection();
        try
        {
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await ExecAsync(tx, "SET TRANSACTION READ ONLY", ct); // the first statement of the transaction, before any snapshot is taken

            stage = Stage.PreCheck;
            using (var pre = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                pre.CancelAfter(options.PreCheck);
                long textBytes = 0, largestLecture = 0;
                foreach (var e in ordered)
                {
                    var m = await e.MeasureAsync(tx, userId, pre.Token);
                    textBytes += m.StoredTextBytes;
                    largestLecture = Math.Max(largestLecture, m.LargestLectureTranscriptRows);
                }
                if (textBytes > options.MaxStoredTextBytes || largestLecture > options.MaxTranscriptRowsPerLecture)
                {
                    log.LogInformation("account.export.too_large: nothing was streamed ({Elapsed} ms)", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return AccountProblems.ExportTooLarge();
                }
            }

            stage = Stage.Listing;
            var items = new List<ExportItem>();
            foreach (var e in ordered) items.AddRange(await e.ListItemsAsync(tx, userId, ct));
            items = Order(items);

            // ---- the first byte: from here on the status cannot change
            stage = Stage.Streaming;
            var exportedAt = clock.GetUtcNow();
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "application/zip";
            http.Response.Headers[HeaderNames.ContentDisposition] = $"attachment; filename=\"{ExportLayout.FileName(exportedAt)}\"";
            http.Response.ContentLength = null;
            var archive = new ExportArchive(http.Response.Body, exportedAt,
                beforeDrain: () => idle.CancelAfter(Timeout.InfiniteTimeSpan), afterDrain: () => idle.CancelAfter(options.FlushGap));
            idle.CancelAfter(options.FlushGap);
            await archive.AddAsync(ExportLayout.Readme, ExportLayout.ReadmeText(exportedAt), ct);

            // account-wide members: every module loads its part (one reader at a time), then the files are written
            var account = new AccountWriter();
            foreach (var e in ordered)
            {
                account.For(e.Module);
                await e.WriteAccountAsync(tx, userId, account, ct);
            }
            var accountFile = account.File(ExportAccountFile.Account);
            if (accountFile.Count == 0) throw new InvalidOperationException("No exporter wrote the account file.");
            var accountJson = new JsonObject { ["exportedAt"] = JsonValue.Create(exportedAt) };
            foreach (var (name, value) in accountFile.ToList()) { accountFile.Remove(name); accountJson[name] = value; }
            await archive.AddAsync(ExportLayout.AccountJson, ExportLayout.Bytes(accountJson), ct);
            await AddIfWrittenAsync(archive, ExportLayout.CoursesJson, account.File(ExportAccountFile.Courses), ct);

            // one unit at a time: every module adds its member for the item, the file is written, the next item is loaded
            foreach (var item in items)
            {
                var writer = new ItemWriter(item, "");
                foreach (var e in ordered)
                {
                    writer.For(e.Module);
                    await e.WriteItemAsync(tx, userId, item, writer, ct);
                }
                var path = item.Kind switch
                {
                    ExportItemKind.Lecture => ExportLayout.LectureJson(item.Id),
                    ExportItemKind.Syllabus => ExportLayout.SyllabusJson(item.Id),
                    _ => null, // a course has a folder of pages (run 2), not a JSON file
                };
                if (path is not null) await AddIfWrittenAsync(archive, path, writer.Members, ct);
            }

            await AddIfWrittenAsync(archive, ExportLayout.RecordsJson, account.File(ExportAccountFile.Records), ct);

            var manifest = new JsonObject
            {
                ["format"] = ExportLayout.Format,
                ["generatedAt"] = JsonValue.Create(exportedAt),
                ["counts"] = new JsonObject
                {
                    ["courses"] = items.Count(i => i.Kind == ExportItemKind.Course),
                    ["lectures"] = items.Count(i => i.Kind == ExportItemKind.Lecture),
                    ["syllabi"] = items.Count(i => i.Kind == ExportItemKind.Syllabus),
                },
                ["files"] = new JsonArray(archive.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["bytes"] = f.Bytes, ["sha256"] = f.Sha256 }).ToArray()),
                ["complete"] = true,
            };
            await archive.CompleteAsync(ExportLayout.Bytes(manifest), ct);
            log.LogInformation("account.export.completed: {Files} files, {Bytes} bytes, {Courses} courses, {Lectures} lectures, {Syllabi} syllabi in {Elapsed} ms",
                archive.Files.Count + 1, archive.BytesSent, manifest["counts"]!["courses"]!.GetValue<int>(), manifest["counts"]!["lectures"]!.GetValue<int>(),
                manifest["counts"]!["syllabi"]!.GetValue<int>(), (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Results.Empty;
        }
        catch (Exception ex)
        {
            // Content-free: the stage, the cause class and the exception type only (never its message, which can carry row values).
            var cause = http.RequestAborted.IsCancellationRequested ? "client_gone"
                : erased.IsCancellationRequested ? "erasure"
                : budget.IsCancellationRequested ? "budget"
                : idle.IsCancellationRequested ? "flush_gap"
                : stage == Stage.PreCheck && ex is OperationCanceledException ? "precheck_time"
                : "failure";
            log.LogWarning("account.export.aborted: {Cause} during {Stage} after {Elapsed} ms ({ExceptionType}); no end record was written",
                cause, stage.ToString().ToLowerInvariant(), (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.GetType().Name);
            http.Abort();
            return Results.Empty;
        }
        finally
        {
            try { await conn.CloseAsync(); } catch (Exception) { /* the pool discards a broken connection */ }
        }
    }

    private static async Task AddIfWrittenAsync(ExportArchive archive, string path, JsonObject members, CancellationToken ct)
    {
        if (members.Count == 0) return; // no module owns a part of this file yet (run 1: lectures, syllabi, records)
        await archive.AddAsync(path, ExportLayout.Bytes(members), ct);
    }

    /// <summary>Courses in their own order; each course's lectures, then its syllabi, right after it; items whose parent is not listed last.</summary>
    private static List<ExportItem> Order(List<ExportItem> items)
    {
        static IEnumerable<ExportItem> Sorted(IEnumerable<ExportItem> xs) =>
            xs.OrderBy(i => i.SortKey, StringComparer.Ordinal).ThenBy(i => i.Id);
        var courses = Sorted(items.Where(i => i.Kind == ExportItemKind.Course)).ToList();
        var ids = courses.Select(c => c.Id).ToHashSet();
        var result = new List<ExportItem>(items.Count);
        foreach (var c in courses)
        {
            result.Add(c);
            result.AddRange(Sorted(items.Where(i => i.Kind == ExportItemKind.Lecture && i.ParentId == c.Id)));
            result.AddRange(Sorted(items.Where(i => i.Kind == ExportItemKind.Syllabus && i.ParentId == c.Id)));
        }
        result.AddRange(Sorted(items.Where(i => i.Kind != ExportItemKind.Course && (i.ParentId is not { } p || !ids.Contains(p)))));
        if (result.Select(i => (i.Kind, i.Id)).Distinct().Count() != result.Count) throw new InvalidOperationException("An item was listed twice.");
        return result;
    }

    private static async Task ExecAsync(DbTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
