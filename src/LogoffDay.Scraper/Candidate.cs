using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogoffDay.Api;

namespace LogoffDay.Scraper;

public sealed record Candidate(string BlobName, byte[] Json);

public static class CandidateBuilder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Candidate Build(string approvedPath, byte[] approvedJson, CollectedData collected)
    {
        SnapshotContract.ReadSnapshot(approvedPath, approvedJson);
        var snapshot = JsonNode.Parse(approvedJson)!.AsObject();
        var approvedVersion = snapshot["version"]!.GetValue<string>();
        var changes = new List<string>();
        var inflation = collected.Inflation;
        var priorCpi = snapshot["observedCPI"]!;
        var newPeriod = (inflation.PeriodYear, inflation.PeriodMonth);
        var oldPeriod = (priorCpi["periodYear"]!.GetValue<int>(), priorCpi["periodMonth"]!.GetValue<int>());
        var priorCpiDate = PublicationDate(priorCpi);
        if (newPeriod.CompareTo(oldPeriod) < 0 || inflation.PublishedOn < priorCpiDate)
        {
            throw new InvalidDataException("ONS CPI is older than the approved observation.");
        }
        if (newPeriod != oldPeriod || inflation.PublishedOn != priorCpiDate ||
            inflation.AnnualRateBasisPoints != priorCpi["annualRateBasisPoints"]!.GetValue<int>())
        {
            snapshot["observedCPI"] = JsonSerializer.SerializeToNode(new
            {
                inflation.AnnualRateBasisPoints, inflation.PeriodYear, inflation.PeriodMonth,
                inflation.PublishedOn, seriesID = inflation.SeriesId, sourceURL = inflation.SourceUrl
            }, Json);
            changes.Add("observedCPI");
        }

        var bank = collected.BankRate;
        var priorBank = snapshot["observedBankRate"];
        var priorBankDate = priorBank is null ? DateOnly.MinValue : PublicationDate(priorBank);
        if (priorBank is not null && bank.PublishedOn < priorBankDate
            && bank.AnnualRateBasisPoints != priorBank["annualRateBasisPoints"]!.GetValue<int>())
        {
            throw new InvalidDataException("Bank Rate is older than and conflicts with the approved observation.");
        }
        if (priorBank is null || (bank.PublishedOn >= priorBankDate
            && (bank.PublishedOn != priorBankDate
                || bank.AnnualRateBasisPoints != priorBank["annualRateBasisPoints"]!.GetValue<int>())))
        {
            snapshot["observedBankRate"] = JsonSerializer.SerializeToNode(new
            {
                bank.AnnualRateBasisPoints, bank.PublishedOn, sourceURL = bank.SourceUrl
            }, Json);
            changes.Add("observedBankRate");
        }

        var current = collected.PensionRates.FirstOrDefault();
        var priorPension = snapshot["statePensionReference"];
        if (current is { Proposed: false } && (priorPension is null
            || current.TaxYearStart > priorPension["taxYearStart"]!.GetValue<int>()
            || (current.TaxYearStart == priorPension["taxYearStart"]!.GetValue<int>()
                && current.FullNewWeeklyPence != priorPension["fullNewWeeklyPence"]!.GetValue<int>())))
        {
            snapshot["statePensionReference"] = JsonSerializer.SerializeToNode(new
            {
                current.TaxYearStart, current.FullNewWeeklyPence, sourceURL = current.SourceUrl
            }, Json);
            changes.Add("statePensionReference");
        }

        var bundle = new
        {
            candidateSchemaVersion = 1,
            approvedVersion,
            requiresReview = true,
            changedPlanningFields = changes,
            planningSnapshot = snapshot,
            collected.Inflation,
            collected.BankRate,
            collected.PensionRates,
            collected.ReviewEvidence,
            collected.UnavailableOptionalSources
        };
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(bundle, Json)));
        if (changes.Count > 0)
        {
            var version = $"uk-planning-candidate-{fingerprint[..16]}";
            snapshot["version"] = version;
            SnapshotContract.ReadSnapshot($"snapshots/{version}.json", JsonSerializer.SerializeToUtf8Bytes(snapshot, Json));
        }
        return new($"candidates/{fingerprint}.json", JsonSerializer.SerializeToUtf8Bytes(bundle, Json));
    }

    private static DateOnly PublicationDate(JsonNode observation) => DateOnly.ParseExact(
        observation["publishedOn"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
