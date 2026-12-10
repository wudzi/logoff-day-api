using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace LogoffDay.Scraper;

public sealed record InflationObservation(int AnnualRateBasisPoints, int PeriodYear, int PeriodMonth,
    DateOnly PublishedOn, string SeriesId, string SourceUrl);
public sealed record BankRateObservation(int AnnualRateBasisPoints, DateOnly PublishedOn, string SourceUrl);
public sealed record PensionQuote(int TaxYearStart, int FullNewWeeklyPence, bool Proposed, string SourceUrl);
public sealed record Evidence(string Key, string SourceUrl, string? PublishedOn, string[] Text, string[][][] Tables, string[]? TableHeadings = null);
public sealed record CollectedData(InflationObservation Inflation, BankRateObservation BankRate,
    PensionQuote[] PensionRates, Evidence[] ReviewEvidence, string[] UnavailableOptionalSources, int? ActiveTaxYear = null);

public sealed class PublicSources(HttpClient http)
{
    private const string Gov = "https://www.gov.uk";
    private const string OnsSeries = "https://www.ons.gov.uk/economy/inflationandpriceindices/timeseries/d7g7/mm23";
    private const string OnsData = "https://api.beta.ons.gov.uk/v1/data?uri=/economy/inflationandpriceindices/timeseries/d7g7/mm23";
    private const string BankHistory = "https://www.bankofengland.co.uk/boeapps/database/Bank-Rate.asp";
    private const string Thresholds = "https://www.thepensionsregulator.gov.uk/en/employers/new-employers/im-an-employer-who-has-to-provide-a-pension/declare-your-compliance/ongoing-duties-for-employers/earnings-thresholds";
    private const int MaximumSourceBytes = 1024 * 1024;

    public async Task<CollectedData> CollectAsync(DateOnly today, CancellationToken cancellationToken)
    {
        int taxYear = today < new DateOnly(today.Year, 4, 6) ? today.Year - 1 : today.Year;
        var cpi = FetchAsync(OnsData, false, cancellationToken);
        var bank = FetchAsync(BankHistory, false, cancellationToken);

        var required = new[]
        {
            GovEvidenceAsync("income-tax", "/income-tax-rates", cancellationToken),
            GovEvidenceAsync("scottish-income-tax", "/scottish-income-tax", cancellationToken),
            GovEvidenceAsync($"national-insurance-{taxYear}", $"/guidance/rates-and-thresholds-for-employers-{taxYear}-to-{taxYear + 1}", cancellationToken),
            GovEvidenceAsync("private-pension-tax", "/tax-on-your-private-pension", cancellationToken),
            GovEvidenceAsync("money-purchase-allowance", "/guidance/work-out-your-allowances-if-youve-flexibly-accessed-your-pension", cancellationToken),
            GovEvidenceAsync("normal-minimum-pension-age", "/government/publications/increasing-normal-minimum-pension-age/increasing-normal-minimum-pension-age", cancellationToken),
            GovEvidenceAsync("state-pension-age", "/government/publications/state-pension-age-timetable/state-pension-age-timetable", cancellationToken),
            PageEvidenceAsync("workplace-qualifying-earnings", Thresholds, true, false, cancellationToken)
        };
        var nextNiKey = $"national-insurance-{taxYear + 1}";
        var proposedScottishKey = $"scottish-income-tax-{taxYear + 1}-budget";
        var optional = new[]
        {
            GovEvidenceAsync(nextNiKey, $"/guidance/rates-and-thresholds-for-employers-{taxYear + 1}-to-{taxYear + 2}", cancellationToken, optional: true),
            PageEvidenceAsync(proposedScottishKey,
                $"https://www.gov.scot/publications/scottish-income-tax-rates-and-bands/pages/{taxYear + 1}-to-{taxYear + 2}/",
                true, true, cancellationToken)
        };
        var currentPension = PensionAsync(taxYear, false, cancellationToken);
        var futurePension = PensionAsync(taxYear + 1, true, cancellationToken);
        await Task.WhenAll(required.Cast<Task>().Concat(optional).Concat([cpi, bank, currentPension, futurePension]));

        var pensions = new[] { await currentPension, await futurePension };
        var evidence = required.Concat(optional).Select(task => task.Result).OfType<Evidence>()
            .Concat(pensions.OfType<(PensionQuote Quote, Evidence Evidence)>().Select(item => item.Evidence))
            .OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var unavailable = new List<string>();
        if (optional[0].Result is null) unavailable.Add(nextNiKey);
        if (optional[1].Result is null) unavailable.Add(proposedScottishKey);
        if (pensions[1] is null) unavailable.Add($"state-pension-rate-{taxYear + 1}");
        return new(ParseInflation((await cpi)!, today), ParseBankRate((await bank)!, today),
            pensions.OfType<(PensionQuote Quote, Evidence Evidence)>().Select(item => item.Quote).ToArray(),
            evidence, [.. unavailable], taxYear);
    }

