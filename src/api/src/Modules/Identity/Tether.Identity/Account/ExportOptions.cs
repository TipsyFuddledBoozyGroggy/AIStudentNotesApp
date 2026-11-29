using Microsoft.Extensions.Configuration;

namespace Tether.Identity.Account;

/// <summary>
/// The export's limits (account.v1 sections 4 and 5). The two in-process rate limits are configurable under <c>RateLimiting:</c> like every other
/// bucket (positive; a raised value is warned about at start-up outside Development, N-05). The size caps, the row limits and the three clocks
/// live under <c>Account:Export:</c> and can only be LOWERED from their values here (tests do that to reach each path quickly); a larger value
/// refuses to start, because the hosted memory limit, the web proxy's 30-second silence limit and the browser holding the whole ZIP in memory
/// are what these numbers protect.
/// </summary>
internal sealed record ExportOptions(
    long MaxStoredTextBytes, long MaxTranscriptRowsPerLecture, TimeSpan Budget, TimeSpan PreCheck, TimeSpan FlushGap, int InFlightTotal, int PerHour,
    long MaxRecordRows, long MaxUnits)
{
    /// <summary>Contract section 4: "more than 100 MiB (104,857,600 bytes) of stored text in total".</summary>
    public const long ContractMaxStoredTextBytes = 100L * 1024 * 1024;
    /// <summary>Contract section 4: "a lecture with more than 20,000 transcript rows".</summary>
    public const long ContractMaxTranscriptRowsPerLecture = 20_000;
    /// <summary>
    /// Contract section 4 "Memory" (AXR-01 (a)): the rows of data/records.json (lecture audit, consent records and events, AI usage, docs
    /// audit, syllabus audit) are capped by no other limit, so the pre-check counts them. Set by the build; the caps test runs an export at
    /// every limit at once inside the hosted memory limit (AccountExportCapsTests).
    /// </summary>
    public const long BuildMaxRecordRows = 50_000;
    /// <summary>AXR-01 (c): lectures plus syllabi in one export. More would run past the 120-second budget on the hosted CPU, so it is refused first.</summary>
    public const long BuildMaxUnits = 2_000;
    public const int ContractBudgetSeconds = 120;
    public const int ContractPreCheckSeconds = 10;
    public const int ContractFlushGapSeconds = 10;
    /// <summary>Contract section 5: one export in flight per user. Fixed, not configurable.</summary>
    public const int InFlightPerUser = 1;

    public static ExportOptions From(IConfiguration c)
    {
        long AtMost(string key, long contract)
        {
            var v = c.GetValue(key, contract);
            return v > 0 && v <= contract ? v : throw new InvalidOperationException($"{key} must be between 1 and {contract} (was {v}).");
        }
        int Positive(string key, int fallback)
        {
            var v = c.GetValue(key, fallback);
            return v > 0 ? v : throw new InvalidOperationException($"{key} must be a positive number (was {v}).");
        }
        return new ExportOptions(
            AtMost("Account:Export:MaxStoredTextBytes", ContractMaxStoredTextBytes),
            AtMost("Account:Export:MaxTranscriptRowsPerLecture", ContractMaxTranscriptRowsPerLecture),
            TimeSpan.FromMilliseconds(AtMost("Account:Export:BudgetMilliseconds", ContractBudgetSeconds * 1000L)),
            TimeSpan.FromMilliseconds(AtMost("Account:Export:PreCheckMilliseconds", ContractPreCheckSeconds * 1000L)),
            TimeSpan.FromMilliseconds(AtMost("Account:Export:FlushGapMilliseconds", ContractFlushGapSeconds * 1000L)),
            Positive(AccountArea.RateLimitDefaults[2].Key, AccountArea.RateLimitDefaults[2].Default),
            Positive(AccountArea.RateLimitDefaults[3].Key, AccountArea.RateLimitDefaults[3].Default),
            AtMost("Account:Export:MaxRecordRows", BuildMaxRecordRows),
            AtMost("Account:Export:MaxUnits", BuildMaxUnits));
    }
}
