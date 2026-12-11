// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using YouTubeShortsAutomator.Application.Repositories;
using YouTubeShortsAutomator.Application.Services;
using YouTubeShortsAutomator.Domain.Models;

namespace YouTubeShortsAutomator.Tests;

/// <summary>
/// Tests for the pause, resume, and summary behaviour of <see cref="ScheduleManager"/> using an in-memory
/// repository double and a <see cref="FakeTimeProvider"/> clock.
/// </summary>
public class ScheduleManagerLifecycleTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PauseScheduleAsync_ActiveSchedule_SetsIsActiveFalseAndReturnsTrue()
    {
        var schedule = CreateSchedule(isActive: true);
        var repository = CreateRepository(schedule);
        var manager = CreateManager(repository, new FakeTimeProvider(Start));

        var result = await manager.PauseScheduleAsync(schedule.Id);

        result.Should().BeTrue();
        schedule.IsActive.Should().BeFalse();
        repository.Verify(r => r.UpdateAsync(schedule), Times.Once);
    }

    [Fact]
    public async Task PauseScheduleAsync_AlreadyPaused_ReturnsTrueWithoutRepositoryWrite()
    {
        var schedule = CreateSchedule(isActive: false);
        var repository = CreateRepository(schedule);
        var manager = CreateManager(repository, new FakeTimeProvider(Start));

        var result = await manager.PauseScheduleAsync(schedule.Id);

        result.Should().BeTrue();
        schedule.IsActive.Should().BeFalse();
        repository.Verify(r => r.UpdateAsync(It.IsAny<UploadSchedule>()), Times.Never);
    }

    [Fact]
    public async Task PauseScheduleAsync_UnknownId_ReturnsFalseWithoutRepositoryWrite()
    {
        var repository = CreateRepository(CreateSchedule(isActive: true));
        var manager = CreateManager(repository, new FakeTimeProvider(Start));

        var result = await manager.PauseScheduleAsync(Guid.NewGuid());

        result.Should().BeFalse();
        repository.Verify(r => r.UpdateAsync(It.IsAny<UploadSchedule>()), Times.Never);
    }

    [Fact]
    public async Task ProcessDueSchedulesAsync_WhilePaused_DispatchesNothingAndKeepsEntriesPending()
    {
        var entries = new[]
        {
            CreateEntry(scheduledFor: Start.AddHours(1)),
            CreateEntry(scheduledFor: Start.AddHours(2))
        };
        var schedule = CreateSchedule(isActive: true, entries);
        var repository = CreateRepository(schedule);
        var clock = new FakeTimeProvider(Start);
        var uploader = new RecordingVideoUploader();
        var manager = CreateManager(repository, clock, uploader);

        await manager.PauseScheduleAsync(schedule.Id);
        clock.Advance(TimeSpan.FromHours(3));

        var executed = await manager.ProcessDueSchedulesAsync();

        executed.Should().Be(0);
        uploader.UploadedVideoIds.Should().BeEmpty();
        entries.Should().OnlyContain(e => e.Status == ScheduledUploadStatus.Pending);
        entries.Should().OnlyContain(e => e.ExecutedAt == null);
    }

    [Fact]
    public async Task ResumeScheduleAsync_DispatchesOverdueEntriesOnNextProcessCall()
    {
        var entryAt1h = CreateEntry(scheduledFor: Start.AddHours(1));
        var entryAt2h = CreateEntry(scheduledFor: Start.AddHours(2));
        var schedule = CreateSchedule(isActive: true, entryAt1h, entryAt2h);
        var repository = CreateRepository(schedule);
        var clock = new FakeTimeProvider(Start);
        var uploader = new RecordingVideoUploader();
        var manager = CreateManager(repository, clock, uploader);

        await manager.PauseScheduleAsync(schedule.Id);
        clock.Advance(TimeSpan.FromHours(3));
        (await manager.ProcessDueSchedulesAsync()).Should().Be(0);

        var resumed = await manager.ResumeScheduleAsync(schedule.Id);

        resumed.Should().BeTrue();
        schedule.IsActive.Should().BeTrue();
        (await manager.ProcessDueSchedulesAsync()).Should().Be(2);
        uploader.UploadedVideoIds.Should().Equal(entryAt1h.VideoId!.Value, entryAt2h.VideoId!.Value);
    }

    [Fact]
    public async Task GetSummaryAsync_CountsTotalActiveAndPausedSchedules()
    {
        var repository = CreateRepository(
            CreateSchedule(isActive: true),
            CreateSchedule(isActive: true),
            CreateSchedule(isActive: false));
        var manager = CreateManager(repository, new FakeTimeProvider(Start));

        var summary = await manager.GetSummaryAsync();

        summary.TotalSchedules.Should().Be(3);
        summary.ActiveSchedules.Should().Be(2);
        summary.PausedSchedules.Should().Be(1);
    }

    [Fact]
    public async Task GetSummaryAsync_OverdueCountsOnlyActiveSchedulesWithDispatchableEntry()
    {
        var now = Start.AddHours(1);
        var repository = CreateRepository(
            // Active, one due entry: counted
            CreateSchedule(isActive: true, CreateEntry(scheduledFor: now.AddMinutes(-5))),
            // Active, two due entries: counted once
            CreateSchedule(isActive: true,
                CreateEntry(scheduledFor: now.AddMinutes(-10)),
                CreateEntry(scheduledFor: now.AddMinutes(-20))),
            // Active, entry exactly at the current instant: counted
            CreateSchedule(isActive: true, CreateEntry(scheduledFor: now)),
            // Paused, due entry: not counted
            CreateSchedule(isActive: false, CreateEntry(scheduledFor: now.AddMinutes(-5))),
            // Active, entry in the future: not counted
            CreateSchedule(isActive: true, CreateEntry(scheduledFor: now.AddMinutes(5))),
            // Active, due but no video: not counted
            CreateSchedule(isActive: true, CreateEntryWithoutVideo(scheduledFor: now.AddMinutes(-5))),
            // Active, due but already completed: not counted
            CreateSchedule(isActive: true,
                CreateEntry(scheduledFor: now.AddMinutes(-5), status: ScheduledUploadStatus.Completed))
        );
        var manager = CreateManager(repository, new FakeTimeProvider(now));

        var summary = await manager.GetSummaryAsync();

        summary.TotalSchedules.Should().Be(7);
        summary.ActiveSchedules.Should().Be(6);
        summary.PausedSchedules.Should().Be(1);
        summary.OverdueSchedules.Should().Be(3);
    }

    private static UploadSchedule CreateSchedule(bool isActive, params ScheduledUpload[] uploads)
    {
        var schedule = new UploadSchedule
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            ScheduleName = "Shorts daily",
            Frequency = ScheduleFrequency.Daily,
            ScheduledTime = new TimeOnly(9, 0),
            TimeZoneId = "UTC",
            IsActive = isActive,
            CreatedAt = Start.UtcDateTime,
            ScheduledUploads = uploads.ToList()
        };
        schedule.NextScheduledTime = schedule.CalculateNextScheduledTime(Start.UtcDateTime);
        return schedule;
    }

    private static ScheduledUpload CreateEntry(
        DateTimeOffset scheduledFor,
        ScheduledUploadStatus status = ScheduledUploadStatus.Pending)
    {
        return new ScheduledUpload
        {
            Id = Guid.NewGuid(),
            VideoId = Guid.NewGuid(),
            ScheduledFor = scheduledFor.UtcDateTime,
            Status = status
        };
    }

    private static ScheduledUpload CreateEntryWithoutVideo(DateTimeOffset scheduledFor)
    {
        return new ScheduledUpload
        {
            Id = Guid.NewGuid(),
            VideoId = null,
            ScheduledFor = scheduledFor.UtcDateTime,
            Status = ScheduledUploadStatus.Pending
        };
    }

    private static Mock<IScheduleRepository> CreateRepository(params UploadSchedule[] schedules)
    {
        var repository = new Mock<IScheduleRepository>();
        repository.Setup(r => r.GetByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => schedules.SingleOrDefault(s => s.Id == id));
        repository.Setup(r => r.GetAllAsync())
            .ReturnsAsync(() => schedules.ToList());
        repository.Setup(r => r.GetActiveSchedulesAsync())
            .ReturnsAsync(() => schedules.Where(s => s.IsActive).ToList());
        repository.Setup(r => r.UpdateAsync(It.IsAny<UploadSchedule>()))
            .Returns(Task.CompletedTask);
        return repository;
    }

    private static ScheduleManager CreateManager(
        Mock<IScheduleRepository> repository,
        TimeProvider clock,
        IVideoUploader? uploader = null)
    {
        return new ScheduleManager(
            NullLogger<ScheduleManager>.Instance,
            repository.Object,
            uploader ?? new RecordingVideoUploader(),
            clock);
    }
}
