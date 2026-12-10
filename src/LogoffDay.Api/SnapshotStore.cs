using System.Security.Cryptography;
using Azure.Storage.Blobs;

namespace LogoffDay.Api;

public sealed class SnapshotStore(BlobContainerClient? container)
{
    public async Task<PlanningSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        if (container is null)
        {
            throw new InvalidDataException("Planning data storage is not configured.");
        }

        var pointer = await ReadBlobAsync(container.GetBlobClient(SnapshotContract.ApprovedPointerBlob), 1024, cancellationToken);
        var (path, signature) = SnapshotContract.ReadSignedPointer(pointer);
        var bytes = await ReadBlobAsync(container.GetBlobClient(path), 128 * 1024, cancellationToken);
        SnapshotContract.ValidateSnapshot(path, bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new PlanningSnapshot(bytes, $"\"{hash}\"", signature);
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
