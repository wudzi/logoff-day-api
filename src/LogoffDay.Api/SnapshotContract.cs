using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LogoffDay.Api;

public sealed record PlanningSnapshot(byte[] Bytes, string ETag, string? Signature = null)
{
    public bool Matches(IEnumerable<string> headerValues)
    {
        return headerValues.SelectMany(value => value.Split(',')).Any(value =>
        {
            var tag = value.Trim();
            return tag == "*" || tag == ETag || tag == "W/" + ETag;
        });
    }
}

public static partial class SnapshotContract
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string ReadPointer(byte[] json)
    {
        var pointer = JsonSerializer.Deserialize<Pointer>(json, JsonOptions);
        if (pointer?.Snapshot is not { } name || !SnapshotPath().IsMatch(name))
        {
            throw new InvalidDataException("The current pointer must name a versioned snapshot.");
        }

        return name;
    }

    public static PlanningSnapshot ReadSnapshot(string path, byte[] json)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(json, JsonOptions);
        if (snapshot is null || snapshot.SchemaVersion != 1 || string.IsNullOrWhiteSpace(snapshot.Version)
            || path != $"snapshots/{snapshot.Version}.json" || !SnapshotPath().IsMatch(path)
            || snapshot.PlanningDefaults is not { AnnualInflationBasisPoints: > -10_000 }
            || !ValidCpi(snapshot.ObservedCPI)
            || (snapshot.ObservedBankRate is { } bank && (bank.AnnualRateBasisPoints <= -10_000
                || !PublicationDate(bank.PublishedOn, out _) || !Source(bank.SourceURL, "www.bankofengland.co.uk")))
            || (snapshot.StatePensionReference is { } pension && (pension.TaxYearStart is < 1 or >= 9999
                || pension.FullNewWeeklyPence <= 0 || !Source(pension.SourceURL, "www.gov.uk"))))
        {
            throw new InvalidDataException("The current planning snapshot is invalid.");
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(json));
        return new PlanningSnapshot(json, $"\"{hash}\"");
    }

    public static (string Path, string Signature) ReadSignedPointer(byte[] json)
    {
        var path = ReadPointer(json);
        var pointer = JsonSerializer.Deserialize<Pointer>(json, JsonOptions);
        var signature = pointer?.Signature;
        if (signature is null || signature.Length > 108 || signature.Any(char.IsWhiteSpace)
            || !Convert.TryFromBase64String(signature, new byte[81], out var length) || length is < 8 or > 72)
            throw new InvalidDataException("The approved snapshot pointer requires a P-256 signature.");
        return (path, signature);
    }

    public static PlanningSnapshot ReadFinancialSnapshot(string path, byte[] json, string? signature = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 2 || root.GetProperty("revision").GetInt32() < 1
            || path != $"snapshots/{root.GetProperty("version").GetString()}.json" || !SnapshotPath().IsMatch(path))
            throw new InvalidDataException("Invalid combined financial snapshot metadata.");

        var planning = root.GetProperty("planningData");
        ReadSnapshot($"snapshots/{planning.GetProperty("version").GetString()}.json",
            System.Text.Encoding.UTF8.GetBytes(planning.GetRawText()));
        var years = root.GetProperty("financialRules").EnumerateArray().ToArray();
        if (years.Length is < 1 or > 64) throw new InvalidDataException("Invalid number of financial rule years.");
        var previousYear = 0;
        foreach (var rules in years)
        {
            var year = rules.GetProperty("taxYearStart").GetInt32();
            if (year is < 1 or >= 9999 || (previousYear != 0 && year != previousYear + 1)
                || rules.GetProperty("effectiveFrom").GetString() != $"{year:D4}-04-06"
                || rules.GetProperty("schemaVersion").GetInt32() != 1
                || string.IsNullOrWhiteSpace(rules.GetProperty("version").GetString()))
                throw new InvalidDataException("Financial rule years must be contiguous and effective from 6 April.");
            ValidateRules(rules);
            previousYear = year;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(json));
        return new PlanningSnapshot(json, $"\"{hash}\"", signature);
    }

    private static void ValidateRules(JsonElement rules)
    {
        static int Int(JsonElement value, string name, int min = 0, int max = int.MaxValue)
        {
            var number = value.GetProperty(name).GetInt32();
            return number >= min && number <= max ? number : throw new InvalidDataException($"Invalid rule field {name}.");
        }

        var allowance = Int(rules, "personalAllowance");
        Int(rules, "personalAllowanceTaperStart", allowance);
        foreach (var name in new[] { "standardBands", "scottishBands" })
        {
            var bands = rules.GetProperty(name).EnumerateArray().ToArray();
            if (bands.Length is < 2 or > 20) throw new InvalidDataException($"Invalid {name} length.");
            var bound = 0;
            var rate = 0;
            for (var index = 0; index < bands.Length; index++)
            {
                var band = bands[index];
                rate = Int(band, "rateBasisPoints", rate, 5000);
                _ = band.GetProperty("extendForReliefAtSource").GetBoolean();
                if (index < bands.Length - 1) bound = Int(band, "upTo", checked(bound + 1));
                else if (band.TryGetProperty("upTo", out var limit) && limit.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException($"Invalid top band in {name}.");
            }
        }

        var ni = rules.GetProperty("monthlyNationalInsurance");
        Int(ni, "upperEarningsLimit", checked(Int(ni, "primaryThreshold") + 1));
        Int(ni, "mainRateBasisPoints", 0, 9999);
        Int(ni, "upperRateBasisPoints", 0, 9999);
        var pension = rules.GetProperty("pensions");
        Int(pension, "monthlyQualifyingEarningsUpper", checked(Int(pension, "monthlyQualifyingEarningsLower") + 1));
        Int(pension, "reliefAtSourceBasisPoints", 0, 9999);
        Int(pension, "annualAllowance", Int(pension, "moneyPurchaseAnnualAllowance", 1));
        Int(pension, "thresholdIncomeLimit", 1);
        Int(pension, "minimumRelevantEarningsForRelief");
        Int(pension, "lumpSumAndDeathBenefitAllowance", Int(pension, "lumpSumAllowance"));
        Int(pension, "lumpSumTaxFreeBasisPoints", 0, 10000);
        Int(pension, "standardAgeAfterChange", Int(pension, "standardAgeBeforeChange", 0, 120), 120);
        var change = pension.GetProperty("ageChange");
        if (!PublicationDate($"{Int(change, "year", 1, 9999):D4}-{Int(change, "month", 1, 12):D2}-{Int(change, "day", 1, 31):D2}", out _))
            throw new InvalidDataException("Invalid pension age change date.");
        var sources = rules.GetProperty("sources").EnumerateObject().ToArray();
        if (sources.Length == 0 || sources.Any(item => !Uri.TryCreate(item.Value.GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host is not ("www.gov.uk" or "www.thepensionsregulator.gov.uk")))
            throw new InvalidDataException("Invalid financial rule sources.");
    }

    private static bool ValidCpi(Cpi? cpi)
    {
        return cpi is { AnnualRateBasisPoints: > -10_000, SeriesID: "D7G7", PeriodYear: >= 1 and <= 9999,
                PeriodMonth: >= 1 and <= 12 }
            && PublicationDate(cpi.PublishedOn, out var date)
            && (date.Year, date.Month).CompareTo((cpi.PeriodYear, cpi.PeriodMonth)) > 0
            && Source(cpi.SourceURL, "www.ons.gov.uk");
    }

    private static bool PublicationDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool Source(Uri? uri, string host) =>
        uri is { IsAbsoluteUri: true, Scheme: "https" } && uri.Host == host;

    [GeneratedRegex("\\Asnapshots/[a-z0-9]+(?:-[a-z0-9]+)*\\.json\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotPath();

    private sealed record Pointer(string? Snapshot, string? Signature);
    private sealed record Snapshot(int SchemaVersion, string? Version, Defaults? PlanningDefaults, Cpi? ObservedCPI,
        BankRate? ObservedBankRate, Pension? StatePensionReference);
    private sealed record Defaults([property: JsonRequired] int AnnualInflationBasisPoints);
    private sealed record Cpi([property: JsonRequired] int AnnualRateBasisPoints, int PeriodYear, int PeriodMonth, string? PublishedOn,
        string? SeriesID, Uri? SourceURL);
    private sealed record BankRate([property: JsonRequired] int AnnualRateBasisPoints, string? PublishedOn, Uri? SourceURL);
    private sealed record Pension(int TaxYearStart, int FullNewWeeklyPence, Uri? SourceURL);
}
