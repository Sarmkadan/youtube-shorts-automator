// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using YouTubeShortsAutomator.Middleware;

namespace YouTubeShortsAutomator.Tests;

public class RateLimitBucketTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AllowRequest_NewBucket_AllowsExactlyCapacityThenDenies()
    {
        var bucket = new RateLimitBucket(3, 60, new FakeTimeProvider(Start));

        var results = Enumerable.Range(0, 5).Select(_ => bucket.AllowRequest()).ToArray();

        results.Should().Equal(true, true, true, false, false);
    }

    [Fact]
    public void RemainingRequests_DecrementsPerAllowedRequest_AndNeverGoesNegative()
    {
        var bucket = new RateLimitBucket(2, 60, new FakeTimeProvider(Start));

        bucket.RemainingRequests.Should().Be(2);

        bucket.AllowRequest();
        bucket.RemainingRequests.Should().Be(1);

        bucket.AllowRequest();
        bucket.RemainingRequests.Should().Be(0);

        bucket.AllowRequest().Should().BeFalse();
        bucket.RemainingRequests.Should().Be(0);
    }

    [Fact]
    public void Constructor_SingleArgument_DefaultsToSixtySecondWindow()
    {
        var bucket = new RateLimitBucket(5);

        var windowSeconds = typeof(RateLimitBucket)
            .GetField("_windowSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(bucket);

        windowSeconds.Should().Be(60d);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-60)]
    public void Constructor_NonPositiveWindow_FallsBackToSixtySeconds(int windowSeconds)
    {
        var clock = new FakeTimeProvider(Start);
        var bucket = new RateLimitBucket(1, windowSeconds, clock);
        bucket.AllowRequest().Should().BeTrue();
        bucket.AllowRequest().Should().BeFalse();

        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        bucket.AllowRequest().Should().BeFalse();

        clock.Advance(TimeSpan.FromTicks(1));
        bucket.AllowRequest().Should().BeTrue();
    }

    [Fact]
    public void AllowRequest_AfterWindowElapses_RefillsFullCapacity()
    {
        var clock = new FakeTimeProvider(Start);
        var bucket = new RateLimitBucket(3, 60, clock);
        for (var i = 0; i < 3; i++)
        {
            bucket.AllowRequest().Should().BeTrue();
        }

        clock.Advance(TimeSpan.FromSeconds(60));

        bucket.AllowRequest().Should().BeTrue();
        bucket.RemainingRequests.Should().Be(2);
    }

    [Fact]
    public void AllowRequest_OneTickBeforeWindowElapses_DoesNotRefill()
    {
        var clock = new FakeTimeProvider(Start);
        var bucket = new RateLimitBucket(3, 60, clock);
        for (var i = 0; i < 3; i++)
        {
            bucket.AllowRequest();
        }

        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));

        bucket.AllowRequest().Should().BeFalse();
        bucket.RemainingRequests.Should().Be(0);
    }

    [Fact]
    public async Task AllowRequest_CalledConcurrently_AllowsExactlyCapacity()
    {
        var bucket = new RateLimitBucket(10, 60, new FakeTimeProvider(Start));

        var tasks = Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => bucket.AllowRequest()))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        results.Count(allowed => allowed).Should().Be(10);
        bucket.RemainingRequests.Should().Be(0);
    }
}
