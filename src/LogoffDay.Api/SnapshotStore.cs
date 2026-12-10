using Azure.Storage.Blobs;

namespace LogoffDay.Api;

public sealed class SnapshotStore(BlobContainerClient? container)
{
    public async Task<PlanningSnapshot> ReadAsync(CancellationToken cancellationToken, bool financial = false)
    {
        if (container is null)
        {
            throw new InvalidDataException("Planning data storage is not configured.");
        }

        if (financial)
        {
            var signed = await ReadBlobAsync(container.GetBlobClient("current-v2.json"), 1024, cancellationToken);
            var (path, signature) = SnapshotContract.ReadSignedPointer(signed);
            var snapshot = await ReadBlobAsync(container.GetBlobClient(path), 128 * 1024, cancellationToken);
            return SnapshotContract.ReadFinancialSnapshot(path, snapshot, signature);
        }

        var pointer = await ReadBlobAsync(container.GetBlobClient("current.json"), 1024, cancellationToken);
        var blob = SnapshotContract.ReadPointer(pointer);
        var bytes = await ReadBlobAsync(container.GetBlobClient(blob), 128 * 1024, cancellationToken);
        return SnapshotContract.ReadSnapshot(blob, bytes);
    }

    private static async Task<byte[]> ReadBlobAsync(BlobClient blob, int limit, CancellationToken cancellationToken)
    {
        var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
        await using var stream = download.Value.Content;
        var length = download.Value.Details.ContentLength;
        if (length is <= 0 || length > limit)
        {
            throw new InvalidDataException("The planning data file size is outside the allowed range.");
        }

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return bytes;
    }
}
