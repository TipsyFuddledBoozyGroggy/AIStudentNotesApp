using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Npgsql;
using Tether.Identity.Account;
using Tether.IntegrationTests.Infrastructure;
using Xunit.Abstractions;

namespace Tether.IntegrationTests;

/// <summary>Runs only when <c>TETHER_EXPORT_CAPS=1</c>: a measurement meant for a container limited like the hosted API (see the class below).</summary>
public sealed class CapsFactAttribute : FactAttribute
{
    public CapsFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TETHER_EXPORT_CAPS") != "1")
            Skip = "Measurement at the caps: run in a container limited to the hosted size with TETHER_EXPORT_CAPS=1 (docs in AccountExportCapsTests).";
    }
}

/// <summary>The real host with default logging (no capture of every Trace line, which would cost the test process memory) and the export bucket lifted.</summary>
public sealed class AccountExportCapsFactory : ApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> Settings => [new("RateLimiting:AccountExportPermitPerMinute", "100000")];
}

/// <summary>
/// AXR-01 (contract section 4, "Memory"): ONE export at every limit at once, through the real host, meant to run inside a container limited
/// like the hosted API (512 MiB, 0.25 CPU: <c>infra/main.bicep</c>). Reproduce, after a normal build, from the repository root (Git Bash):
/// <code>
/// MSYS_NO_PATHCONV=1 docker run --rm --memory=512m --memory-swap=512m --cpus=0.25 --network aistudentnotesapp_default -e TETHER_EXPORT_CAPS=1 \
///   -e "ConnectionStrings__Default=Host=cc-postgres-dev;Port=5432;Database=college_companion_dev;Username=cc_dev;Password=cc_dev_only_password" \
///   -v "$(pwd -W):/repo" -w /repo/src/api mcr.microsoft.com/dotnet/sdk:10.0 sh -c \
///   'dotnet vstest tests/Tether.IntegrationTests/bin/Debug/net10.0/Tether.IntegrationTests.dll --TestCaseFilter:"FullyQualifiedName~AccountExportCapsTests" --logger:"console;verbosity=detailed"; cat /sys/fs/cgroup/memory.peak /sys/fs/cgroup/memory.events'
/// </code>
/// (<c>dotnet vstest</c> on the built assembly: <c>dotnet test --no-build</c> printed nothing in this container.) Measured 2026-11-29 on the
/// dev machine's Docker: export 54.8 s, process peak working set 279 MiB, peak GC heap 68 MiB, container memory.peak 418 MiB (the runner and
/// the page cache of the 172 MiB temporary file included), no OOM event.
/// The seed is made by SQL on the database server (no client memory): 100,000,000 bytes of transcript text (one lecture of 20,000 rows of
/// 4,000 characters, a second of 5,000), 2,000 lectures in all, and 50,000 records rows. The archive is streamed to a temporary file and
/// verified entry by entry with an incremental hash, so the test itself never holds it. The container's own peak (cgroup <c>memory.peak</c>:
/// the test runner, the in-process API and the test together, so an upper bound for the API) and the process peaks are printed.
/// </summary>
[Collection(RacePool.Name)]
public class AccountExportCapsTests(AccountExportCapsFactory f, ITestOutputHelper output) : AccountExportTestBase(f), IClassFixture<AccountExportCapsFactory>
{
    [CapsFact]
    public async Task One_export_at_every_limit_at_once_completes_inside_the_hosted_memory_limit()
    {
        var a = await NewActorAsync();
        var course = await NamedCourseAsync(a.Client, "Caps");
        var big = await SeedLecturesAsync(a.UserId, course, 2, 0);
        await SeedLecturesAsync(a.UserId, course, (int)ExportOptions.BuildMaxUnits - 2, 0); // 2,000 lectures: the unit limit
        await using (var conn = new NpgsqlConnection(F.ConnectionString))
        {
            await conn.OpenAsync();
            async Task Run(string sql, params (string, object)[] ps)
            {
                await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 900 };
                cmd.Parameters.AddWithValue("u", a.UserId);
                foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
                await cmd.ExecuteNonQueryAsync();
            }
            // 4,000 characters per row, English-like enough not to compress to nothing: md5 words
            const string Text = "(SELECT left(string_agg(md5(@s::text || ':' || k || ':' || i), ' '), 4000) FROM generate_series(1, 122) i)";
            await Run($"INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, segment_no, start_ms, end_ms, text, confidence, provider, occurred_at) " +
                      $"SELECT @l, k, @u, 'Final', k, (k - 1) * 500, (k - 1) * 500 + 400, {Text.Replace("@s", "'a'")}, 0.9, 'replay-demo', now() FROM generate_series(1, 20000) k",
                ("l", big[0]));
            await Run($"INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, segment_no, start_ms, end_ms, text, confidence, provider, occurred_at) " +
                      $"SELECT @l, k, @u, 'Final', k, (k - 1) * 500, (k - 1) * 500 + 400, {Text.Replace("@s", "'b'")}, 0.9, 'replay-demo', now() FROM generate_series(1, 5000) k",
                ("l", big[1]));
            // records rows: 2,000 consent records came with the lectures; 28,000 audit rows and 20,000 usage rows make 50,000
            await Run("INSERT INTO lectures.audit_events (id, user_id, session_id, action, occurred_at) SELECT gen_random_uuid(), @u, @l, 'session.start', now() - make_interval(secs => k) FROM generate_series(1, 28000) k",
                ("l", big[0]));
            await Run("INSERT INTO ai.ai_usage (id, user_id, session_id, workflow, prompt_version, model, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at, scope_kind, pool, scope_id) " +
                      "SELECT gen_random_uuid(), @u, @l, 'QuickRecap', 'catchup.v1', 'mock-fast', 1200, 0, 300, 0, 12, 'ok', now() - make_interval(secs => k), 'lecture', 'lecture', @l FROM generate_series(1, 20000) k",
                ("l", big[0]));
        }
        var text = await F.ScalarAsync($"select coalesce(sum(octet_length(text)), 0) from transcript.transcript_events where user_id = '{a.UserId}'");
        var rows = await F.ScalarAsync($"select (select count(*) from lectures.audit_events where user_id = '{a.UserId}') + (select count(*) from lectures.consent_records where user_id = '{a.UserId}') " +
                                       $"+ (select count(*) from ai.ai_usage where user_id = '{a.UserId}')");
        output.WriteLine($"[caps] seeded: {text:N0} bytes of transcript text, {rows:N0} records rows, {ExportOptions.BuildMaxUnits} lectures");
        Assert.InRange(text, 99_000_000, ExportOptions.ContractMaxStoredTextBytes - 1_000_000); // under the cap, with room for titles and names
        Assert.Equal(ExportOptions.BuildMaxRecordRows, rows);

