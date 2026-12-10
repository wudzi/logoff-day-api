using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LogoffDay.Api;

public sealed record PlanningSnapshot(byte[] Bytes, string ETag)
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

    private sealed record Pointer(string? Snapshot);
    private sealed record Snapshot(int SchemaVersion, string? Version, Defaults? PlanningDefaults, Cpi? ObservedCPI,
        BankRate? ObservedBankRate, Pension? StatePensionReference);
    private sealed record Defaults([property: JsonRequired] int AnnualInflationBasisPoints);
    private sealed record Cpi([property: JsonRequired] int AnnualRateBasisPoints, int PeriodYear, int PeriodMonth, string? PublishedOn,
        string? SeriesID, Uri? SourceURL);
    private sealed record BankRate([property: JsonRequired] int AnnualRateBasisPoints, string? PublishedOn, Uri? SourceURL);
    private sealed record Pension(int TaxYearStart, int FullNewWeeklyPence, Uri? SourceURL);
}
