// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using YouTubeShortsAutomator.Middleware;

namespace YouTubeShortAutomator.Tests;

public class ApiKeyValidationMiddlewareTests
{
    private const string ConfiguredKey = "test-api-key-0123456789";

    [Fact]
    public async Task InvokeAsync_WithCorrectKey_CallsNextDelegate()
    {
        var (nextCalled, _) = await InvokeAsync(ConfiguredKey);

        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task InvokeAsync_WithKeyDifferingOnlyInLastCharacter_Returns401()
    {
        var wrongKey = ConfiguredKey[..^1] + "8";

        var (nextCalled, statusCode) = await InvokeAsync(wrongKey);

        nextCalled.Should().BeFalse();
        statusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithLongerKey_Returns401()
    {
        var longerKey = ConfiguredKey + "x";

        var (nextCalled, statusCode) = await InvokeAsync(longerKey);

        nextCalled.Should().BeFalse();
        statusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithShorterKey_Returns401()
    {
        var shorterKey = ConfiguredKey[..^1];

        var (nextCalled, statusCode) = await InvokeAsync(shorterKey);

        nextCalled.Should().BeFalse();
        statusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithEmptyKey_Returns401()
    {
        var (nextCalled, statusCode) = await InvokeAsync(string.Empty);

        nextCalled.Should().BeFalse();
        statusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    private static async Task<(bool NextCalled, int StatusCode)> InvokeAsync(string apiKey)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiSettings:ApiKey"] = ConfiguredKey
            })
            .Build();

        var nextCalled = false;
        var middleware = new ApiKeyValidationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<ApiKeyValidationMiddleware>.Instance,
            configuration);

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/videos";
        context.Request.Headers["X-API-Key"] = apiKey;
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        return (nextCalled, context.Response.StatusCode);
    }
}
