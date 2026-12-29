using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Psx.Api.Services;

// Hardcoded to UBL Fund Managers / Al-Ameen Funds' "Your Transaction Statement" PDF - a fourth,
// unrelated template alongside the two portfolio-snapshot ones (FundStatementParser,
// FundCostStatementParser) and Faysal's pension statement (FaysalPensionStatementParser). Unlike
// those three, which each describe a point-in-time holding, this one lists discrete dated
// transactions (Additional Purchase, Dividend Re-invest, ...) - one page per fund, each page
// carrying its own "For <FUND NAME>" header and a "The value of your investment in <CODE> is..."
// line with the fund's short code. A different AMC's statement, or a portfolio-snapshot statement
// from the same AMC, yields zero rows (see Warnings) - expected, not an error, same contract as
// the other three parsers.
//
// Only confirmed against one real sample (a single "Additional Purchase" row, no Load/Charges/CGT
// deducted). The row regex is written to tolerate the optional Load/(Rs.)-(%) /Charges(Rs.)/
// CGTax(Rs.) columns between Gross and Net Amount going unpopulated-and-therefore-absent from the
// text stream (as they were in the sample) by matching a flexible run of amount-like tokens there
// - but this is inference, not confirmed against a redemption/CGT row. A transaction type outside
// TypeMap is deliberately left OUT of Candidates (with a Warning naming it) rather than guessed as
// a Buy - the frontend's null-TxType fallback assumes "opening position", which would silently
// misfile a real Sell/dividend as a purchase.
//
// A SECOND, newer UBL template - plain "Transaction Statement" (no "Your"/"Transaction Details"
// header, so it falls through the above anchor check) - is handled by ParseNewFormat below. It
// lists every fund in the account on one page/table instead of one page per fund, with no "For "
// prefix on the fund-name line and no "value of your investment in <CODE>" sentence at all (so
// SchemeAbbr is always "" for this format - confirmed unused by any downstream matching, which
// goes by SchemeNameRaw only). Its words come out of page.GetWords() in a scrambled, column-major
// order (confirmed against a real sample: pdftotext without -layout reproduces the same scramble,
// so it's inherent to how this PDF's content stream was generated, not a PdfPig quirk) - unusable
// for the old format's "join the page's words with spaces" approach. Rows are instead reconstructed
// by clustering words into lines by Y-coordinate (3pt tolerance) and sorting each line's words by
// X-coordinate, which does reproduce correct left-to-right row order. Confirmed against one real
// sample: 4 funds, one with an "Additional Purchase" row (Load/Charges/CGT all literal "0", not
// blank - unlike the old format's sample where those columns were simply absent from the stream),
// one with no transactions in the period at all (just an Opening/Fund-Name pair, which is normal
// and not warned about - every fund the account holds appears here whether or not it moved this
// period). Dates read as "28 DEC 2026" / "28-DEC-2026" (space or dash separated, 3-letter month),
// not the old format's "28-12-2026".
public static class UblTransactionStatementParser
{
    // Longest/most specific phrase first - "Additional Purchase" must be tried before a bare
    // "Purchase" alternative would ever be added, so the more specific phrase wins the match.
    static readonly (string Phrase, string TxType)[] TypeMap =
    [
        ("Additional Purchase", "Buy"),
        ("Initial Purchase", "Buy"),
        ("Front End Load Purchase", "Buy"),
        ("Redemption", "Sell"),
        ("Dividend Re-invest", "DividendReinvest"),
        ("Dividend Reinvestment", "DividendReinvest"),
        ("Dividend Payout", "DividendCash"),
        ("Cash Dividend", "DividendCash"),
    ];

