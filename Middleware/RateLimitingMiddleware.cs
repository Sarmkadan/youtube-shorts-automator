// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Threading;

namespace YouTubeShortsAutomator.Middleware;

/// <summary>
/// Implements token bucket rate limiting per IP address
/// Prevents API abuse and ensures fair resource utilization
/// </summary>
public sealed class RateLimitingMiddleware
{
    // A bucket idle for longer than this many windows is evicted; a fresh bucket would be full anyway.
    private const int IdleWindowsBeforeEviction = 2;

    private readonly RequestDelegate _next;
    private readonly RateLimitingOptions _options;
    private readonly ConcurrentDictionary<string, RateLimitBucket> _buckets;
    private long _lastSweepTicks;

    public RateLimitingMiddleware(RequestDelegate next, RateLimitingOptions options)
    {
        _next = next;
        _options = options;
        _buckets = new ConcurrentDictionary<string, RateLimitBucket>();
        _lastSweepTicks = DateTime.UtcNow.Ticks;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        SweepIdleBucketsIfDue(DateTime.UtcNow);

        var clientId = GetClientIdentifier(context);
        var bucket = _buckets.GetOrAdd(clientId,
            _ => new RateLimitBucket(_options.RequestsPerWindow, _options.WindowSizeSeconds));

        if (!bucket.AllowRequest())
        {
            context.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
            context.Response.Headers["Retry-After"] = _options.WindowSizeSeconds.ToString(CultureInfo.InvariantCulture);
            await context.Response.WriteAsJsonAsync(new
            {
                error = "Rate limit exceeded",
                retryAfter = _options.WindowSizeSeconds
            });
            return;
        }

        context.Response.Headers["X-RateLimit-Limit"] = _options.RequestsPerWindow.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-RateLimit-Remaining"] = bucket.RemainingRequests.ToString(CultureInfo.InvariantCulture);

        await _next(context);
    }

    private static string GetClientIdentifier(HttpContext context)
    {
        // X-Forwarded-For is never parsed here. When TrustForwardedHeaders is enabled, ForwardedHeadersMiddleware
        // has already rewritten RemoteIpAddress from trusted proxies before this middleware runs.
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private void SweepIdleBucketsIfDue(DateTime nowUtc)
    {
        var windowSeconds = _options.WindowSizeSeconds > 0 ? _options.WindowSizeSeconds : 60;
        var windowTicks = TimeSpan.FromSeconds(windowSeconds).Ticks;

        // At most one sweep per window; the compare-exchange makes sure only one request performs it.
        var lastSweep = Interlocked.Read(ref _lastSweepTicks);
        if (nowUtc.Ticks - lastSweep < windowTicks
            || Interlocked.CompareExchange(ref _lastSweepTicks, nowUtc.Ticks, lastSweep) != lastSweep)
        {
            return;
        }

        var idleCutoff = nowUtc - TimeSpan.FromTicks(windowTicks * IdleWindowsBeforeEviction);
        foreach (var entry in _buckets)
        {
            if (entry.Value.LastAccessUtc < idleCutoff)
            {
                // Removes only this exact entry, so a bucket replaced in the meantime is left alone.
                _buckets.TryRemove(entry);
            }
        }
    }
}

public sealed class RateLimitingOptions
{
    public int RequestsPerWindow { get; set; } = 100;
    public int WindowSizeSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets whether the client address is taken from a <c>RemoteIpAddress</c> rewritten by
    /// ForwardedHeadersMiddleware. Defaults to <c>false</c>, which keys limits on the socket peer address and ignores
    /// X-Forwarded-For, so a client cannot reset its limit by sending a new header value per request.
    /// When <c>true</c>, ForwardedHeadersMiddleware must be registered before this middleware, and it only honours
    /// headers from its <c>KnownProxies</c> list; enable this only behind a trusted reverse proxy.
    /// </summary>
    public bool TrustForwardedHeaders { get; set; } = false;
}

public sealed class RateLimitBucket
{
    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly double _windowSeconds;
    private readonly TimeProvider _timeProvider;
    private int _tokens;
    private DateTime _lastRefill;
    private DateTime _lastAccessUtc;

    public int RemainingRequests
    {
        get
        {
            lock (_sync)
            {
                return _tokens;
            }
        }
    }

    /// <summary>
    /// Gets the UTC time of the most recent <see cref="AllowRequest"/> call, including calls that were rejected.
    /// The middleware uses it to evict buckets that have been idle for several windows.
    /// </summary>
    public DateTime LastAccessUtc
    {
        get
        {
            lock (_sync)
            {
                return _lastAccessUtc;
            }
        }
    }

    public int GetCapacity() => _capacity;

    public RateLimitBucket(int capacity)
        : this(capacity, 60)
    {
    }

    public RateLimitBucket(int capacity, int windowSeconds, TimeProvider? timeProvider = null)
    {
        _capacity = capacity;
        _windowSeconds = windowSeconds > 0 ? windowSeconds : 60;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tokens = capacity;
        _lastRefill = _timeProvider.GetUtcNow().UtcDateTime;
        _lastAccessUtc = _lastRefill;
    }

    public bool AllowRequest()
    {
        lock (_sync)
        {
            _lastAccessUtc = DateTime.UtcNow;
            RefillTokens();

            if (_tokens > 0)
            {
                _tokens--;
                return true;
            }

            return false;
        }
    }

    private void RefillTokens()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var timePassed = (now - _lastRefill).TotalSeconds;

        if (timePassed >= _windowSeconds)
        {
            _tokens = _capacity;
            _lastRefill = now;
        }
    }
}
