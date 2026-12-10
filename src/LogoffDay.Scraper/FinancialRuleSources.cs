using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LogoffDay.Scraper;

internal static partial class FinancialRuleSources
{
    internal static JsonObject Build(int year, Evidence[] evidence)
    {
        string taxYear = $"{year} to {year + 1}";
        Evidence Source(string key) => evidence.Single(item => item.Key == key);

        var income = Source("income-tax");
        var scotland = Source("scottish-income-tax");
        var ni = Source($"national-insurance-{year}");
        var workplace = Source("workplace-qualifying-earnings");
        var pension = Source("private-pension-tax");
        var flex = Source("money-purchase-allowance");
        var age = Source("normal-minimum-pension-age");

        if (!income.Text.Any(line => line.Contains($"6 April {year} to 5 April {year + 1}", StringComparison.Ordinal))
            || !scotland.Text.Any(line => line.Contains($"{taxYear} Scottish Income Tax rates", StringComparison.Ordinal))
            || workplace.TableHeadings is null)
        {
            throw new InvalidDataException("The current tax year could not be confirmed from the official tables.");
        }

        var standardTable = income.Tables.Single(table => table[0] is ["Band", "Taxable income", "Tax rate"]);
        var scottishTable = scotland.Tables.First(table => table[0] is ["", "Taxable income", "Scottish tax rate"]);
        var personalAllowance = Pounds(One(standardTable, "Personal Allowance")[1], @"^Up to £([\d,]+)$");
        if (Pounds(One(scottishTable, "Personal Allowance")[1], @"^Up to £([\d,]+)$") != personalAllowance)
            throw new InvalidDataException("Published Personal Allowances disagree.");

        var niThresholds = ni.Tables.Single(table => table[0] is ["Class 1 National Insurance thresholds", var title] && title == taxYear);
        var employeeRates = ni.Tables.Single(table => table[0] is
            ["National Insurance category letter", _, "Earnings above primary threshold up to and including upper earnings limit",
                "Balance of earnings above upper earnings limit"]);
        var categoryA = One(employeeRates, "A");
        var qualifying = workplace.Tables.Zip(workplace.TableHeadings)
            .Single(entry => Regex.IsMatch(entry.Second, $@"^\s*{year}\s*(?:to|[-–])\s*{year + 1}\s*$")).First;
        var month = Array.IndexOf(qualifying[0], "1 month");
        if (month < 1) throw new InvalidDataException("The qualifying earnings table has no monthly column.");

        var relief = Rate(Capture(pension, @"provider claims tax relief from the government at the basic (\d+(?:\.\d+)?%) rate"));
        int minimumNet = Amount(Capture(pension, @"£([\d,]+) if you have no earnings in that year"));
        decimal minimumGross = minimumNet * 10_000m / (10_000 - relief);
        if (minimumGross != decimal.Truncate(minimumGross))
            throw new InvalidDataException("Gross pension tax relief floor is not a whole pound.");

        var agePair = Match(Capture(age, @"from age (\d+ to \d+) in April \d{4}"), @"^(\d+) to (\d+)$");
        var ageDate = DateOnly.ParseExact(Capture(age, @"will have effect on and after (\d{1,2} [A-Za-z]+ \d{4})"),
            "d MMMM yyyy", CultureInfo.InvariantCulture);
        var result = new
        {
            schemaVersion = 1,
            version = $"uk-{year}-draft",
            effectiveFrom = $"{year:D4}-04-06",
            sources = new[] { income, scotland, ni, workplace, pension, flex, age }
                .ToDictionary(item => item.Key, item => item.SourceUrl),
            taxYearStart = year,
            personalAllowance,
            personalAllowanceTaperStart = Amount(Capture(income, @"adjusted net income is above £([\d,]+)")),
            standardBands = Bands(standardTable, ["Basic rate", "Higher rate", "Additional rate"], personalAllowance, 0),
            scottishBands = Bands(scottishTable, ["Starter rate", "Basic rate", "Intermediate rate", "Higher rate", "Advanced rate", "Top rate"],
                personalAllowance, 1),
            monthlyNationalInsurance = new
            {
                primaryThreshold = Pounds(One(niThresholds, "Primary threshold")[1], @"£([\d,]+) per month"),
                upperEarningsLimit = Pounds(One(niThresholds, "Upper earnings limit")[1], @"£([\d,]+) per month"),
                mainRateBasisPoints = Rate(categoryA[2]),
                upperRateBasisPoints = Rate(categoryA[3])
            },
            pensions = new
            {
                monthlyQualifyingEarningsLower = Pounds(One(qualifying, "Lower level of qualifying earnings")[month]),
                monthlyQualifyingEarningsUpper = Pounds(One(qualifying, "Upper level of qualifying earnings")[month]),
                reliefAtSourceBasisPoints = relief,
                annualAllowance = Amount(Capture(pension, @"annual allowance\. This is £([\d,]+) this tax year")),
                thresholdIncomeLimit = Amount(Capture(pension, @"threshold income[‘’']? is over £([\d,]+)")),
                minimumRelevantEarningsForRelief = checked((int)minimumGross),
                moneyPurchaseAnnualAllowance = Amount(Capture(flex, @"money purchase annual allowance in the current year if you’ve paid over £([\d,]+)")),
                lumpSumAllowance = Amount(Capture(pension, @"The most you can take is £([\d,]+)\. This is known as the lump sum allowance")),
                lumpSumAndDeathBenefitAllowance = Amount(Capture(pension, @"beneficiaries may be able to take a tax-free lump sum of up to £([\d,]+)")),
                lumpSumTaxFreeBasisPoints = Rate(Capture(pension, @"usually take up to (\d+(?:\.\d+)?%) of the amount")),
                standardAgeBeforeChange = Amount(agePair.Groups[1].Value),
                standardAgeAfterChange = Amount(agePair.Groups[2].Value),
                ageChange = new { ageDate.Year, ageDate.Month, ageDate.Day }
            }
        };
        return JsonSerializer.SerializeToNode(result, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
    }

    // Published tables show gross income with a standard allowance. The final boundary is
    // already fully taxable. Relief extensions follow the engine's supported pension tax model.
    private static JsonObject[] Bands(string[][] table, string[] labels, int allowance, int firstRelief)
    {
        int previousGross = allowance;
        return labels.Select((label, index) =>
        {
            var row = One(table, label);
            var band = new JsonObject
            {
                ["rateBasisPoints"] = Rate(row[2]),
                ["extendForReliefAtSource"] = index >= firstRelief && index < labels.Length - 1
            };
            if (index == labels.Length - 1)
            {
                if (Pounds(row[1], @"^over £([\d,]+)$") != previousGross)
                    throw new InvalidDataException("The final Income Tax band does not follow the previous band.");
            }
            else
            {
                var range = Match(row[1], @"^£([\d,]+) to £([\d,]+)$");
                int start = Amount(range.Groups[1].Value), end = Amount(range.Groups[2].Value);
                if (start != previousGross + 1 || end < start)
                    throw new InvalidDataException("Income Tax band limits are discontinuous.");
                band["upTo"] = end - (index < labels.Length - 2 ? allowance : 0);
                previousGross = end;
            }
            return band;
        }).ToArray();
    }

    private static string[] One(string[][] table, string name) => table.Single(row => row[0] == name);
    private static string Capture(Evidence source, string pattern) => source.Text
        .Select(line => Regex.Match(line, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        .Where(match => match.Success).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Single();
    private static int Pounds(string text, string pattern = @"^£([\d,]+)$") => Amount(Match(text, pattern).Groups[1].Value);
    private static int Amount(string text) => int.Parse(text.Replace(",", "", StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture);
    private static int Rate(string text) => checked((int)(decimal.Parse(Match(text, @"^(\d+(?:\.\d{1,2})?)%$").Groups[1].Value,
        NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) * 100));
    private static Match Match(string text, string pattern)
    {
        var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match : throw new InvalidDataException("An official financial rule changed format.");
    }
}
