using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Tether.Identity.Persistence;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Http;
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
/// Any failure, the budget, the flush-gap watchdog or an erasure ends it: before the first byte with the host's <c>500 internal_error</c>
/// (Lead ruling for run 2), after it by aborting the connection without the end record. One content-free log line either way.
/// <para>Entries: README.txt, data/account.json, data/courses.json, then per item its JSON file and its page, then data/records.json,
/// records.html, index.html (written once every course's blocks are known) and manifest.json. Pages are rendered from the closed block set
/// only (<see cref="ExportPages"/>).</para>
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

            // one unit at a time: every module adds its member and its blocks for the item, the item's files are written, the next is loaded
            var plan = ExportPlan.For(items);
            var courseBlocks = new Dictionary<Guid, List<(string Module, ExportBlock Block)>>();
            foreach (var item in items)
            {
                var writer = new ItemWriter(item, "");
                foreach (var e in ordered)
                {
                    writer.For(e.Module);
                    await e.WriteItemAsync(tx, userId, item, writer, ct);
                }
                if (item.Kind == ExportItemKind.Course) { courseBlocks[item.Id] = writer.Blocks; continue; } // shown on the index page
                var json = item.Kind == ExportItemKind.Lecture ? ExportLayout.LectureJson(item.Id) : ExportLayout.SyllabusJson(item.Id);
                await AddIfWrittenAsync(archive, json, writer.Members, ct);
                var page = plan.PagePath(item);
                var course = plan.CourseName(item.ParentId);
                var body = ExportPages.Blocks([new ExportBlock.KeyValue("Course", course),
                    .. ByModule(writer.Blocks, item.Kind == ExportItemKind.Lecture ? LecturePageOrder : ModuleOrder)]);
                var title = item.TitleForSlug is { Length: > 0 } t ? t : item.Kind == ExportItemKind.Lecture ? "Untitled lecture" : "Untitled syllabus";
                await archive.AddAsync(page, Utf8(ExportPages.Page(title, "../../" + ExportLayout.IndexHtml, body)), ct);
            }

            await AddIfWrittenAsync(archive, ExportLayout.RecordsJson, account.File(ExportAccountFile.Records), ct);
            await archive.AddAsync(ExportLayout.RecordsHtml, Utf8(ExportPages.Page("Your records", ExportLayout.IndexHtml,
                ExportPages.Blocks([new ExportBlock.Paragraph("When your lectures were recorded, which consent versions you agreed to, how much AI was used, and what you did with syllabi and Demo Docs. Every entry is also in data/records.json.")]) +
                ExportPages.Blocks(ByModule(account.RecordsBlocks, ModuleOrder)))), ct);
            await archive.AddAsync(ExportLayout.IndexHtml, Utf8(IndexPage(plan, items, courseBlocks, exportedAt)), ct);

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
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!http.Response.HasStarted)
            {
                // LD (run 2, ruling 1): before the first byte the status can still be chosen, so the answer is the host's 500 internal_error
                log.LogWarning("account.export.failed: {Cause} during {Stage} after {Elapsed} ms ({ExceptionType}); nothing was streamed",
                    cause, stage.ToString().ToLowerInvariant(), elapsed, ex.GetType().Name);
                http.Response.Clear(); // drops the zip headers if they were already set
                return new ApiProblemResult(StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong on our side.");
            }
            log.LogWarning("account.export.aborted: {Cause} during {Stage} after {Elapsed} ms ({ExceptionType}); no end record was written",
                cause, stage.ToString().ToLowerInvariant(), elapsed, ex.GetType().Name);
            http.Abort();
            return Results.Empty;
        }
        finally
        {
            try { await conn.CloseAsync(); } catch (Exception) { /* the pool discards a broken connection */ }
        }
    }

    /// <summary>Lecture pages read best as: the lecture, then what AI made, the Demo Docs, and the transcript last.</summary>
    private static readonly string[] LecturePageOrder = ["lectures", "ai", "docs", "transcript"];

    /// <summary>Blocks grouped by module in <paramref name=order/> (others after, by name), each module's own blocks in their call order.</summary>
    private static IEnumerable<ExportBlock> ByModule(List<(string Module, ExportBlock Block)> blocks, string[] order) =>
        blocks.Select((b, i) => (b.Module, b.Block, i))
            .OrderBy(b => Array.IndexOf(order, b.Module) is var k && k >= 0 ? k : int.MaxValue).ThenBy(b => b.Module, StringComparer.Ordinal).ThenBy(b => b.i)
            .Select(b => b.Block);

    private static byte[] Utf8(string html) => System.Text.Encoding.UTF8.GetBytes(html);

    private static string IndexPage(ExportPlan plan, List<ExportItem> items, Dictionary<Guid, List<(string Module, ExportBlock Block)>> courseBlocks, DateTimeOffset exportedAt)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ExportPages.Blocks([
            new ExportBlock.Paragraph($"A copy of what Tether keeps about you, made on {Tether.SharedKernel.Text.ExportText.Instant(exportedAt)}. README.txt says what is and is not included."),
        ]));
        sb.Append("<p>").Append(ExportPages.Link(ExportLayout.RecordsHtml, "Your records")).Append(": recording times, consent versions, AI use, syllabus and Demo Doc actions.</p>\n");
        var courses = items.Where(i => i.Kind == ExportItemKind.Course).ToList();
        if (courses.Count == 0) sb.Append(ExportPages.Blocks([new ExportBlock.Paragraph("You have no courses yet.")]));
        foreach (var c in courses)
        {
            sb.Append(ExportPages.Blocks([new ExportBlock.Heading(2, plan.CourseName(c.Id))]));
            if (courseBlocks.TryGetValue(c.Id, out var blocks)) sb.Append(ExportPages.Blocks(ByModule(blocks, ModuleOrder)));
            AppendLinks(sb, plan, items.Where(i => i.Kind == ExportItemKind.Lecture && i.ParentId == c.Id).ToList(), "Lectures", "No lectures.");
            AppendLinks(sb, plan, items.Where(i => i.Kind == ExportItemKind.Syllabus && i.ParentId == c.Id).ToList(), "Syllabi", null);
        }
        var orphans = items.Where(i => i.Kind != ExportItemKind.Course && (i.ParentId is not { } p || !courses.Any(c => c.Id == p))).ToList();
        if (orphans.Count > 0) AppendLinks(sb, plan, orphans, "Other items", null);
        return ExportPages.Page("Your Tether data", null, sb.ToString());
    }

    private static void AppendLinks(System.Text.StringBuilder sb, ExportPlan plan, List<ExportItem> list, string heading, string? none)
    {
        if (list.Count == 0) { if (none is not null) sb.Append(ExportPages.Blocks([new ExportBlock.Heading(3, heading), new ExportBlock.Paragraph(none)])); return; }
        sb.Append(ExportPages.Blocks([new ExportBlock.Heading(3, heading)])).Append("<ul>\n");
        foreach (var i in list)
        {
            var name = i.TitleForSlug is { Length: > 0 } t ? t : i.Kind == ExportItemKind.Lecture ? "Untitled lecture" : "Untitled syllabus";
            sb.Append("<li>").Append(ExportPages.Link(plan.PagePath(i), i.Date is { } d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " " + name : name)).Append("</li>\n");
        }
        sb.Append("</ul>\n");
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
