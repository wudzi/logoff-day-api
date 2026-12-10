using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using LogoffDay.Api;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LogoffDay.Api.Tests;

public class SnapshotContractTests
{
    private static readonly string SampleRoot = Path.Combine(AppContext.BaseDirectory, "samples");
    private const string VersionedPath = "snapshots/uk-financial-2026-12-v1.json";

    [Fact]
    public async Task ReturnsApprovedCombinedBytesAndSignatureAndHonoursConditionalRequests()
    {
        var payload = File.ReadAllBytes(Path.Combine(SampleRoot, VersionedPath));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signature = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        var pointer = JsonSerializer.SerializeToUtf8Bytes(new { snapshot = VersionedPath, signature });
        var blobs = new Dictionary<string, byte[]> { ["current.json"] = pointer, [VersionedPath] = payload };
        var function = new PlanningDataFunction(new SnapshotStore(new SampleContainer(blobs)),
            NullLogger<PlanningDataFunction>.Instance);

        var response = await function.GetAsync(new Request(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload, ((MemoryStream)response.Body).ToArray());
        Assert.Equal(signature, response.Headers.GetValues("X-LogoffDay-Signature").Single());
        Assert.Equal("application/json; charset=utf-8", response.Headers.GetValues("Content-Type").Single());
        var etag = response.Headers.GetValues("ETag").Single();

        var request = new Request();
        request.Headers.Add("If-None-Match", "\"older\", W/" + etag);
        var unchanged = await function.GetAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal(0, unchanged.Body.Length);
        Assert.Equal(etag, unchanged.Headers.GetValues("ETag").Single());

        var corrupt = JsonNode.Parse(payload)!;
        corrupt["financialRules"]![0]!.AsObject().Remove("pensions");
        blobs[VersionedPath] = JsonSerializer.SerializeToUtf8Bytes(corrupt);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await function.GetAsync(new Request(), CancellationToken.None)).StatusCode);

        blobs["current.json"] = JsonSerializer.SerializeToUtf8Bytes(new { snapshot = VersionedPath });
        blobs[VersionedPath] = payload;
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await function.GetAsync(new Request(), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task ReturnsUnavailableWhenThePointerIsMissingOrInvalid()
    {
        foreach (var blobs in new[]
        {
            new Dictionary<string, byte[]>(),
            new Dictionary<string, byte[]> { ["current.json"] = "{\"snapshot\":\"../secret.json\"}"u8.ToArray() }
        })
        {
            var function = new PlanningDataFunction(new SnapshotStore(new SampleContainer(blobs)),
                NullLogger<PlanningDataFunction>.Instance);
            var response = await function.GetAsync(new Request(), CancellationToken.None);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
        }
    }

    [Theory]
    [InlineData("snapshots/../private.json")]
    [InlineData("current.json")]
    [InlineData("https://example.com/snapshots/any.json")]
    public void RejectsPointersOutsideTheSnapshotNamingContract(string path)
    {
        var pointer = JsonSerializer.SerializeToUtf8Bytes(new
        {
            snapshot = path,
            signature = Convert.ToBase64String(new byte[8])
        });
        Assert.Throws<InvalidDataException>(() => SnapshotContract.ReadSignedPointer(pointer));
    }

    [Fact]
    public void RejectsWrongSchemaMismatchedVersionsAndMissingFinancialFields()
    {
        var json = JsonNode.Parse(File.ReadAllBytes(Path.Combine(SampleRoot, VersionedPath)))!.AsObject();
        byte[] Bytes() => JsonSerializer.SerializeToUtf8Bytes(json);

        Assert.Throws<InvalidDataException>(() => SnapshotContract.ValidateSnapshot("snapshots/other.json", Bytes()));
        json["schemaVersion"] = 1;
        Assert.Throws<InvalidDataException>(() => SnapshotContract.ValidateSnapshot(VersionedPath, Bytes()));
        json["schemaVersion"] = 2;

        var planning = json["planningData"]!.AsObject();
        planning["schemaVersion"] = 2;
        Assert.Throws<InvalidDataException>(() => SnapshotContract.ValidateSnapshot(VersionedPath, Bytes()));
        planning["schemaVersion"] = 1;
        planning["planningDefaults"]!.AsObject().Remove("annualInflationBasisPoints");
        Assert.Throws<JsonException>(() => SnapshotContract.ValidateSnapshot(VersionedPath, Bytes()));
    }

    private sealed class SampleContainer(Dictionary<string, byte[]> blobs) : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) =>
            new SampleBlob(blobs.GetValueOrDefault(blobName));
    }

    private sealed class SampleBlob(byte[]? bytes) : BlobClient
    {
        public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(
            BlobDownloadOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (bytes is null)
            {
                throw new RequestFailedException(404, "Sample blob not found.");
            }

            var details = BlobsModelFactory.BlobDownloadDetails(contentLength: bytes.Length);
            var value = BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(bytes), details);
            return Task.FromResult(Response.FromValue(value, null!));
        }
    }

    private sealed class Context : FunctionContext
    {
        public override string InvocationId => "test-invocation";
        public override string FunctionId => "PlanningData";
        public override TraceContext TraceContext => throw new NotSupportedException();
        public override BindingContext BindingContext => throw new NotSupportedException();
        public override RetryContext RetryContext => throw new NotSupportedException();
        public override IServiceProvider InstanceServices { get; set; } = null!;
        public override FunctionDefinition FunctionDefinition => throw new NotSupportedException();
        public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();
        public override IInvocationFeatures Features => throw new NotSupportedException();
    }

    internal sealed class Request(Stream? body = null, string method = "GET", string path = "/v1/planning-data") : HttpRequestData(new Context())
    {
        public override Stream Body => body ?? Stream.Null;
        public override HttpHeadersCollection Headers { get; } = new();
        public override IReadOnlyCollection<IHttpCookie> Cookies => [];
        public override Uri Url => new("https://example.com" + path);
        public override IEnumerable<System.Security.Claims.ClaimsIdentity> Identities => [];
        public override string Method => method;
        public override HttpResponseData CreateResponse() => new Result(FunctionContext);
    }

    private sealed class Result(FunctionContext context) : HttpResponseData(context)
    {
        public override HttpStatusCode StatusCode { get; set; }
        public override HttpHeadersCollection Headers { get; set; } = new();
        public override Stream Body { get; set; } = new MemoryStream();
        public override HttpCookies Cookies => throw new NotSupportedException();
    }
}
