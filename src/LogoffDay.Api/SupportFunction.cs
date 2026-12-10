using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.Communication.Email;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace LogoffDay.Api;

public sealed class SupportFunction(SupportEmail mail, ILogger<SupportFunction> logger)
{
    private const int MaxRequestBytes = 20 * 1024;
    private const string Website = "https://logoffday.app";

    [Function("Support")]
    public async Task<HttpResponseData> PostAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "v1/support")] HttpRequestData request,
        CancellationToken cancellationToken)
    {
        HttpResponseData Response(HttpStatusCode status)
        {
            var response = request.CreateResponse(status);
            response.Headers.Add("Cache-Control", "no-store");
            return response;
        }

        if (!request.Headers.TryGetValues("Origin", out var origins) || !origins.SequenceEqual([Website]))
            return Response(HttpStatusCode.Forbidden);

        if (!request.Headers.TryGetValues("Content-Type", out var contentTypes) ||
            !contentTypes.Any(value => string.Equals(value.Split(';', 2)[0].Trim(), "application/json",
                StringComparison.OrdinalIgnoreCase)))
            return Response(HttpStatusCode.UnsupportedMediaType);

        var body = new byte[MaxRequestBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(body, body.Length, false, cancellationToken);
        if (length > MaxRequestBytes)
            return Response(HttpStatusCode.RequestEntityTooLarge);

        SupportQuestion? question;
        try
        {
            question = JsonSerializer.Deserialize<SupportQuestion>(body.AsSpan(0, length));
        }
        catch (JsonException)
        {
            return Response(HttpStatusCode.BadRequest);
        }

        if (question is null || !string.IsNullOrEmpty(question.Website))
            return Response(HttpStatusCode.BadRequest);

        var email = question.Email?.Trim();
        var message = question.Message?.Trim();
        if (email is not { Length: > 0 and <= 254 } || message is not { Length: > 0 and <= 2500 } ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email ||
            email.Any(char.IsControl))
            return Response(HttpStatusCode.BadRequest);

        if (!mail.IsConfigured)
            return Response(HttpStatusCode.ServiceUnavailable);
        if (!mail.TryReserve())
        {
            var busy = Response(HttpStatusCode.TooManyRequests);
            busy.Headers.Add("Retry-After", "60");
            return busy;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            if (await mail.SendAsync(email, message, timeout.Token))
                return Response(HttpStatusCode.NoContent);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is RequestFailedException or OperationCanceledException or HttpRequestException)
        {
            logger.LogWarning("Support mail was not accepted ({ErrorType}).", exception.GetType().Name);
        }

        return Response(HttpStatusCode.ServiceUnavailable);
    }

    private sealed record SupportQuestion(
        [property: JsonPropertyName("email")] string? Email,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("website")] string? Website);
}

public sealed class SupportEmail(EmailClient? client, string? sender)
{
    private const string Recipient = "support@logoffday.app";
    private readonly Queue<DateTimeOffset> attempts = new();

    public bool IsConfigured => client is not null && !string.IsNullOrWhiteSpace(sender);

    internal bool TryReserve()
    {
        lock (attempts)
        {
            var now = DateTimeOffset.UtcNow;
            while (attempts.TryPeek(out var oldest) && oldest <= now.AddHours(-1))
                attempts.Dequeue();
            if (attempts.Count >= 10 || attempts.Count(attempt => attempt > now.AddMinutes(-1)) >= 3)
                return false;
            attempts.Enqueue(now);
            return true;
        }
    }

    internal async Task<bool> SendAsync(string email, string message, CancellationToken cancellationToken)
    {
        var mail = new EmailMessage(sender, Recipient, new EmailContent("Logoff Day support question")
        {
            PlainText = message
        });
        mail.ReplyTo.Add(new EmailAddress(email));
        var operation = await client!.SendAsync(WaitUntil.Completed, mail, cancellationToken);
        return operation.Value.Status == EmailSendStatus.Succeeded;
    }
}