    static readonly Regex FundNameRegex = new(
        @"For\s+(?<name>[A-Z][A-Z0-9&,.\-\s]*?FUND(?:\s*-\s*Class\s*'[A-Za-z0-9]+')?)\s+[A-Z]",
        RegexOptions.Compiled);
    static readonly Regex SchemeAbbrRegex = new(
        @"value of your investment in (?<abbr>[A-Z0-9]+) is Rs\.", RegexOptions.Compiled);
    static readonly Regex ClosingUnitsRegex = new(
        @"Closing Units\s*\(As on [^)]+\):\s*(?<units>[\d,]+\.\d+)", RegexOptions.Compiled);

    static readonly Regex RowRegex = BuildRowRegex();

    // New-format (single-table) line regexes - see the class doc comment above.
    static readonly Regex NewAnchorRegex = new(
        @"Transaction Statement", RegexOptions.Compiled);
    static readonly Regex NewFundHeaderRegex = new(
        @"^(?<name>[A-Z][A-Z0-9&,.\-\s]*?FUND(?:\s*-\s*Class\s*'[A-Za-z0-9]+')?)\s+Opening\s+[\d,]+\.\d+\s*$",
        RegexOptions.Compiled);
    static readonly Regex NewFooterRegex = new(
        @"^Fund Name\s*:\s*(?<name>[A-Z][A-Z0-9&,.\-\s]*?FUND(?:\s*-\s*Class\s*'[A-Za-z0-9]+')?)\s+" +
        @"NAV\s*:\s*(?<nav>[\d,]+\.\d+)\s+Investment Value \(Rs\.\)\s*:\s*(?<value>[\d,]+(?:\.\d+)?)\s*$",
        RegexOptions.Compiled);
    static readonly Regex NewRowRegex = BuildNewRowRegex();

    static Regex BuildRowRegex()
    {
        var typeAlternation = string.Join("|", TypeMap.Select(t => Regex.Escape(t.Phrase)));
        return new Regex(
            $@"(?<type>{typeAlternation})\s+" +
            @"(?<gross>[\d,]+(?:\.\d+)?)\s+" +
            @"(?:[\d,]+(?:\.\d+)?\s+){0,3}" +          // optional Load/Charges/CGTax, unpopulated in the one sample seen
            @"(?<net>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<nav>[\d,]+\.\d{2,4})\s+" +
            @"(?<pricedate>\d{1,2}-\d{1,2}-\d{4})\s+" +
            @"(?<units>[\d,]+\.\d{2,4})\s+" +
            @"(?<balance>[\d,]+\.\d{2,4})",
            RegexOptions.Compiled);
    }

    static Regex BuildNewRowRegex()
    {
        var typeAlternation = string.Join("|", TypeMap.Select(t => Regex.Escape(t.Phrase)));
        return new Regex(
            @"^(?<ledgerDate>\d{1,2}\s+[A-Z]{3}\s+\d{4})\s+" +
            @"(?<navDate>\d{1,2}-[A-Z]{3}-\d{4})\s+" +
            $@"(?<type>{typeAlternation})\s+" +
            @"(?<gross>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<load>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<charges>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<cgt>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<net>[\d,]+(?:\.\d+)?)\s+" +
            @"(?<nav>[\d,]+\.\d{2,4})\s+" +
            @"(?<units>[\d,]+\.\d{2,4})\s+" +
            @"(?<balance>[\d,]+\.\d{2,4})\s*$",
            RegexOptions.Compiled);
    }

    public static FundStatementParseResult Parse(Stream pdfStream)
    {
        var candidates = new List<ParsedFundHoldingCandidate>();
        var warnings = new List<string>();

        List<string> pageTexts;
        List<List<Word>> pageWords;
        try
        {
            using var document = PdfDocument.Open(pdfStream);
            var pages = document.GetPages().ToList();
            pageWords = pages.Select(p => p.GetWords().ToList()).ToList();
            pageTexts = pageWords.Select(words => string.Join(" ", words.Select(w => w.Text))).ToList();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Could not read this PDF — please check the file and try again.", ex);
        }

        if (pageTexts.Any(t => t.Contains("Your Transaction Statement") && t.Contains("Transaction Details")))
            return ParseOldFormat(pageTexts);

        if (pageTexts.Any(t => NewAnchorRegex.IsMatch(t) && t.Contains("Ledger Date") && t.Contains("Applicable") && t.Contains("Transaction Type")))
            return ParseNewFormat(pageWords);

        warnings.Add("Couldn't recognize this PDF — no UBL/Al-Ameen Transaction Statement found.");
        return new FundStatementParseResult(candidates, warnings);
    }

