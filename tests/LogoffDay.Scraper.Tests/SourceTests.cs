using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogoffDay.Scraper;
using Xunit;

namespace LogoffDay.Scraper.Tests;

public sealed class SourceTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);
    private const string Snapshot = "snapshots/uk-financial-2026-12-v1.json";
    private static byte[] Approved => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "samples", Snapshot));

    [Fact]
    public void ReadsLatestCpiMonthWithItsOwnPublicationDate()
    {
        const string json = """
            {
              "description": {"cdid":"D7G7","datasetId":"MM23","releaseDate":"2026-11-30"},
              "months": [
                {"date":"2026 OCT","value":"3.6","updateDate":"2026-11-18T00:00:00Z"},
                {"date":"2026 SEP","value":"2.9","updateDate":"2026-10-21T00:00:00Z"}
              ]
            }
            """;
        var data = PublicSources.ParseInflation(json, Today);
        Assert.Equal(360, data.AnnualRateBasisPoints);
        Assert.Equal(10, data.PeriodMonth);
        Assert.Equal(new DateOnly(2026, 11, 18), data.PublishedOn);
        Assert.Throws<InvalidDataException>(() => PublicSources.ParseInflation(json.Replace("D7G7", "WRONG"), Today));
        Assert.Throws<InvalidDataException>(() => PublicSources.ParseInflation(json, new DateOnly(2026, 11, 17)));
    }

    [Fact]
    public void BankRateUsesTheLastActualRateChange()
    {
        var data = PublicSources.ParseBankRate("""
            <table><tr><th>Date Changed</th><th>Rate</th></tr>
            <tr><td>18 Dec 25</td><td>3.75</td></tr>
            <tr><td>05 Nov 26</td><td>4.00</td></tr></table>
            """, Today);
        Assert.Equal(400, data.AnnualRateBasisPoints);
        Assert.Equal(new DateOnly(2026, 11, 5), data.PublishedOn);
    }

    [Fact]
    public void PensionRateMatchesTaxYearColumnAndNewPensionTable()
    {
        const string html = """
            <table><tr><th>Old State Pension</th><th>Rates 2027 to 2028</th></tr>
            <tr><td>Full rate</td><td>192.10</td></tr></table>
            <table><tr><th>New State Pension</th><th>Rates 2026/27</th><th>Rates 2027 to 2028 (£ or %)</th></tr>
            <tr><td>Full rate</td><td>241.30</td><td>250.70</td></tr></table>
            """;
        Assert.Equal(24130, PublicSources.ParsePensionRate(html, 2026, false, "https://www.gov.uk/").FullNewWeeklyPence);
        Assert.Equal(25070, PublicSources.ParsePensionRate(html, 2027, true, "https://www.gov.uk/").FullNewWeeklyPence);
        Assert.Throws<InvalidDataException>(() => PublicSources.ParsePensionRate(html, 2028, true, "https://www.gov.uk/"));
    }

    [Fact]
    public void CandidatePreservesAssumptionsAndKeepsProposedRatesForReview()
    {
        var collected = Example() with
        {
            Inflation = Example().Inflation with { AnnualRateBasisPoints = 350, PeriodMonth = 11, PublishedOn = Today }
        };
        var first = CandidateBuilder.Build(Snapshot, Approved, collected);
        var replay = CandidateBuilder.Build(Snapshot, Approved, collected);
        Assert.Equal(first.BlobName, replay.BlobName);
        Assert.Equal(first.Json, replay.Json);

        using var json = JsonDocument.Parse(first.Json);
        var data = json.RootElement;
        var snapshot = data.GetProperty("snapshot").GetProperty("planningData");
        Assert.True(data.GetProperty("requiresReview").GetBoolean());
        Assert.Equal(250, snapshot.GetProperty("planningDefaults").GetProperty("annualInflationBasisPoints").GetInt32());
        Assert.Equal(350, snapshot.GetProperty("observedCPI").GetProperty("annualRateBasisPoints").GetInt32());
        Assert.Equal(24130, snapshot.GetProperty("statePensionReference").GetProperty("fullNewWeeklyPence").GetInt32());
        Assert.Equal(25070, data.GetProperty("pensionRates")[1].GetProperty("fullNewWeeklyPence").GetInt32());
        Assert.Equal("observedCPI", data.GetProperty("changedPlanningFields")[0].GetString());
    }

    [Fact]
    public void RejectsObservationsThatConflictWithNewerApprovedData()
    {
        var collected = Example();
        Assert.Throws<InvalidDataException>(() => CandidateBuilder.Build(Snapshot, Approved,
            collected with { Inflation = collected.Inflation with { PeriodMonth = 9 } }));
        Assert.Throws<InvalidDataException>(() => CandidateBuilder.Build(Snapshot, Approved,
            collected with { BankRate = collected.BankRate with { AnnualRateBasisPoints = 375, PublishedOn = new(2025, 12, 18) } }));
    }

    [Fact]
    public void BuildsFinancialRulesDirectlyFromOfficialSourceExtracts()
    {
        const string path = "snapshots/uk-financial-2026-12-v1.json";
        var baseline = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "samples", path));
        var example = Example();
        var candidate = CandidateBuilder.Build(path, baseline, example);
        var original = JsonNode.Parse(baseline)!;
        var actual = JsonNode.Parse(candidate.SnapshotJson)!;
        Assert.True(JsonNode.DeepEquals(original, actual));
        Assert.Null(JsonNode.Parse(candidate.Json)!["changedRuleYear"]);

        var row = example.ReviewEvidence.Single(item => item.Key == "national-insurance-2026")
            .Tables.Single(table => table[0].Contains("Balance of earnings above upper earnings limit"))
            .Single(row => row[0] == "A");
        row[2] = "9%";
        var updated = CandidateBuilder.Build(path, baseline, example);
        using var review = JsonDocument.Parse(updated.Json);
        using var snapshot = JsonDocument.Parse(updated.SnapshotJson);
        Assert.Equal(2026, review.RootElement.GetProperty("changedRuleYear").GetInt32());
        Assert.Equal(2, snapshot.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(900, snapshot.RootElement.GetProperty("financialRules")[0]
            .GetProperty("monthlyNationalInsurance").GetProperty("mainRateBasisPoints").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(updated.SnapshotJson)),
            review.RootElement.GetProperty("snapshotSha256").GetString());
        row[2] = "missing";
        Assert.Throws<InvalidDataException>(() => CandidateBuilder.Build(path, baseline, example));
    }

    private static CollectedData Example() => new(
        new(360, 2026, 10, new(2026, 11, 18), "D7G7", "https://www.ons.gov.uk/"),
        new(400, new(2026, 11, 5), "https://www.bankofengland.co.uk/"),
        [new(2026, 24130, false, "https://www.gov.uk/"), new(2027, 25070, true, "https://www.gov.uk/")],
        JsonSerializer.Deserialize<Evidence[]>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "uk-rules-source-extracts.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
        [], 2026);
}
