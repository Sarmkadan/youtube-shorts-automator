// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.ComponentModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using YouTubeShortAutomator.Configuration;
using YouTubeShortAutomator.Exceptions;
using YouTubeShortAutomator.Services;

namespace YouTubeShortAutomator.Tests;

/// <summary>
/// Contains unit tests for <see cref="VideoProcessor"/> failure and cancellation paths.
/// These tests never run FFmpeg: they point ffprobe at paths that do not exist.
/// </summary>
public class VideoProcessorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _inputPath;
    private readonly string _outputPath;

    /// <summary>
    /// Creates a temporary directory with an existing input file, so the failure happens in the process launch.
    /// </summary>
    public VideoProcessorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vproc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _inputPath = Path.Combine(_tempDir, "input.mp4");
        _outputPath = Path.Combine(_tempDir, "output", "short.mp4");
        File.WriteAllBytes(_inputPath, []);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessAsync_FfprobeMissing_ThrowsVideoProcessingExceptionWithWin32Cause()
    {
        var missing = Path.Combine(_tempDir, "no-such-ffprobe");
        var processor = CreateProcessor(missing);

        var act = () => processor.ProcessAsync(_inputPath, _outputPath);

        var exception = await act.Should().ThrowAsync<VideoProcessingException>();
        exception.WithMessage($"Failed to start '{missing}'. Is it installed and on PATH?");
        exception.WithInnerException<Win32Exception>();
    }

    [Fact]
    public async Task ProcessAsync_PreCancelledToken_ThrowsOperationCanceledException()
    {
        var processor = CreateProcessor(Path.Combine(_tempDir, "no-such-ffprobe"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => processor.ProcessAsync(_inputPath, _outputPath, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static VideoProcessor CreateProcessor(string ffprobePath)
    {
        var options = Options.Create(new VideoProcessorOptions { FfprobePath = ffprobePath });
        return new VideoProcessor(NullLogger<VideoProcessor>.Instance, options);
    }
}
