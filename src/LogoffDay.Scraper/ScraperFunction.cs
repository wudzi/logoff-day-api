using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using LogoffDay.Api;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace LogoffDay.Scraper;

public sealed class ScraperFunction(ScraperStorage storage, PublicSources sources, ILogger<ScraperFunction> logger)
{
    [Function("StagePlanningData")]
    [FixedDelayRetry(2, "00:03:00")]
    public async Task RunAsync([TimerTrigger("0 15 13 * * *", RunOnStartup = false)] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var approved = await storage.ReadApprovedAsync(cancellationToken);
        var collected = await sources.CollectAsync(today, cancellationToken);
        var candidate = CandidateBuilder.Build(approved.Path, approved.Json, collected);
        if (await storage.StageAsync(candidate, cancellationToken))
        {
            logger.LogInformation("Staged {Candidate} for financial review.", candidate.BlobName);
        }
        else
        {
            logger.LogInformation("Candidate {Candidate} was already staged.", candidate.BlobName);
        }
    }
}

public sealed class ScraperStorage(BlobContainerClient approved, BlobContainerClient candidates)
{
    public async Task<(string Path, byte[] Json)> ReadApprovedAsync(CancellationToken cancellationToken)
    {
        byte[]? signed = null;
        try
        {
            signed = await DownloadAsync(approved.GetBlobClient("current-v2.json"), 1024, cancellationToken);
        }
        catch (RequestFailedException error) when (error.ErrorCode == "BlobNotFound")
        {
            // Bootstrap from the legacy data only while no v2 snapshot has been published.
        }

        if (signed is not null)
        {
            var (financialPath, _) = SnapshotContract.ReadSignedPointer(signed);
            return (financialPath, await DownloadAsync(approved.GetBlobClient(financialPath), 128 * 1024, cancellationToken));
        }

        var pointer = await DownloadAsync(approved.GetBlobClient("current.json"), 1024, cancellationToken);
        var path = SnapshotContract.ReadPointer(pointer);
        return (path, await DownloadAsync(approved.GetBlobClient(path), 128 * 1024, cancellationToken));
    }

    public async Task<bool> StageAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        await StageBlobAsync(candidate.SnapshotBlobName, candidate.SnapshotJson, cancellationToken);
        return await StageBlobAsync(candidate.BlobName, candidate.Json, cancellationToken);
    }

    private async Task<bool> StageBlobAsync(string name, byte[] json, CancellationToken cancellationToken)
    {
        try
        {
            await candidates.GetBlobClient(name).UploadAsync(BinaryData.FromBytes(json),
                new BlobUploadOptions
                {
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                    HttpHeaders = new BlobHttpHeaders { ContentType = "application/json; charset=utf-8" }
                }, cancellationToken);
            return true;
        }
        catch (RequestFailedException error) when (error.ErrorCode is "BlobAlreadyExists" or "ConditionNotMet")
        {
            return false;
        }
    }

    private static async Task<byte[]> DownloadAsync(BlobClient blob, int limit, CancellationToken cancellationToken)
    {
        var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
        await using var stream = download.Value.Content;
        var size = download.Value.Details.ContentLength;
        if (size <= 0 || size > limit) throw new InvalidDataException("Approved planning file exceeds the permitted size.");
        var result = new byte[(int)size];
        await stream.ReadExactlyAsync(result, cancellationToken);
        return result;
    }
}
