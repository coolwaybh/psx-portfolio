using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;

namespace Psx.Api.Services;

// Last-resort fallback for /api/funds/import/pdf, tried only when all four hardcoded-format
// parsers (FundStatementParser, FundCostStatementParser, FaysalPensionStatementParser,
// UblTransactionStatementParser) return zero candidates - i.e. an AMC changes its PDF layout
// again, or a statement from an AMC nobody's written a parser for yet shows up. Unlike those
// four, which read extracted text/word-position data, this sends the raw PDF bytes straight to
// Claude as a document content block - Claude reads the rendered page, so it isn't tripped up by
// a content stream's word order (confirmed scrambled/column-major on at least one real UBL
// template - see UblTransactionStatementParser's doc comment) and isn't hardcoded to any one
// AMC's wording, so it's the one path that survives a format change without a code fix.
//
// Trade-off: non-deterministic and unverified per-row, unlike the regex parsers' exact-match
// guarantee. Mitigated the same way a bad OCR or a bad regex match already would be - nothing
// here is ever auto-saved; every candidate still goes through the existing one-by-one review UI
// before being posted as a real Buy/Sell/dividend or opening position. Every candidate's Notes is
// prefixed with a visible warning, and one overall warning is always added when this path ran at
// all, so the user never mistakes an AI guess for a confirmed-format match.
//
// Model is Sonnet, not Haiku - confirmed by testing both against a real statement (4 funds, 3
// real transactions, 1 fund with no activity that period): Haiku invented a transaction that
// didn't exist (treated an opening balance as a Buy) and got one fund's units/amount wrong by
// ~2x; Sonnet matched the source PDF exactly on all three real rows and correctly left the
// no-activity fund out. Worth re-checking if cost ever forces a move back to Haiku.
public static class AiFundStatementParser
{
    const string AiVerifyWarning = "⚠ AI-extracted — please verify every row against the original PDF before confirming.";

