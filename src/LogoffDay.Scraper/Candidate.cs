using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogoffDay.Api;

namespace LogoffDay.Scraper;

public sealed record Candidate(string BlobName, byte[] Json, string SnapshotBlobName, byte[] SnapshotJson);

public static class CandidateBuilder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Candidate Build(string approvedPath, byte[] approvedJson, CollectedData collected)
    {
        var previous = JsonNode.Parse(approvedJson)!.AsObject();
        var legacy = previous["schemaVersion"]!.GetValue<int>() == 1;
        if (legacy)
        {
            SnapshotContract.ReadSnapshot(approvedPath, approvedJson);
            using var seed = typeof(CandidateBuilder).Assembly.GetManifestResourceStream("FinancialSnapshotSeed.json")!;
            var baseline = JsonNode.Parse(seed)!.AsObject();
            baseline["planningData"] = previous;
            previous = baseline;
        }
        else
        {
            SnapshotContract.ReadFinancialSnapshot(approvedPath, approvedJson);
        }

        var approvedVersion = previous["version"]!.GetValue<string>();
        var combined = previous.DeepClone().AsObject();
        var snapshot = combined["planningData"]!.AsObject();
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

        var ruleYears = combined["financialRules"]!.AsArray();
        int? changedRuleYear = null;
        if (collected.ActiveTaxYear is { } year)
        {
            var latest = ruleYears[^1]!;
            int lastYear = latest["taxYearStart"]!.GetValue<int>();
            if (year < lastYear || year > lastYear + 1)
                throw new InvalidDataException("Financial rule years must be staged in order.");
            var rules = FinancialRuleSources.Build(year, collected.ReviewEvidence);
            rules["version"] = latest["version"]!.GetValue<string>();
            if (year != lastYear || !JsonNode.DeepEquals(rules, latest))
            {
                var ruleFingerprint = Fingerprint(rules);
                rules["version"] = $"uk-{year}-rules-{ruleFingerprint[..16]}";
                if (year == lastYear) ruleYears[^1] = rules;
                else ruleYears.Add(rules);
                changedRuleYear = year;
            }
        }

        if (changes.Count > 0) snapshot["version"] = $"uk-planning-{Fingerprint(snapshot)[..16]}";
        if (legacy || changes.Count > 0 || changedRuleYear.HasValue)
        {
            combined["revision"] = checked(previous["revision"]!.GetValue<int>() + 1);
            combined["version"] = $"uk-financial-{Fingerprint(combined)[..16]}";
        }

        var version = combined["version"]!.GetValue<string>();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(combined, Json);
        SnapshotContract.ReadFinancialSnapshot($"snapshots/{version}.json", bytes);
        var bundle = new
        {
            candidateSchemaVersion = 2,
            approvedVersion,
            requiresReview = true,
            changedPlanningFields = changes,
            changedRuleYear,
            snapshotSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            snapshot = combined,
            collected.Inflation,
            collected.BankRate,
            collected.PensionRates,
            collected.ReviewEvidence,
            collected.UnavailableOptionalSources
        };
        var reviewBytes = JsonSerializer.SerializeToUtf8Bytes(bundle, Json);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(reviewBytes));
        return new($"candidates/{fingerprint}.json", reviewBytes, $"drafts/{fingerprint}.json", bytes);
    }

    private static string Fingerprint(JsonNode value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    private static DateOnly PublicationDate(JsonNode observation) => DateOnly.ParseExact(
        observation["publishedOn"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
