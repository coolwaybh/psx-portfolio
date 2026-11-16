using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Psx.Api.Data;
using Psx.Api.Entities;

namespace Psx.Api.Services;

record PsxEodResponse(int Status, string? Message, List<List<decimal>>? Data);

// Fetches and caches PSX end-of-day closing prices. dps.psx.com.pk's
// /timeseries/eod/{symbol} endpoint is public/unauthenticated but undocumented and not
// an official API - calls are made server-side (not from the browser) both because the
// page's CSP would otherwise block them, and so the resulting EodPrice cache benefits
// every user, not just whoever happened to trigger the first fetch for a symbol.
//
// Since late September 2026 that endpoint answers 404 to every plain request: PSX's
// page script now attaches a per-page-load token to its data calls, and the endpoint
// rejects calls without one. We don't replicate that token (it's PSX's access control),
// so the cache silently froze at 2026-09-23 and symbols first traded after that date
// never got any history at all. The fallback below fills the gap from
// stockanalysis.com's server-rendered PSX history table (about the last 50 trading
// days per symbol) - enough for the technical signal's 50-day average and 90-day
// momentum, and it keeps older symbols' cached series current. PSX is still tried
// first so this reverts to the primary source by itself if that ever works again.
public class PsxHistoricalPriceService(HttpClient http, PsxDbContext db)
{
    // One fallback fetch per symbol per hour at most: GetPriceAsOf re-fetches whenever
    // the cache is older than the asked-for date, which on a weekend/holiday is every
    // call, and a third-party page shouldn't be hit on each of them.
    static readonly ConcurrentDictionary<string, DateTime> FallbackAttemptedUtc = new();
    static readonly TimeSpan FallbackCooldown = TimeSpan.FromHours(1);

    // One <tr> of the stockanalysis.com history table: first cell is the date
    // ("Nov 16, 2026"), then Open, High, Low, Close, Adj. Close, Change, Volume. The page
    // is Svelte-rendered and litters rows with HTML comments, so cells are matched
    // individually rather than by a fixed layout.
    static readonly Regex HistoryRowRegex = new(
        @"<tr[^>]*>(.*?)</tr>", RegexOptions.Compiled | RegexOptions.Singleline);
    static readonly Regex HistoryCellRegex = new(
        @"<td[^>]*>(.*?)</td>", RegexOptions.Compiled | RegexOptions.Singleline);
    static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    // Returns the closing price for `symbol` on the nearest trading day on or before
    // `targetDate`, along with that actual date (which may differ from targetDate on a
    // weekend/holiday/thinly-traded day). Returns (null, null) if nothing is cached and
    // PSX has no data (or is unreachable) for this symbol.
    public async Task<(decimal? Close, DateOnly? ActualDate)> GetPriceAsOf(string symbol, DateOnly targetDate)
    {
        // A cached row satisfying `Date <= targetDate` is NOT enough on its own to trust
        // the cache - that condition stays true forever once any row exists at all, even
        // if PSX has since posted months of newer closes we never fetched (this was a
        // real bug: every symbol's cache silently froze at whatever date this feature was
        // first used, since a stale row always "matched"). Only skip the live fetch when
        // we've already cached history reaching at least up to targetDate - i.e. there's
        // provably nothing newer-but-still-<=-targetDate left to find.
        var latestCachedDate = await db.EodPrices
            .Where(p => p.Symbol == symbol)
            .Select(p => (DateOnly?)p.Date)
            .OrderByDescending(d => d)
            .FirstOrDefaultAsync();

        if (latestCachedDate is not null && latestCachedDate >= targetDate)
        {
            var cached = await FindCached(symbol, targetDate);
            if (cached is not null) return (cached.Close, cached.Date);
        }

        try
        {
            var resp = await http.GetFromJsonAsync<PsxEodResponse>($"timeseries/eod/{symbol}");
            if (resp is null || resp.Status != 1 || resp.Data is null || resp.Data.Count == 0)
                throw new InvalidOperationException("empty/unrecognized response");

            var rows = resp.Data
                .Where(row => row.Count >= 2)
                .Select(row => (Date: UnixSecondsToTradingDate((long)row[0]), Close: row[1]))
                .ToList();

            await UpsertRows(symbol, rows);

            var match = rows.Where(r => r.Date <= targetDate).OrderByDescending(r => r.Date).FirstOrDefault();
            return match.Date == default ? (null, null) : (match.Close, match.Date);
        }
        catch (Exception)
        {
            // PSX unreachable, timed out, 404 (see the class comment) or unparseable -
            // try the fallback source, then whatever's cached (even if stale) rather
            // than nothing at all.
            var rows = await TryFetchFallbackHistory(symbol);
            if (rows is { Count: > 0 })
            {
                await UpsertRows(symbol, rows);
                var match = rows.Where(r => r.Date <= targetDate).OrderByDescending(r => r.Date).FirstOrDefault();
                if (match.Date != default) return (match.Close, match.Date);
            }
            var cached = await FindCached(symbol, targetDate);
            return cached is not null ? (cached.Close, cached.Date) : (null, null);
        }
    }

