using System.Net;
using System.Text;
using Azure;
using Azure.Communication.Email;
using LogoffDay.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LogoffDay.Api.Tests;

public class SupportFunctionTests
{
    [Fact]
    public async Task SendsOnePlainTextMessageToTheSupportInboxWithTheUsersReplyAddress()
    {
        var client = new MailClient();
        var function = Create(client);
        var response = await function.PostAsync(Request("""
            {"email":"customer@example.org","message":"How can I restore my plan?","to":"elsewhere@example.org"}
            """), CancellationToken.None);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var mail = Assert.Single(client.Messages);
        Assert.Equal("support@logoffday.app", Assert.Single(mail.Recipients.To).Address);
        Assert.Equal("customer@example.org", Assert.Single(mail.ReplyTo).Address);
        Assert.Equal("How can I restore my plan?", mail.Content.PlainText);
        Assert.Null(mail.Content.Html);
    }

    [Theory]
    [InlineData("""{"email":"customer@example.org","message":"Hi"}""", "https://example.org", HttpStatusCode.Forbidden)]
    [InlineData("""{"email":"customer@example.org","message":"Hi","website":"spam"}""", "https://logoffday.app", HttpStatusCode.BadRequest)]
    [InlineData("""{"email":"bad","message":"Hi"}""", "https://logoffday.app", HttpStatusCode.BadRequest)]
    [InlineData("""{"email":"customer@example.org","message":" "}""", "https://logoffday.app", HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidSubmissionsBeforeSending(string json, string origin, HttpStatusCode expected)
    {
        var client = new MailClient();
        var response = await Create(client).PostAsync(Request(json, origin), CancellationToken.None);
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(client.Messages);
    }

    [Fact]
    public async Task CapsBodySizeAndRejectsUnconfiguredDelivery()
    {
        var client = new MailClient();
        var tooLarge = await Create(client).PostAsync(Request(new string('x', 21_000)), CancellationToken.None);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Empty(client.Messages);
        var missing = await Create(null).PostAsync(Request("""
            {"email":"customer@example.org","message":"Question"}
            """), CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
    }

    private static SupportFunction Create(EmailClient? client) =>
        new(new SupportEmail(client, "sender@example.org"), NullLogger<SupportFunction>.Instance);

    private static SnapshotContractTests.Request Request(string json, string origin = "https://logoffday.app")
    {
        var request = new SnapshotContractTests.Request(new MemoryStream(Encoding.UTF8.GetBytes(json)),
            "POST", "/v1/support");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Content-Type", "application/json");
        return request;
    }

    private sealed class MailClient : EmailClient
    {
        public List<EmailMessage> Messages { get; } = [];

        public override Task<EmailSendOperation> SendAsync(WaitUntil wait, EmailMessage message,
            CancellationToken cancellationToken = default)
        {
            Messages.Add(message);
            return Task.FromResult<EmailSendOperation>(new SentOperation());
        }
    }

    private sealed class SentOperation : EmailSendOperation
    {
        public override EmailSendResult Value => EmailModelFactory.EmailSendResult("test",
            EmailSendStatus.Succeeded);
    }
}
