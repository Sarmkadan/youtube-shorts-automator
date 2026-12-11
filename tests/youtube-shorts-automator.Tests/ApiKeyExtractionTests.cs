// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using YouTubeShortsAutomator.Middleware;

namespace YouTubeShortAutomator.Tests;

public class ApiKeyExtractionTests
{
    private const string ConfiguredKey = "test-api-key-0123456789";
    private const string WrongKey = "test-api-key-wrong";
    private const string ProtectedPath = "/api/videos";

    [Fact]
    public async Task InvokeAsync_WithExcludedPathAndNoKey_CallsNextDelegateWithoutValidation()
    {
        var result = await InvokeAsync("/health");

        result.NextCalled.Should().BeTrue();
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WithExcludedPathPrefixAndSubpath_CallsNextDelegateWithoutValidation()
    {
        var result = await InvokeAsync("/swagger/index.html");

        result.NextCalled.Should().BeTrue();
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WithExcludedPathDifferingOnlyInCase_CallsNextDelegateWithoutValidation()
    {
        var result = await InvokeAsync("/HEALTH");

        result.NextCalled.Should().BeTrue();
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WithPathSharingExcludedPrefixWithoutSegmentBoundary_RequiresKey()
    {
        // StartsWithSegments matches whole segments only, so "/healthz" is not "/health".
        var result = await InvokeAsync("/healthz");

        result.NextCalled.Should().BeFalse();
        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithValidKeyInXApiKeyHeader_CallsNextDelegate()
    {
        var result = await InvokeAsync(ProtectedPath, ("X-API-Key", ConfiguredKey));

        result.NextCalled.Should().BeTrue();
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("bearer")]
    [InlineData("BEARER")]
    public async Task InvokeAsync_WithValidKeyInBearerAuthorization_CallsNextDelegate(string scheme)
    {
        var result = await InvokeAsync(ProtectedPath, ("Authorization", $"{scheme} {ConfiguredKey}"));

        result.NextCalled.Should().BeTrue();
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task InvokeAsync_WithBasicAuthorizationCarryingValidKey_Returns401()
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"user:{ConfiguredKey}"));

        var result = await InvokeAsync(ProtectedPath, ("Authorization", $"Basic {encoded}"));

        result.NextCalled.Should().BeFalse();
        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithInvalidXApiKeyAndValidBearerKey_XApiKeyHeaderTakesPrecedenceAndReturns401()
    {
        // X-API-Key is checked first; once it is present, Authorization is never consulted.
        var result = await InvokeAsync(
            ProtectedPath,
            ("X-API-Key", WrongKey),
            ("Authorization", $"Bearer {ConfiguredKey}"));

        result.NextCalled.Should().BeFalse();
        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task InvokeAsync_WithUnauthorizedRequest_ResponseBodyContainsUnauthorizedErrorCode()
    {
        var result = await InvokeAsync(ProtectedPath);

        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        using var document = JsonDocument.Parse(result.Body);
        document.RootElement.GetProperty("errorCode").GetString().Should().Be("UNAUTHORIZED");
    }

    [Fact]
    public void Constructor_WithoutConfiguredApiKey_ThrowsInvalidOperationException()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var act = () => new ApiKeyValidationMiddleware(
            _ => Task.CompletedTask,
            NullLogger<ApiKeyValidationMiddleware>.Instance,
            configuration);

        act.Should().Throw<InvalidOperationException>();
    }

    private static async Task<RoutingResult> InvokeAsync(
        string path,
        params (string Name, string Value)[] headers)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiSettings:ApiKey"] = ConfiguredKey,
                ["ApiSettings:ExcludedPaths:0"] = "/health",
                ["ApiSettings:ExcludedPaths:1"] = "/version",
                ["ApiSettings:ExcludedPaths:2"] = "/swagger"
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
        context.Request.Path = path;
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        await middleware.InvokeAsync(context);

        responseBody.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(responseBody, Encoding.UTF8, leaveOpen: true);
        var body = await reader.ReadToEndAsync();

        return new RoutingResult(nextCalled, context.Response.StatusCode, body);
    }

    private sealed record RoutingResult(bool NextCalled, int StatusCode, string Body);
}