    // Fetches the symbol's recent history from stockanalysis.com, or returns null when
    // the hourly cooldown hasn't elapsed, the page can't be fetched, or nothing parses.
    async Task<List<(DateOnly Date, decimal Close)>?> TryFetchFallbackHistory(string symbol)
    {
        var now = DateTime.UtcNow;
        if (FallbackAttemptedUtc.TryGetValue(symbol, out var last) && now - last < FallbackCooldown)
            return null;
        FallbackAttemptedUtc[symbol] = now;
        try
        {
            // Absolute URL on purpose: it overrides this client's dps.psx.com.pk BaseAddress.
            // stockanalysis.com answers 403 to a request with no User-Agent, which is what
            // HttpClient sends by default - so identify ourselves.
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://stockanalysis.com/quote/psx/{Uri.EscapeDataString(symbol)}/history/");
            req.Headers.UserAgent.ParseAdd("PsxPortfolio/1.0 (personal portfolio tracker)");
            req.Headers.Accept.ParseAdd("text/html");
            using var res = await http.SendAsync(req);
            res.EnsureSuccessStatusCode();
            var html = await res.Content.ReadAsStringAsync();
            var rows = ParseStockAnalysisHistory(html);
            return rows.Count > 0 ? rows : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Parses the history table out of a stockanalysis.com quote-history page into
    // (date, close) rows. Rows whose first cell isn't a "MMM d, yyyy" date (the header
    // row, anything unexpected) are skipped, as are rows without a parseable close.
    public static List<(DateOnly Date, decimal Close)> ParseStockAnalysisHistory(string html)
    {
        var result = new List<(DateOnly, decimal)>();
        foreach (Match row in HistoryRowRegex.Matches(html))
        {
            var cells = HistoryCellRegex.Matches(row.Groups[1].Value)
                .Select(m => TagRegex.Replace(m.Groups[1].Value, "").Trim())
                .ToList();
            if (cells.Count < 5) continue;
            if (!DateOnly.TryParseExact(cells[0], "MMM d, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (!decimal.TryParse(cells[4], NumberStyles.Number, CultureInfo.InvariantCulture, out var close) || close <= 0)
                continue;
            result.Add((date, close));
        }
        return result;
    }

    // Returns the full cached EOD series for `symbol`, ascending by date - used by the
    // Cumulative P&L chart, which needs a price at many past dates, not just one. Reuses
    // GetPriceAsOf's caching (a single live fetch backfills a symbol's entire history, see
    // its comment above) rather than duplicating the fetch/cache logic here.
    public async Task<List<EodPrice>> GetFullHistory(string symbol)
    {
        await GetPriceAsOf(symbol, DateOnly.FromDateTime(DateTime.UtcNow));
        return await db.EodPrices
            .Where(p => p.Symbol == symbol)
            .OrderBy(p => p.Date)
            .ToListAsync();
    }

    async Task<EodPrice?> FindCached(string symbol, DateOnly targetDate) =>
        await db.EodPrices
            .Where(p => p.Symbol == symbol && p.Date <= targetDate)
            .OrderByDescending(p => p.Date)
            .FirstOrDefaultAsync();

    async Task UpsertRows(string symbol, List<(DateOnly Date, decimal Close)> rows)
    {
        var existingDates = (await db.EodPrices
            .Where(p => p.Symbol == symbol)
            .Select(p => p.Date)
            .ToListAsync())
            .ToHashSet();

        var newRows = rows
            .Where(r => !existingDates.Contains(r.Date))
            .Select(r => new EodPrice { Symbol = symbol, Date = r.Date, Close = r.Close });

        db.EodPrices.AddRange(newRows);
        await db.SaveChangesAsync();
    }

    static DateOnly UnixSecondsToTradingDate(long unixSeconds) =>
        DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime);
}
