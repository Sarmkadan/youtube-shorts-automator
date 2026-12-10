// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using YouTubeShortsAutomator.Middleware;

namespace YouTubeShortAutomator.Tests;

public class RateLimitingMiddlewareTests
{
    private static readonly IPAddress ClientA = IPAddress.Parse("203.0.113.1");
    private static readonly IPAddress ClientB = IPAddress.Parse("203.0.113.2");

    [Fact]
    public async Task InvokeAsync_WithRotatingForwardedForValues_DoesNotResetLimitByDefault()
    {
        var middleware = new RateLimitingMiddleware(
            _ => Task.CompletedTask,
            new RateLimitingOptions { RequestsPerWindow = 2, WindowSizeSeconds = 60 });

        var first = await SendAsync(middleware, ClientA, forwardedFor: "10.0.0.1");
        var second = await SendAsync(middleware, ClientA, forwardedFor: "10.0.0.2");
        var third = await SendAsync(middleware, ClientA, forwardedFor: "10.0.0.3");

        first.Should().Be(StatusCodes.Status200OK);
        second.Should().Be(StatusCodes.Status200OK);
        third.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task InvokeAsync_WithBucketsIdleForMoreThanTwoWindows_EvictsThem()
    {
        var middleware = new RateLimitingMiddleware(
            _ => Task.CompletedTask,
            new RateLimitingOptions { RequestsPerWindow = 10, WindowSizeSeconds = 1 });

        await SendAsync(middleware, ClientA);

        // Client A goes idle for longer than two 1-second windows; the next request triggers the sweep.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        await SendAsync(middleware, ClientB);

        GetBuckets(middleware).Keys.Should().BeEquivalentTo(new[] { ClientB.ToString() });
    }

    private static async Task<int> SendAsync(
        RateLimitingMiddleware middleware,
        IPAddress remoteIp,
        string? forwardedFor = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        if (forwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        return context.Response.StatusCode;
    }

    private static ConcurrentDictionary<string, RateLimitBucket> GetBuckets(RateLimitingMiddleware middleware)
    {
        var field = typeof(RateLimitingMiddleware).GetField("_buckets", BindingFlags.Instance | BindingFlags.NonPublic);
        return (ConcurrentDictionary<string, RateLimitBucket>)field!.GetValue(middleware)!;
    }
}