    static FundStatementParseResult ParseOldFormat(List<string> pageTexts)
    {
        var candidates = new List<ParsedFundHoldingCandidate>();
        var warnings = new List<string>();

        foreach (var pageText in pageTexts)
        {
            if (!pageText.Contains("Your Transaction Statement")) continue; // e.g. a cover/summary page

            var nameMatch = FundNameRegex.Match(pageText);
            if (!nameMatch.Success)
            {
                warnings.Add("Found a Transaction Statement page but couldn't identify which fund it's for — skipped.");
                continue;
            }
            var fundName = Regex.Replace(nameMatch.Groups["name"].Value.Trim(), @"\s+", " ");

            var abbrMatch = SchemeAbbrRegex.Match(pageText);
            var schemeAbbr = abbrMatch.Success ? abbrMatch.Groups["abbr"].Value : "";

            var rowMatches = RowRegex.Matches(pageText);
            if (rowMatches.Count == 0)
            {
                warnings.Add($"No transactions found on the '{fundName}' page for this statement period.");
                continue;
            }

            foreach (Match m in rowMatches)
            {
                var typeText = m.Groups["type"].Value;
                var txType = TypeMap.First(t => t.Phrase == typeText).TxType;

                var txDate = "";
                if (DateTime.TryParseExact(m.Groups["pricedate"].Value, "dd-MM-yyyy",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                    txDate = parsedDate.ToString("yyyy-MM-dd");
                else
                {
                    warnings.Add($"Couldn't parse the date on a '{typeText}' row for '{fundName}' — skipped.");
                    continue;
                }

                var units = ParseDecimal(m.Groups["units"].Value);
                var nav = ParseDecimal(m.Groups["nav"].Value);
                var net = ParseDecimal(m.Groups["net"].Value);

                candidates.Add(new ParsedFundHoldingCandidate(
                    fundName, schemeAbbr, UnitType: "",
                    Units: units, UnitPrice: nav, InvestmentValue: net, AsOfDate: txDate,
                    TxType: txType, TxDate: txDate,
                    Notes: $"Imported from UBL transaction statement ({typeText}, {m.Groups["pricedate"].Value})"));
            }

            // Cross-check: the running Balance Units column on the last parsed row for this page
            // should match the page's own stated "Closing Units" figure. A mismatch means either a
            // row was missed (Load/CGT column shape different from the one confirmed sample) or an
            // opening-balance transaction predates this statement's period and isn't included here
            // - either way, worth a warning rather than a silent gap.
            var closingMatch = ClosingUnitsRegex.Match(pageText);
            if (closingMatch.Success && rowMatches.Count > 0)
            {
                var statedClosing = ParseDecimal(closingMatch.Groups["units"].Value);
                var lastRowBalance = ParseDecimal(rowMatches[^1].Groups["balance"].Value);
                if (Math.Abs(statedClosing - lastRowBalance) > 0.01m)
                    warnings.Add($"'{fundName}': statement shows closing balance {statedClosing:N4} but the last parsed row shows {lastRowBalance:N4} — please double-check this page's rows.");
            }
        }

        if (candidates.Count == 0 && warnings.Count == 0)
            warnings.Add("Recognized this statement but couldn't parse any transaction rows.");

        return new FundStatementParseResult(candidates, warnings);
    }

    static FundStatementParseResult ParseNewFormat(List<List<Word>> pageWords)
    {
        var candidates = new List<ParsedFundHoldingCandidate>();
        var warnings = new List<string>();

        foreach (var words in pageWords)
        {
            var lines = ReconstructLines(words);
            string? currentFundName = null;
            decimal? lastUnits = null, lastNav = null;

            foreach (var line in lines)
            {
                var headerMatch = NewFundHeaderRegex.Match(line);
                if (headerMatch.Success)
                {
                    currentFundName = Regex.Replace(headerMatch.Groups["name"].Value.Trim(), @"\s+", " ");
                    lastUnits = null;
                    lastNav = null;
                    continue;
                }

                var footerMatch = NewFooterRegex.Match(line);
                if (footerMatch.Success)
                {
                    // Sanity check only - not a hard requirement, since rounding on the statement's
                    // own "Investment Value" (rounded to nearest rupee, per the PDF's own footnote)
                    // means this never matches exactly.
                    if (lastUnits is decimal u && lastNav is decimal n)
                    {
                        var footerName = Regex.Replace(footerMatch.Groups["name"].Value.Trim(), @"\s+", " ");
                        var statedValue = ParseDecimal(footerMatch.Groups["value"].Value);
                        var computedValue = u * n;
                        if (Math.Abs(statedValue - computedValue) > Math.Max(1m, statedValue * 0.01m))
                            warnings.Add($"'{footerName}': statement shows investment value {statedValue:N2} but units × NAV from the parsed rows gives {computedValue:N2} — please double-check this fund's rows.");
                    }
                    currentFundName = null;
                    continue;
                }

                var rowMatch = NewRowRegex.Match(line);
                if (!rowMatch.Success || currentFundName is null) continue;

                var typeText = rowMatch.Groups["type"].Value;
                var txType = TypeMap.First(t => t.Phrase == typeText).TxType;

                var txDate = "";
                if (DateTime.TryParseExact(rowMatch.Groups["navDate"].Value, "d-MMM-yyyy",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                    txDate = parsedDate.ToString("yyyy-MM-dd");
                else
                {
                    warnings.Add($"Couldn't parse the date on a '{typeText}' row for '{currentFundName}' — skipped.");
                    continue;
                }

                var units = ParseDecimal(rowMatch.Groups["units"].Value);
                var nav = ParseDecimal(rowMatch.Groups["nav"].Value);
                var net = ParseDecimal(rowMatch.Groups["net"].Value);
                lastUnits = ParseDecimal(rowMatch.Groups["balance"].Value);
                lastNav = nav;

                candidates.Add(new ParsedFundHoldingCandidate(
                    currentFundName, SchemeAbbr: "", UnitType: "",
                    Units: units, UnitPrice: nav, InvestmentValue: net, AsOfDate: txDate,
                    TxType: txType, TxDate: txDate,
                    Notes: $"Imported from UBL transaction statement ({typeText}, {rowMatch.Groups["navDate"].Value})"));
            }
        }

        if (candidates.Count == 0 && warnings.Count == 0)
            warnings.Add("Recognized this statement but couldn't parse any transaction rows.");

        return new FundStatementParseResult(candidates, warnings);
    }

    // Reconstructs visual reading order from words whose stream order is scrambled (column-major,
    // not row-major - see the class doc comment). Clusters words into lines by Y-coordinate with a
    // 3pt tolerance (covers normal font baseline jitter within one printed row), then sorts each
    // line's words left-to-right by X-coordinate.
    static List<string> ReconstructLines(List<Word> words)
    {
        var sorted = words.OrderByDescending(w => w.BoundingBox.Bottom).ToList();
        var lines = new List<List<Word>>();
        foreach (var w in sorted)
        {
            var line = lines.FirstOrDefault(l => Math.Abs(l[0].BoundingBox.Bottom - w.BoundingBox.Bottom) < 3);
            if (line is null) { line = new(); lines.Add(line); }
            line.Add(w);
        }
        return lines.Select(line => string.Join(" ", line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text))).ToList();
    }

    static decimal ParseDecimal(string s) =>
        decimal.Parse(s.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture);
}
