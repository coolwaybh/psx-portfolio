using Psx.Api.Entities;

namespace Psx.Api.Services;

public static class CashCalculator
{
    // Current free cash balance. Order doesn't affect this - straight aggregate.
    public static decimal Balance(IEnumerable<CashEntry> entries) =>
        entries.Sum(e => e.Type == CashType.Withdrawal ? -e.Amount : e.Amount);

    // True if removing the entries in `excludeIds` does not make the running cash balance any worse at any
    // point in time: every retained entry must end up at a balance >= 0, OR, where the history was already
    // negative at that point (e.g. a purchase recorded a moment before the deposit that funded it on the same
    // day), at least no lower than it was before. A withdrawal can be valid/invalid purely due to ORDERING
    // relative to deposits, not just the final total, so this replays the whole timeline.
    //
    // Takes a set of ids rather than one, because removing a linked dividend/withdrawal pair together needs
    // both excluded at once - same-date + single-request insertion order does NOT guarantee it's safe to skip
    // re-validating (a third same-day entry can still land between the pair in CreatedAt tie-break order via
    // clock-resolution collisions or a genuinely concurrent request), so this check always actually runs.
    //
    // The old rule ("balance never negative after removal") blocked EVERY delete as soon as the history had one
    // pre-existing negative point, which made even a harmless dividend + offset pair impossible to remove.
    // Same idea for changing one entry's amount/date: the lowest running balance may not drop below what it
    // already was (or below zero, if it never went negative).
    public static bool CanReplaceWithoutWorsening(IEnumerable<CashEntry> entries, int id, decimal newAmount, DateOnly newDate)
    {
        decimal Min(bool replace)
        {
            var seq = entries.Select(e => replace && e.Id == id
                    ? (Date: newDate, Created: e.CreatedAt, Delta: newAmount)
                    : (Date: e.EntryDate, Created: e.CreatedAt, Delta: e.Type == CashType.Withdrawal ? -e.Amount : e.Amount))
                .OrderBy(x => x.Date).ThenBy(x => x.Created);
            decimal run = 0, min = 0;
            foreach (var x in seq) { run += x.Delta; if (run < min) min = run; }
            return min;
        }
        // The edited entry is a Dividend, which always adds to the balance.
        return Min(true) >= Min(false) - 0.000000001m;
    }

    public static bool CanRemoveWithoutNegativeBalance(IEnumerable<CashEntry> entries, IEnumerable<int> excludeIds)
    {
        var excluded = excludeIds as ICollection<int> ?? excludeIds.ToList();
        var ordered = entries
            .OrderBy(e => e.EntryDate)
            .ThenBy(e => e.CreatedAt)
            .ToList();

        decimal before = 0, after = 0;
        foreach (var e in ordered)
        {
            var delta = e.Type == CashType.Withdrawal ? -e.Amount : e.Amount;
            before += delta;
            if (excluded.Contains(e.Id)) continue;
            after += delta;
            // Allowed: not negative, or no worse than it already was at this same point in the history.
            if (after < -0.000000001m && after < before - 0.000000001m) return false;
        }
        return true;
    }
}
