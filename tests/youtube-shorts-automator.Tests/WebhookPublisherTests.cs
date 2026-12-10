// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using YouTubeShortsAutomator.Integration;

namespace YouTubeShortAutomator.Tests;

public class WebhookPublisherTests
{
    private const string Secret = "test-webhook-secret";
    private const string WebhookUrl = "https://receiver.example.test/hook";

    [Fact]
    public async Task PublishEventAsync_WithSecret_SignsTimestampAndBodyWithHmacSha256()
    {
        var handler = new CapturingHandler();
        var publisher = CreatePublisher(handler, Secret);

        var success = await publisher.PublishEventAsync("upload.success", new TestEvent("abc"), WebhookUrl);

        success.Should().BeTrue();
        handler.Headers.Should().ContainKey("X-Webhook-Signature");
        handler.Headers.Should().ContainKey("X-Webhook-Timestamp");

        var timestamp = handler.Headers["X-Webhook-Timestamp"];
        var expectedMac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(Secret),
            Encoding.UTF8.GetBytes($"{timestamp}.{handler.Body}"));
        var expectedSignature = "sha256=" + Convert.ToHexStringLower(expectedMac);

        handler.Headers["X-Webhook-Signature"].Should().Be(expectedSignature);
    }

    [Fact]
    public async Task PublishEventAsync_WithSecret_SendsCurrentUnixTimestamp()
    {
        var handler = new CapturingHandler();
        var publisher = CreatePublisher(handler, Secret);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await publisher.PublishEventAsync("upload.success", new TestEvent("abc"), WebhookUrl);

        var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sent = long.Parse(handler.Headers["X-Webhook-Timestamp"], CultureInfo.InvariantCulture);
        sent.Should().BeInRange(before, after);
    }

    [Fact]
    public async Task PublishEventAsync_WithoutSecret_OmitsSignatureAndTimestampHeaders()
    {
        var handler = new CapturingHandler();
        var publisher = CreatePublisher(handler, secret: null);

        var success = await publisher.PublishEventAsync("upload.success", new TestEvent("abc"), WebhookUrl);

        success.Should().BeTrue();
        handler.Headers.Should().NotContainKey("X-Webhook-Signature");
        handler.Headers.Should().NotContainKey("X-Webhook-Timestamp");
        handler.Headers.Should().ContainKey("X-Webhook-Event");
    }

    private static WebhookPublisher CreatePublisher(HttpMessageHandler handler, string? secret)
    {
        var httpClientFactory = new Mock<YouTubeShortsAutomator.Integration.IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateWebhookClient()).Returns(() => new HttpClient(handler));

        var settings = new Dictionary<string, string?>();
        if (secret is not null)
        {
            settings["Webhook:Secret"] = secret;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        return new WebhookPublisher(httpClientFactory.Object, NullLogger<WebhookPublisher>.Instance, configuration);
    }

    private sealed record TestEvent(string Value);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);

            foreach (var header in request.Headers)
            {
                Headers[header.Key] = string.Join(",", header.Value);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