        // sample the process while the export runs
        GC.Collect();
        var process = Process.GetCurrentProcess();
        long peakWorkingSet = 0, peakHeap = 0;
        using var sampling = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!sampling.IsCancellationRequested)
            {
                process.Refresh();
                peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
                peakHeap = Math.Max(peakHeap, GC.GetGCMemoryInfo().HeapSizeBytes);
                try { await Task.Delay(50, sampling.Token); } catch (OperationCanceledException) { }
            }
        });
        var file = Path.Combine(Path.GetTempPath(), "tether-caps-" + Guid.NewGuid().ToString("N") + ".zip");
        var sw = Stopwatch.StartNew();
        try
        {
            using (var res = await a.Client.SendAsync(Export(), HttpCompletionOption.ResponseHeadersRead))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                await using var body = await res.Content.ReadAsStreamAsync();
                await using var fs = File.Create(file);
                await body.CopyToAsync(fs);
            }
            sw.Stop();
            sampling.Cancel();
            await sampler;

            // verify without holding the archive: the end record, then every entry's size and SHA-256 against the manifest, streamed
            var size = new FileInfo(file).Length;
            await using (var fs = File.OpenRead(file))
            {
                fs.Seek(-22, SeekOrigin.End);
                var tail = new byte[22];
                fs.ReadExactly(tail);
                Assert.Equal(EndRecord, tail[..4]);
            }
            long uncompressed = 0;
            using (var zip = ZipFile.OpenRead(file))
            {
                var manifestEntry = zip.Entries[^1];
                Assert.Equal("manifest.json", manifestEntry.FullName);
                JsonObject manifest;
                using (var ms = manifestEntry.Open()) manifest = JsonNode.Parse(ms)!.AsObject();
                var files = manifest["files"]!.AsArray();
                Assert.Equal(zip.Entries.Count - 1, files.Count);
                for (var i = 0; i < files.Count; i++)
                {
                    using var s = zip.Entries[i].Open();
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buf = new byte[81920];
                    long n = 0;
                    int read;
                    while ((read = s.Read(buf)) > 0) { sha.AppendData(buf, 0, read); n += read; }
                    Assert.Equal(files[i]!["path"]!.GetValue<string>(), zip.Entries[i].FullName);
                    Assert.Equal(files[i]!["bytes"]!.GetValue<long>(), n);
                    Assert.Equal(files[i]!["sha256"]!.GetValue<string>(), Convert.ToHexStringLower(sha.GetHashAndReset()));
                    uncompressed += n;
                }
                Assert.Equal(2000, manifest["counts"]!["lectures"]!.GetValue<int>());
            }
            string? cgroupPeak = null;
            foreach (var p in new[] { "/sys/fs/cgroup/memory.peak", "/sys/fs/cgroup/memory/memory.max_usage_in_bytes" })
                if (File.Exists(p)) { cgroupPeak = File.ReadAllText(p).Trim(); break; }
            string? limit = null;
            foreach (var p in new[] { "/sys/fs/cgroup/memory.max", "/sys/fs/cgroup/memory/memory.limit_in_bytes" })
                if (File.Exists(p)) { limit = File.ReadAllText(p).Trim(); break; }
            var line = $"[caps] export {sw.Elapsed.TotalSeconds:F1} s; ZIP {size / 1048576.0:F1} MiB, uncompressed {uncompressed / 1048576.0:F1} MiB; " +
                       $"process peak working set {peakWorkingSet / 1048576.0:F0} MiB, peak GC heap {peakHeap / 1048576.0:F0} MiB; " +
                       $"container memory.peak {(cgroupPeak is { } c && long.TryParse(c, out var cp) ? $"{cp / 1048576.0:F0} MiB" : "n/a")} of limit {limit ?? "n/a"}; CPUs {Environment.ProcessorCount}";
            output.WriteLine(line);
            Console.WriteLine(line);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(ExportOptions.ContractBudgetSeconds), $"export took {sw.Elapsed}");
        }
        finally
        {
            sampling.Cancel();
            File.Delete(file);
        }
    }
}
