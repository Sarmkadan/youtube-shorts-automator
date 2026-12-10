// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using YouTubeShortsAutomator.CLI;

namespace YouTubeShortAutomator.Tests;

/// <summary>
/// Unit tests for the CliArgumentParser class.
/// Tests option value handling, flag detection, the "--" terminator, required options and version output.
/// </summary>
public class CliArgumentParserTests
{
    private static CliArgumentParser CreateParser()
    {
        var parser = new CliArgumentParser();
        parser.RegisterCommand("upload", new CliCommand
        {
            Description = "Upload a video",
            RequiredOptions = new List<string> { "file" }
        });
        return parser;
    }

    /// <summary>
    /// Verifies that only the first '=' separates the key from the value.
    /// </summary>
    [Fact]
    public void TryParseArguments_ValueContainingEquals_KeepsWholeValue()
    {
        var parser = CreateParser();

        var parsed = parser.TryParseArguments(
            new[] { "upload", "--file", "x.mp4", "--title=a=b" }, out var result);

        parsed.Should().BeTrue();
        result.Options["title"].Should().Be("a=b");
    }

    /// <summary>
    /// Verifies that a boolean flag followed by another option does not swallow that option.
    /// </summary>
    [Fact]
    public void TryParseArguments_BooleanFlagFollowedByOption_StoresTrueAndKeepsOption()
    {
        var parser = CreateParser();

        var parsed = parser.TryParseArguments(
            new[] { "upload", "--dry-run", "--file", "x.mp4" }, out var result);

        parsed.Should().BeTrue();
        result.Options["dry-run"].Should().Be("true");
        result.Options["file"].Should().Be("x.mp4");
        result.PositionalArguments.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a short flag followed by an option is stored as a flag, and that a short flag
    /// followed by a plain token still consumes that token as its value.
    /// </summary>
    [Fact]
    public void TryParseArguments_ShortFlags_FollowedByOptionOrValue_ParsedCorrectly()
    {
        var parser = CreateParser();

        var flagged = parser.TryParseArguments(
            new[] { "upload", "-n", "--file", "x.mp4" }, out var flaggedResult);

        flagged.Should().BeTrue();
        flaggedResult.Options["n"].Should().Be("true");
        flaggedResult.Options["file"].Should().Be("x.mp4");

        var valued = parser.TryParseArguments(
            new[] { "upload", "-f", "x.mp4", "--file", "y.mp4" }, out var valuedResult);

        valued.Should().BeTrue();
        valuedResult.Options["f"].Should().Be("x.mp4");
        valuedResult.PositionalArguments.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that everything after "--" is positional, even when it looks like an option.
    /// </summary>
    [Fact]
    public void TryParseArguments_DoubleDashTerminator_TreatsRemainingArgumentsAsPositional()
    {
        var parser = CreateParser();

        var parsed = parser.TryParseArguments(
            new[] { "upload", "--file", "x.mp4", "--", "--weird", "-x" }, out var result);

        parsed.Should().BeTrue();
        result.Options["file"].Should().Be("x.mp4");
        result.Options.Should().NotContainKey("weird");
        result.Options.Should().NotContainKey("x");
        result.PositionalArguments.Should().Equal("--weird", "-x");
    }

    /// <summary>
    /// Verifies that a missing required option makes parsing fail.
    /// </summary>
    [Fact]
    public void TryParseArguments_MissingRequiredOption_ReturnsFalse()
    {
        var parser = CreateParser();

        var parsed = parser.TryParseArguments(new[] { "upload" }, out var result);

        parsed.Should().BeFalse();
        result.Options.Should().NotContainKey("file");
    }

    /// <summary>
    /// Verifies that "--version" and "-v" print the version and return false without an unknown-command error.
    /// </summary>
    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    public void TryParseArguments_VersionFlag_PrintsVersionAndReturnsFalse(string flag)
    {
        var parser = CreateParser();
        var originalOut = Console.Out;
        using var captured = new StringWriter();

        try
        {
            Console.SetOut(captured);
            var parsed = parser.TryParseArguments(new[] { flag }, out var result);

            parsed.Should().BeFalse();
            result.Command.Should().BeEmpty();
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        captured.ToString().Should().Contain("YouTube Shorts Automator v1.0");
        captured.ToString().Should().NotContain("Unknown command");
    }
}
