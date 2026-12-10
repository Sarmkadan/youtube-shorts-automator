// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace YouTubeShortsAutomator.Integration;

/// <summary>
/// Publishes webhook events to configured endpoints
/// Handles retries, signing, and delivery tracking
/// </summary>
public interface IWebhookPublisher
{
    Task<bool> PublishEventAsync<T>(string eventType, T data, string webhookUrl);
    Task<bool> PublishBulkEventsAsync<T>(string eventType, IEnumerable<T> data, IEnumerable<string> webhookUrls);
}

public sealed class WebhookPublisher : IWebhookPublisher
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WebhookPublisher> _logger;
    private readonly byte[]? _signingKey;

    public WebhookPublisher(
        IHttpClientFactory httpClientFactory,
        ILogger<WebhookPublisher> logger,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(configuration);

        _httpClientFactory = httpClientFactory;
        _logger = logger;
        var secret = configuration.GetValue<string>("Webhook:Secret");
        if (string.IsNullOrWhiteSpace(secret))
        {
            _logger.LogWarning("Webhook:Secret is not configured; webhook requests will be sent unsigned.");
        }
        else
        {
            _signingKey = System.Text.Encoding.UTF8.GetBytes(secret);
        }
    }

    public async Task<bool> PublishEventAsync<T>(string eventType, T data, string webhookUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(webhookUrl);

        if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out _))
        {
            throw new ArgumentException("The webhook URL must be a valid absolute URL.", nameof(webhookUrl));
        }

        try
        {
            var payload = new WebhookPayload<T>
            {
                EventType = eventType,
                Data = data,
                Timestamp = DateTime.UtcNow,
                Id = Guid.NewGuid().ToString()
            };

            var client = _httpClientFactory.CreateWebhookClient();
            var json = JsonSerializer.Serialize(payload);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var signature = GenerateSignature(timestamp, json);

            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };

            if (signature is not null)
            {
                request.Headers.Add("X-Webhook-Signature", signature);
                request.Headers.Add("X-Webhook-Timestamp", timestamp);
            }

            request.Headers.Add("X-Webhook-Event", eventType);
            request.Headers.Add("X-Webhook-Id", payload.Id);

            using var response = await client.SendAsync(request);
            var success = response.IsSuccessStatusCode;

            _logger.LogInformation("Webhook event published. EventType: {EventType}, Url: {Url}, Success: {Success}",
                eventType, webhookUrl, success);

            return success;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error publishing webhook event. EventType: {EventType}, Url: {Url}",
                eventType, webhookUrl);
            return false;
        }
    }

    public async Task<bool> PublishBulkEventsAsync<T>(string eventType, IEnumerable<T> data, IEnumerable<string> webhookUrls)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(webhookUrls);

        var tasks = webhookUrls.Select(url =>
            PublishEventAsync(eventType, data, url)
        );

        var results = await Task.WhenAll(tasks);
        return results.All(r => r);
    }

    /// <summary>
    /// Returns "sha256=" + lowercase hex HMAC-SHA256 of "{timestamp}.{payload}" keyed by the configured secret,
    /// or null when no secret is configured.
    /// </summary>
    private string? GenerateSignature(string timestamp, string payload)
    {
        if (_signingKey is null)
        {
            return null;
        }

        var message = System.Text.Encoding.UTF8.GetBytes($"{timestamp}.{payload}");
        var mac = HMACSHA256.HashData(_signingKey, message);
        return $"sha256={Convert.ToHexStringLower(mac)}";
    }
}

public sealed class WebhookPayload<T>
{
    public string EventType { get; set; } = string.Empty;
    public T? Data { get; set; }
    public DateTime Timestamp { get; set; }
    public string Id { get; set; } = string.Empty;
}
