using Microsoft.Extensions.Configuration;

namespace Tether.Identity.Account;

/// <summary>
/// The export's limits (account.v1 sections 4 and 5). The two in-process rate limits are configurable under <c>RateLimiting:</c> like every other
/// bucket (positive; a raised value is warned about at start-up outside Development, N-05). The size caps and the three clocks live under
/// <c>Account:Export:</c> and can only be LOWERED from the contract values (tests do that to reach each path quickly); a larger value refuses to
/// start, because the web proxy's 30-second silence limit and the browser holding the whole ZIP in memory are what these numbers protect.
/// </summary>
internal sealed record ExportOptions(
    long MaxStoredTextBytes, long MaxTranscriptRowsPerLecture, TimeSpan Budget, TimeSpan PreCheck, TimeSpan FlushGap, int InFlightTotal, int PerHour)
{
    /// <summary>Contract section 4: "more than 100 MB of stored text in total" (MB as 1024 x 1024 bytes).</summary>
    public const long ContractMaxStoredTextBytes = 100L * 1024 * 1024;
    /// <summary>Contract section 4: "a lecture with more than 20,000 transcript rows".</summary>
    public const long ContractMaxTranscriptRowsPerLecture = 20_000;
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
            Positive(AccountArea.RateLimitDefaults[3].Key, AccountArea.RateLimitDefaults[3].Default));
    }
}
