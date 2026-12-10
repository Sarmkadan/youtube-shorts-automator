// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using YouTubeShortsAutomator.Integration;

namespace YouTubeShortAutomator.Tests;

public class FFmpegWrapperTests : IDisposable
{
    private const string TrickyFileNameSuffix = "\" -f null -.mp4";

    private readonly string _workDir = Path.Combine(
        Path.GetTempPath(), "ffmpeg-wrapper-tests-" + Guid.NewGuid().ToString("N"));

    public FFmpegWrapperTests()
    {
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workDir))
        {
            Directory.Delete(_workDir, recursive: true);
        }
    }

    [Fact]
    public async Task ConvertVideoAsync_FileNameWithQuoteAndOptionText_IsPassedAsSingleArgument()
    {
        if (OperatingSystem.IsWindows())
        {
            throw Xunit.Sdk.SkipException.ForSkip("Test uses a POSIX shell script as the fake ffmpeg executable.");
        }

        var argvFile = Path.Combine(_workDir, "argv.txt");
        var stub = CreateArgvRecordingStub(argvFile, touchLastArgument: false);
        var inputPath = Path.Combine(_workDir, "clip" + TrickyFileNameSuffix);
        var outputPath = Path.Combine(_workDir, "out.mp4");
        File.WriteAllText(inputPath, "not really a video");
        var wrapper = CreateWrapper(stub);

        var success = await wrapper.ConvertVideoAsync(inputPath, outputPath, "unknown-profile");

        success.Should().BeTrue();
        File.ReadAllLines(argvFile).Should().Equal(
            "-nostdin",
            "-i", inputPath,
            "-c:v", "libx264", "-preset", "medium", "-crf", "28", "-c:a", "aac", "-b:a", "128k",
            outputPath);
    }

    [Fact]
    public async Task ExtractThumbnailAsync_FileNameWithQuoteAndOptionText_IsPassedAsSingleArgument()
    {
        if (OperatingSystem.IsWindows())
        {
            throw Xunit.Sdk.SkipException.ForSkip("Test uses a POSIX shell script as the fake ffmpeg executable.");
        }

        var argvFile = Path.Combine(_workDir, "argv.txt");
        var stub = CreateArgvRecordingStub(argvFile, touchLastArgument: true);
        var videoPath = Path.Combine(_workDir, "clip" + TrickyFileNameSuffix);
        var outputPath = Path.Combine(_workDir, "thumb.png");
        File.WriteAllText(videoPath, "not really a video");
        var wrapper = CreateWrapper(stub);

        var success = await wrapper.ExtractThumbnailAsync(videoPath, outputPath, secondsOffset: 2);

        success.Should().BeTrue();
        File.ReadAllLines(argvFile).Should().Equal(
            "-nostdin",
            "-ss", "2",
            "-i", videoPath,
            "-vf", "scale=1280:720",
            "-vframes", "1",
            outputPath);
    }

    private static FFmpegWrapper CreateWrapper(string ffmpegPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Processing:FFmpegPath"] = ffmpegPath
            })
            .Build();

        return new FFmpegWrapper(NullLogger<FFmpegWrapper>.Instance, configuration);
    }

    // Writes one argv entry per line to argvFile and exits 0. When touchLastArgument is set, it
    // also creates the last argument as a file, mimicking an output file being written.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string CreateArgvRecordingStub(string argvFile, bool touchLastArgument)
    {
        var script = Path.Combine(_workDir, "fake-ffmpeg.sh");
        var body = "#!/bin/sh\n" + $"printf '%s\\n' \"$@\" > '{argvFile}'\n";
        if (touchLastArgument)
        {
            body += "for last in \"$@\"; do :; done\n: > \"$last\"\n";
        }

        File.WriteAllText(script, body);
        File.SetUnixFileMode(script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }
}
