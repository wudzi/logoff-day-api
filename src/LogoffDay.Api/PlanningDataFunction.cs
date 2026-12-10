using System.Net;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace LogoffDay.Api;

public sealed class PlanningDataFunction(SnapshotStore store, ILogger<PlanningDataFunction> logger)
{
    [Function("PlanningData")]
    public Task<HttpResponseData> GetAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "v1/planning-data")] HttpRequestData request,
        CancellationToken cancellationToken) => RespondAsync(request, cancellationToken, financial: false);

    [Function("FinancialSnapshot")]
    public Task<HttpResponseData> GetFinancialSnapshotAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "v2/planning-data")] HttpRequestData request,
        CancellationToken cancellationToken) => RespondAsync(request, cancellationToken, financial: true);

    private async Task<HttpResponseData> RespondAsync(HttpRequestData request, CancellationToken cancellationToken, bool financial)
    {
        PlanningSnapshot snapshot;
        try
        {
            snapshot = await store.ReadAsync(cancellationToken, financial);
        }
        catch (Exception exception) when (exception is RequestFailedException or AuthenticationFailedException or InvalidDataException
                                          or JsonException or IOException or KeyNotFoundException or InvalidOperationException or OverflowException or FormatException)
        {
            logger.LogWarning("Planning snapshot unavailable ({ErrorType}).", exception.GetType().Name);
            var unavailable = request.CreateResponse(HttpStatusCode.ServiceUnavailable);
            unavailable.Headers.Add("Cache-Control", "no-store");
            unavailable.Headers.Add("Retry-After", "60");
            await unavailable.WriteStringAsync("Planning data is temporarily unavailable.", cancellationToken);
            return unavailable;
        }

        var matches = request.Headers.TryGetValues("If-None-Match", out var tags) && snapshot.Matches(tags);
        var response = request.CreateResponse(matches ? HttpStatusCode.NotModified : HttpStatusCode.OK);
        response.Headers.Add("Cache-Control", "public, max-age=300");
        response.Headers.Add("ETag", snapshot.ETag);
        if (!matches)
        {
            if (snapshot.Signature is { } signature) response.Headers.Add("X-LogoffDay-Signature", signature);
            response.Headers.Add("Content-Type", "application/json; charset=utf-8");
            await response.Body.WriteAsync(snapshot.Bytes, cancellationToken);
        }

        return response;
    }
}