    public static async Task<FundStatementParseResult> ParseAsync(byte[] pdfBytes, string apiKey, CancellationToken ct = default)
    {
        var client = new AnthropicClient { APIKey = apiKey };

        var prompt =
            """
            This is a mutual fund / pension fund statement PDF from some asset management
            company (AMC) - it could be UBL Funds/Al-Ameen, MCB-Arif Habib, NBP Funds, HBL Asset
            Management, Faysal, Alfalah, or another AMC entirely, in any layout.

            It is one of two kinds:
            1. A POINT-IN-TIME HOLDINGS SNAPSHOT (e.g. "Portfolio Statement", "Consolidated
               Statement") - lists each fund currently held with units, NAV/price and value as
               of one date. For this kind, treat each fund row as a single opening position:
               set tx_type and tx_date to null, and as_of_date to the statement's date.
            2. A DISCRETE TRANSACTION LIST (e.g. "Transaction Statement") - lists dated
               transactions (purchase, redemption, dividend reinvestment/payout) per fund,
               sometimes with a running unit balance. For this kind, emit one row per
               transaction, with tx_type set to exactly one of: "Buy" (any purchase),
               "Sell" (redemption), "DividendReinvest" (dividend reinvested into more units),
               "DividendCash" (dividend paid out, not reinvested) - and tx_date set to that
               transaction's date. If a transaction's nature doesn't clearly fit one of those
               four, leave it out entirely rather than guessing, and instead add a warning
               naming it.

            Respond with ONLY a single JSON object (no markdown fences, no extra text) in
            exactly this shape:
            {
              "rows": [
                {
                  "scheme_name_raw": "full fund name as printed",
                  "unit_type": "e.g. Income Units, Growth Units, or \"\" if not shown",
                  "units": 123.45,
                  "unit_price": 123.45,
                  "investment_value": 123.45,
                  "as_of_date": "YYYY-MM-DD or \"\" if tx_type is set",
                  "tx_type": "Buy|Sell|DividendReinvest|DividendCash or null",
                  "tx_date": "YYYY-MM-DD or null if tx_type is null"
                }
              ],
              "warnings": ["any row you could not confidently parse, or anything unusual - plain text, one per issue"]
            }

            If you cannot find any recognizable fund holdings or transactions in this PDF at
            all, return "rows": [] and say why in "warnings".
            """;

        var message = new MessageParam
        {
            Role = Role.User,
            Content = new List<ContentBlockParam>
            {
                new DocumentBlockParam(new Base64PDFSource(Convert.ToBase64String(pdfBytes))),
                new TextBlockParam(prompt),
            },
        };

        var response = await client.Messages.Create(new MessageCreateParams
        {
            Model = "claude-sonnet-5-6",
            MaxTokens = 4096,
            Messages = [message],
        }, cancellationToken: ct);

        var text = string.Join("\n", response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
        return Parse(text);
    }

    static FundStatementParseResult Parse(string text)
    {
        var candidates = new List<ParsedFundHoldingCandidate>();
        var warnings = new List<string> { AiVerifyWarning };

        // Claude occasionally wraps JSON in a ```json fence despite the instruction not to -
        // strip it defensively rather than failing the whole import over formatting, same
        // pattern as FundamentalAnalysisService.
        var match = Regex.Match(text, @"\{.*\}", RegexOptions.Singleline);
        if (!match.Success)
        {
            warnings.Add("AI response did not contain a JSON object - could not parse this PDF.");
            return new FundStatementParseResult(candidates, warnings);
        }

        using var doc = JsonDocument.Parse(match.Value);
        var root = doc.RootElement;

        if (root.TryGetProperty("warnings", out var warningsEl) && warningsEl.ValueKind == JsonValueKind.Array)
            foreach (var w in warningsEl.EnumerateArray())
                if (w.GetString() is { Length: > 0 } wText)
                    warnings.Add(wText);

        if (!root.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
            return new FundStatementParseResult(candidates, warnings);

        foreach (var row in rowsEl.EnumerateArray())
        {
            string? schemeName = row.TryGetProperty("scheme_name_raw", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(schemeName))
            {
                warnings.Add("AI returned a row with no fund name - skipped.");
                continue;
            }

            if (!TryGetDecimal(row, "units", out var units) ||
                !TryGetDecimal(row, "unit_price", out var unitPrice) ||
                !TryGetDecimal(row, "investment_value", out var investmentValue))
            {
                warnings.Add($"'{schemeName}': AI returned a row with a missing/invalid number - skipped.");
                continue;
            }

            string? txType = row.TryGetProperty("tx_type", out var tt) && tt.ValueKind == JsonValueKind.String ? tt.GetString() : null;
            if (txType is not (null or "Buy" or "Sell" or "DividendReinvest" or "DividendCash"))
            {
                warnings.Add($"'{schemeName}': AI returned an unrecognized transaction type '{txType}' - skipped.");
                continue;
            }

            var dateField = txType is null ? "as_of_date" : "tx_date";
            var dateRaw = row.TryGetProperty(dateField, out var d) ? d.GetString() : null;
            if (string.IsNullOrWhiteSpace(dateRaw) || !DateTime.TryParse(dateRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                warnings.Add($"'{schemeName}': AI returned a missing/invalid date - skipped.");
                continue;
            }
            var date = parsedDate.ToString("yyyy-MM-dd");

            var unitType = row.TryGetProperty("unit_type", out var ut) ? ut.GetString() ?? "" : "";

            candidates.Add(new ParsedFundHoldingCandidate(
                schemeName.Trim(), SchemeAbbr: "", unitType,
                units, unitPrice, investmentValue,
                AsOfDate: txType is null ? date : "",
                TxType: txType, TxDate: txType is null ? null : date,
                Notes: AiVerifyWarning));
        }

        return new FundStatementParseResult(candidates, warnings);
    }

    static bool TryGetDecimal(JsonElement row, string prop, out decimal value)
    {
        value = 0;
        if (!row.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.Number => el.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(el.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }
}
