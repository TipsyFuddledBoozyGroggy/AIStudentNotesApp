using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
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
/// <item>the pre-check inside that snapshot, listing and measuring together within 10 seconds: more stored text, a longer lecture, more
/// records rows or more lectures and syllabi than the limits is <c>413 export_too_large</c> and nothing is streamed;</item>
/// <item>then at once the headers and <c>README.txt</c> (so the first byte follows the pre-check by milliseconds), the account-wide files, per
/// item its JSON file and its page, <c>data/records.json</c>, <c>records.html</c>, <c>index.html</c> and <c>manifest.json</c> last with the
/// size and SHA-256 of every other entry; a flush after every entry and inside large ones, and never more than 10 seconds of work between two
/// flushes (the web proxy drops an upstream silent for 30 seconds).</item>
/// </list>
/// Every file is written into its entry as it is produced, in passes (<see cref="IAccountDataExporter"/>): nothing is built as one string, and
/// long lists come in pages (contract section 4, "Memory"). Any failure, the budget, the flush-gap watchdog or an erasure ends it: before the
/// first byte with the host's <c>500 internal_error</c>, after it by aborting the connection without the end record. One exception: a module
/// that fails while drawing a PAGE (a stored value it did not expect) costs only its part of that page, which says so and points at the JSON;
/// the JSON files are always complete (AXR-07). One content-free log line per export, one per degraded page part.
/// </summary>
internal sealed class ExportService(
    IdentityDbContext db, IEnumerable<IAccountDataExporter> exporters, ExportOptions options, ExportAbortRegistry aborts, TimeProvider clock,
    ILogger<ExportService> log)
{
    /// <summary>The fixed order exporters run in (and so the order of members in shared files). Unknown modules come after, by name.</summary>
    private static readonly string[] ModuleOrder = ["identity", "courses", "lectures", "transcript", "ai", "syllabus", "docs"];

    /// <summary>Lecture pages read best as: the lecture, then what AI made, the Demo Docs, and the transcript last.</summary>
    private static readonly string[] LecturePageOrder = ["lectures", "ai", "docs", "transcript"];

    private enum Stage { Opening, Listing, PreCheck, Streaming }

    private ILogger Log => log;

    public async Task<IResult> RunAsync(HttpContext http, Guid userId)
    {
        var ordered = Order(exporters, ModuleOrder);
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
        var preTimedOut = false;
        var conn = db.Database.GetDbConnection();
        try
        {
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await ExecAsync(tx, "SET TRANSACTION READ ONLY", ct); // the first statement of the transaction, before any snapshot is taken

            // ---- the pre-check (AXR-04): listing and measuring share one 10-second window, and the first byte follows it at once
            List<ExportItem> items;
            using (var pre = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                pre.CancelAfter(options.PreCheck);
                using var flag = pre.Token.Register(() => preTimedOut = !ct.IsCancellationRequested);
                stage = Stage.Listing;
                items = [];
                foreach (var e in ordered) items.AddRange(await e.ListItemsAsync(tx, userId, pre.Token));
                items = Order(items);
                stage = Stage.PreCheck;
                long textBytes = 0, largestLecture = 0, recordRows = 0;
                foreach (var e in ordered)
                {
                    var m = await e.MeasureAsync(tx, userId, items, pre.Token);
                    textBytes += m.StoredTextBytes;
                    largestLecture = Math.Max(largestLecture, m.LargestLectureTranscriptRows);
                    recordRows += m.RecordRows;
                }
                var units = items.Count(i => i.Kind != ExportItemKind.Course);
                if (textBytes > options.MaxStoredTextBytes || largestLecture > options.MaxTranscriptRowsPerLecture
                    || recordRows > options.MaxRecordRows || units > options.MaxUnits)
                {
                    log.LogInformation("account.export.too_large: nothing was streamed ({Elapsed} ms)", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return AccountProblems.ExportTooLarge();
                }
            }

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
            var run = new Run(this, tx, userId, archive, ordered, ct);

            await run.JsonAsync(ExportLayout.AccountJson, ExportFile.Account, null, json => { json.WritePropertyName("exportedAt"); json.WriteStringValue(exportedAt); });
            var accountBlocks = await run.CollectAsync(ExportFile.Account, null);
            await run.JsonAsync(ExportLayout.CoursesJson, ExportFile.Courses, null, null);

            // one unit at a time: the item's JSON file (every module, in module order), then its page (in page order)
            var plan = ExportPlan.For(items);
            var courseBlocks = new Dictionary<Guid, List<ExportBlock>>();
            foreach (var item in items)
            {
                if (item.Kind == ExportItemKind.Course) { courseBlocks[item.Id] = await run.CollectAsync(ExportFile.Item, item); continue; } // on the index
                var json = item.Kind == ExportItemKind.Lecture ? ExportLayout.LectureJson(item.Id) : ExportLayout.SyllabusJson(item.Id);
                await run.JsonAsync(json, ExportFile.Item, item, null);
                var title = item.TitleForSlug is { Length: > 0 } t ? t : item.Kind == ExportItemKind.Lecture ? "Untitled lecture" : "Untitled syllabus";
                await run.PageAsync(plan.PagePath(item), title, "../../" + ExportLayout.IndexHtml, ExportFile.Item, item, json,
                    item.Kind == ExportItemKind.Lecture ? Order(ordered, LecturePageOrder) : ordered,
                    page => page.Add(new ExportBlock.KeyValue("Course", plan.CourseName(item.ParentId))), null);
            }

            await run.JsonAsync(ExportLayout.RecordsJson, ExportFile.Records, null, null);
            await run.PageAsync(ExportLayout.RecordsHtml, "Your records", ExportLayout.IndexHtml, ExportFile.Records, null, ExportLayout.RecordsJson, ordered,
                page => page.Add(new ExportBlock.Paragraph("When your lectures were recorded, which consent versions you agreed to, how much AI was used, and what you did with syllabi and Demo Docs. Every entry is also in data/records.json.")),
                null);
            await WriteIndexAsync(archive, plan, items, accountBlocks, courseBlocks, exportedAt, ct);

            var counts = (Courses: items.Count(i => i.Kind == ExportItemKind.Course), Lectures: items.Count(i => i.Kind == ExportItemKind.Lecture),
                Syllabi: items.Count(i => i.Kind == ExportItemKind.Syllabus));
            var manifest = new JsonObject
            {
                ["format"] = ExportLayout.Format,
                ["generatedAt"] = JsonValue.Create(exportedAt),
                ["counts"] = new JsonObject { ["courses"] = counts.Courses, ["lectures"] = counts.Lectures, ["syllabi"] = counts.Syllabi },
                ["files"] = new JsonArray(archive.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["bytes"] = f.Bytes, ["sha256"] = f.Sha256 }).ToArray()),
                ["complete"] = true,
            };
            await archive.CompleteAsync(ExportLayout.Bytes(manifest), ct);
            log.LogInformation("account.export.completed: {Files} files, {Bytes} bytes, {Courses} courses, {Lectures} lectures, {Syllabi} syllabi, " +
                "peak buffer {PeakBuffer} bytes, {Degraded} page part(s) not drawn, in {Elapsed} ms",
                archive.Files.Count + 1, archive.BytesSent, counts.Courses, counts.Lectures, counts.Syllabi, archive.PeakBuffered, run.Degraded,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Results.Empty;
        }
        catch (Exception ex)
        {
            // Content-free: the stage, the cause class and the exception type only (never its message, which can carry row values).
            var cause = http.RequestAborted.IsCancellationRequested ? "client_gone"
                : erased.IsCancellationRequested ? "erasure"
                : budget.IsCancellationRequested ? "budget"
                : idle.IsCancellationRequested ? "flush_gap"
                : preTimedOut && ex is OperationCanceledException ? "precheck_time"
                : "failure";
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!http.Response.HasStarted)
            {
                // Lead ruling (run 2): before the first byte the status can still be chosen, so the answer is the host's 500 internal_error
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

    /// <summary>The passes of one export: JSON files and pages written straight into their entries, small blocks collected for the index.</summary>
    private sealed class Run(ExportService owner, DbTransaction tx, Guid userId, ExportArchive archive, List<IAccountDataExporter> ordered, CancellationToken ct)
    {
        public int Degraded { get; private set; }

        private Task Call(IAccountDataExporter e, ExportItem? item, IExportWriter w) =>
            item is null ? e.WriteAccountAsync(tx, userId, w, ct) : e.WriteItemAsync(tx, userId, item, w, ct);

        public async Task JsonAsync(string path, ExportFile file, ExportItem? item, Action<Utf8JsonWriter>? head)
        {
            var entry = archive.Open(path);
            using (var json = new Utf8JsonWriter(entry, ExportLayout.Writer))
            {
                json.WriteStartObject();
                head?.Invoke(json);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in ordered)
                {
                    await Call(e, item, new PassWriter(file, ExportPart.Json, e.Module, json, null, null, names, archive));
                    json.Flush();
                    await archive.YieldAsync(ct);
                }
                json.WriteEndObject();
                json.Flush();
            }
            entry.Write("\n"u8);
            await archive.CloseAsync(ct);
        }

        public async Task<List<ExportBlock>> CollectAsync(ExportFile file, ExportItem? item)
        {
            var blocks = new List<ExportBlock>();
            foreach (var e in ordered) await Call(e, item, new PassWriter(file, ExportPart.Page, e.Module, null, null, blocks, null, archive));
            return blocks;
        }

        public async Task PageAsync(string path, string title, string? home, ExportFile file, ExportItem? item, string jsonPath,
            List<IAccountDataExporter> order, Action<PageWriter>? head, Action<PageWriter>? tail)
        {
            var entry = archive.Open(path);
            using (var page = new PageWriter(entry, title, home))
            {
                head?.Invoke(page);
                foreach (var e in order)
                {
                    try { await Call(e, item, new PassWriter(file, ExportPart.Page, e.Module, null, page, null, null, archive)); }
                    catch (Exception ex) when (Degradable(ex))
                    {
                        // AXR-07: a value this page cannot draw costs this part of the page only; the JSON file has it as stored
                        Degraded++;
                        owner.Log.LogWarning("account.export.page_degraded: the {Module} part of a {Kind} page was not drawn ({ExceptionType})",
                            e.Module, item?.Kind.ToString().ToLowerInvariant() ?? file.ToString().ToLowerInvariant(), ex.GetType().Name);
                        page.Settle();
                        page.Add(new ExportBlock.Paragraph($"Part of this page could not be shown. Everything is in the file {jsonPath} of this download."));
                    }
                    page.Flush();
                    await archive.YieldAsync(ct);
                }
                tail?.Invoke(page);
                page.End();
            }
            await archive.CloseAsync(ct);
        }

        private bool Degradable(Exception ex) =>
            !ct.IsCancellationRequested && ex is not OperationCanceledException && ex is not DbException && ex is not ExportContractException
            && ex is not OutOfMemoryException && ex is not TimeoutException;
    }

    /// <summary>A module used the writer in a way its pass does not allow: a bug, never degraded, always fails the export.</summary>
    private sealed class ExportContractException(string message) : InvalidOperationException(message);

    private sealed class PassWriter(ExportFile file, ExportPart part, string module, Utf8JsonWriter? json, PageWriter? page, List<ExportBlock>? collect,
        HashSet<string>? names, ExportArchive archive) : IExportWriter
    {
        public ExportFile File => file;
        public ExportPart Part => part;

        public void Member(string name, JsonNode? value)
        {
            var w = BeginMember(name);
            if (value is null) w.WriteNullValue(); else value.WriteTo(w);
        }

        public Utf8JsonWriter BeginMember(string name)
        {
            if (json is null || names is null)
                throw new ExportContractException($"{module}: a JSON member in a page pass of {file}; a {(file == ExportFile.Item ? "course" : "page")} has no JSON file there.");
            if (!names.Add(name)) throw new ExportContractException($"{module}: member '{name}' was added twice to {file}.");
            json.WritePropertyName(name);
            return json;
        }

        public void Block(ExportBlock block)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (collect is not null) collect.Add(block);
            else if (page is not null) page.Add(block);
            else throw new ExportContractException($"{module}: a page block in a JSON pass of {file}.");
        }

        public async ValueTask YieldAsync(CancellationToken ct)
        {
            json?.Flush();
            page?.Flush();
            await archive.YieldAsync(ct);
        }
    }

    private static async Task WriteIndexAsync(ExportArchive archive, ExportPlan plan, List<ExportItem> items, List<ExportBlock> accountBlocks,
        Dictionary<Guid, List<ExportBlock>> courseBlocks, DateTimeOffset exportedAt, CancellationToken ct)
    {
        var entry = archive.Open(ExportLayout.IndexHtml);
        using (var page = new PageWriter(entry, "Your Tether data", null))
        {
            page.Add(new ExportBlock.Paragraph($"A copy of what Tether keeps about you, made on {Tether.SharedKernel.Text.ExportText.Instant(exportedAt)}. Times are in UTC. README.txt says what is and is not included."));
            page.Add(new ExportBlock.Heading(2, "Your account"));
            foreach (var b in accountBlocks) page.Add(b);
            page.Trusted("<p>" + ExportPages.Link(ExportLayout.RecordsHtml, "Your records") + ": recording times, consent versions, AI use, syllabus and Demo Doc actions.</p>\n");
            var courses = items.Where(i => i.Kind == ExportItemKind.Course).ToList();
            if (courses.Count == 0) page.Add(new ExportBlock.Paragraph("You have no courses yet."));
            foreach (var c in courses)
            {
                page.Add(new ExportBlock.Heading(2, plan.CourseName(c.Id)));
                if (courseBlocks.TryGetValue(c.Id, out var blocks)) foreach (var b in blocks) page.Add(b);
                Links(page, plan, items.Where(i => i.Kind == ExportItemKind.Lecture && i.ParentId == c.Id).ToList(), "Lectures", "No lectures.");
                Links(page, plan, items.Where(i => i.Kind == ExportItemKind.Syllabus && i.ParentId == c.Id).ToList(), "Syllabi", null);
                page.Flush();
                await archive.YieldAsync(ct);
            }
            var orphans = items.Where(i => i.Kind != ExportItemKind.Course && (i.ParentId is not { } p || !courses.Any(c => c.Id == p))).ToList();
            if (orphans.Count > 0) Links(page, plan, orphans, "Other items", null);
            page.End();
        }
        await archive.CloseAsync(ct);
    }

    private static void Links(PageWriter page, ExportPlan plan, List<ExportItem> list, string heading, string? none)
    {
        if (list.Count == 0) { if (none is not null) { page.Add(new ExportBlock.Heading(3, heading)); page.Add(new ExportBlock.Paragraph(none)); } return; }
        page.Add(new ExportBlock.Heading(3, heading));
        var sb = new System.Text.StringBuilder("<ul>\n");
        foreach (var i in list)
        {
            var name = i.TitleForSlug is { Length: > 0 } t ? t : i.Kind == ExportItemKind.Lecture ? "Untitled lecture" : "Untitled syllabus";
            sb.Append("<li>").Append(ExportPages.Link(plan.PagePath(i),
                i.Date is { } d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " " + name : name)).Append("</li>\n");
        }
        page.Trusted(sb.Append("</ul>\n").ToString());
    }

    private static List<IAccountDataExporter> Order(IEnumerable<IAccountDataExporter> list, string[] order) =>
        list.OrderBy(e => Array.IndexOf(order, e.Module) is var i && i >= 0 ? i : int.MaxValue).ThenBy(e => e.Module, StringComparer.Ordinal).ToList();

    /// <summary>Courses in their own order; each course's lectures, then its syllabi, right after it; items whose parent is not listed last.</summary>
    private static List<ExportItem> Order(List<ExportItem> items)
    {
        static IEnumerable<ExportItem> Sorted(IEnumerable<ExportItem> xs) =>
            xs.OrderBy(i => i.SortKey, StringComparer.Ordinal).ThenBy(i => i.Id);
        var courses = Sorted(items.Where(i => i.Kind == ExportItemKind.Course)).ToList();
        var ids = courses.Select(c => c.Id).ToHashSet();
        var byParent = items.Where(i => i.Kind != ExportItemKind.Course && i.ParentId is { } p && ids.Contains(p)).ToLookup(i => (i.ParentId!.Value, i.Kind));
        var result = new List<ExportItem>(items.Count);
        foreach (var c in courses)
        {
            result.Add(c);
            result.AddRange(Sorted(byParent[(c.Id, ExportItemKind.Lecture)]));
            result.AddRange(Sorted(byParent[(c.Id, ExportItemKind.Syllabus)]));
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