    public static InflationObservation ParseInflation(string json, DateOnly today)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var description = root.GetProperty("description");
        if (description.GetProperty("cdid").GetString() != "D7G7" ||
            description.GetProperty("datasetId").GetString() != "MM23")
        {
            throw new InvalidDataException("ONS returned a different CPI series.");
        }

        var latest = root.GetProperty("months").EnumerateArray()
            .Select(row =>
            {
                var month = DateOnly.ParseExact(row.GetProperty("date").GetString() + " 01", "yyyy MMM dd", CultureInfo.InvariantCulture);
                return (Month: month, Row: row);
            })
            .OrderByDescending(entry => entry.Month)
            .First();
        var published = IsoDate(latest.Row.GetProperty("updateDate").GetString() ?? description.GetProperty("releaseDate").GetString());
        var basisPoints = ScaledNumber(latest.Row.GetProperty("value").GetString()!, 100);
        if (basisPoints <= -10_000 || published > today || published <= latest.Month.AddMonths(1).AddDays(-1))
        {
            throw new InvalidDataException("ONS CPI date or value is invalid.");
        }

        return new(basisPoints, latest.Month.Year, latest.Month.Month, published, "D7G7", OnsSeries);
    }

    public static BankRateObservation ParseBankRate(string html, DateOnly today)
    {
        var tables = Tables(new HtmlParser().ParseDocument(html));
        var table = tables.Single(rows => rows[0] is ["Date Changed", "Rate"]);
        var latest = table.Skip(1).Select(row =>
        {
            if (row.Length != 2) throw new InvalidDataException("Bank of England rate row has changed format.");
            var day = DateOnly.ParseExact(row[0], ["dd MMM yy", "d MMM yy", "dd MMM yyyy", "d MMM yyyy"], CultureInfo.InvariantCulture);
            return new BankRateObservation(ScaledNumber(row[1], 100), day, BankHistory);
        }).MaxBy(row => row.PublishedOn) ?? throw new InvalidDataException("Bank of England history contains no rates.");
        if (latest.PublishedOn > today || latest.AnnualRateBasisPoints is <= -10_000 or > 10_000)
        {
            throw new InvalidDataException("Bank of England rate date or value is invalid.");
        }
        return latest;
    }

    public static PensionQuote ParsePensionRate(string html, int year, bool proposed, string url)
    {
        var table = Tables(new HtmlParser().ParseDocument(html)).Single(rows => rows[0][0] == "New State Pension");
        var column = Array.FindIndex(table[0], cell => Regex.IsMatch(cell,
            $@"\b{year}(?:\s+to\s+{year + 1}|/{(year + 1) % 100:00})\b", RegexOptions.CultureInvariant));
        var rate = table.Single(row => row[0] == "Full rate");
        if (column < 1 || column >= rate.Length) throw new InvalidDataException("DWP table has no matching tax year.");
        var pence = ScaledNumber(rate[column], 100);
        if (pence <= 0) throw new InvalidDataException("DWP full weekly rate is invalid.");
        return new(year, pence, proposed, url);
    }

    private async Task<(PensionQuote Quote, Evidence Evidence)?> PensionAsync(int year, bool optional,
        CancellationToken cancellationToken)
    {
        var parent = $"/government/publications/benefit-and-pension-rates-{year}-to-{year + 1}";
        var index = await FetchAsync(Gov + "/api/content" + parent, optional, cancellationToken);
        if (index is null) return null;

        using var publication = JsonDocument.Parse(index);
        var path = publication.RootElement.GetProperty("details").GetProperty("attachments").EnumerateArray()
            .Where(item => item.GetProperty("attachment_type").GetString() == "html")
            .Select(item => item.GetProperty("url").GetString())
            .Single(value => value is not null && value.StartsWith(parent + "/", StringComparison.Ordinal)
                && Regex.IsMatch(value[(parent.Length + 1)..], @"\A[a-z0-9-]+\z"))!;
        var data = await FetchAsync(Gov + "/api/content" + path, false, cancellationToken);
        using var article = JsonDocument.Parse(data!);
        var title = article.RootElement.GetProperty("title").GetString()!;
        var html = article.RootElement.GetProperty("details").GetProperty("body").GetString()!;
        var quote = ParsePensionRate(html, year, title.Contains("proposed", StringComparison.OrdinalIgnoreCase), Gov + path);
        var tables = Tables(new HtmlParser().ParseDocument(html)).Where(rows => rows[0][0] == "New State Pension").ToArray();
        return (quote, new($"state-pension-rate-{year}", Gov + path, UpdatedDate(article.RootElement), [title], tables));
    }

    private async Task<Evidence?> GovEvidenceAsync(string key, string path, CancellationToken cancellationToken, bool optional = false)
    {
        var json = await FetchAsync(Gov + "/api/content" + path, optional, cancellationToken);
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        var entry = document.RootElement;
        var details = entry.GetProperty("details");
        var html = details.TryGetProperty("body", out var body) ? body.GetString() :
            string.Join("\n", details.GetProperty("parts").EnumerateArray().Select(part => part.GetProperty("body").GetString()));
        return ExtractEvidence(key, Gov + path, UpdatedDate(entry), html!, false);
    }

    private async Task<Evidence?> PageEvidenceAsync(string key, string url, bool requireTable, bool optional,
        CancellationToken cancellationToken)
    {
        var html = await FetchAsync(url, optional, cancellationToken);
        return html is null ? null : ExtractEvidence(key, url, null, html, requireTable, "main");
    }

    private static Evidence ExtractEvidence(string key, string url, string? date, string html, bool requireTable,
        string? selector = null)
    {
        var document = new HtmlParser().ParseDocument(html);
        IParentNode article = selector is null ? document : document.QuerySelector(selector)
            ?? throw new InvalidDataException($"No article content in {key}.");
        var tables = Tables(article);
        var paragraphs = article.QuerySelectorAll("h1, h2, h3, h4, p, li")
            .Where(element => element.Closest("nav, footer, table, script, style") is null)
            .Select(element => Clean(element.TextContent)).Where(text => text.Length > 0).ToArray();
        if ((paragraphs.Length == 0 && tables.Length == 0) || (requireTable && tables.Length == 0) ||
            (key.StartsWith("national-insurance-", StringComparison.Ordinal) && tables.Length == 0))
        {
            throw new InvalidDataException($"No usable source evidence in {key}.");
        }
        var tableHeadings = new List<string>();
        var heading = "";
        foreach (var element in article.QuerySelectorAll("h2, h3, h4, table"))
        {
            if (element.LocalName != "table") heading = Clean(element.TextContent);
            else if (ReadTable(element).Length > 0) tableHeadings.Add(heading);
        }
        return new(key, url, date, paragraphs, tables, [.. tableHeadings]);
    }

    private static string[][][] Tables(IParentNode document) => document.QuerySelectorAll("table")
        .Select(ReadTable).Where(table => table.Length > 0).ToArray();

    private static string[][] ReadTable(IElement table) => table.QuerySelectorAll("tr")
        .Select(row => row.Children.Where(cell => cell.LocalName is "th" or "td")
            .Select(cell => Clean(cell.TextContent)).ToArray()).Where(row => row.Length > 0).ToArray();

    private static string Clean(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private static DateOnly IsoDate(string? text) =>
        text is { Length: >= 10 } && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : throw new InvalidDataException("Source publication date is missing or malformed.");

    private static string? UpdatedDate(JsonElement content) =>
        content.TryGetProperty("public_updated_at", out var value) ? IsoDate(value.GetString()).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    private static int ScaledNumber(string text, int multiplier)
    {
        if (!decimal.TryParse(text.Trim().TrimStart('£'), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidDataException("Source number is malformed.");
        }
        var scaled = value * multiplier;
        return scaled == decimal.Truncate(scaled) ? checked((int)scaled) :
            throw new InvalidDataException("Source number has excess precision.");
    }

    private async Task<string?> FetchAsync(string url, bool optional, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (optional && response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Official source {new Uri(url).Host}{new Uri(url).AbsolutePath} returned HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        }
        if (response.Content.Headers.ContentLength > MaximumSourceBytes) throw new InvalidDataException("Source response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaximumSourceBytes) throw new InvalidDataException("Source response is too large.");
            buffer.Write(chunk, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
