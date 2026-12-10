// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using YouTubeShortsAutomator.Application.Repositories;
using YouTubeShortsAutomator.Domain.Exceptions;
using YouTubeShortsAutomator.Domain.Models;

namespace YouTubeShortsAutomator.Application.Services;

/// <summary>
/// High-level schedule management: queueing, activation, pausing, due-upload dispatch, and bulk operations
/// </summary>
/// <remarks>
/// <para>
/// Dispatch decisions use UTC. Every due-time comparison is made between a queue entry's
/// <see cref="ScheduledUpload.ScheduledFor"/> and the UTC instant reported by the injected <see cref="TimeProvider"/>.
/// The class never converts between time zones.
/// </para>
/// <para>
/// <see cref="UploadSchedule.TimeZoneId"/> is not consulted when queued uploads are dispatched. It only affects
/// <see cref="UploadSchedule.NextScheduledTime"/>, which <see cref="ResumeScheduleAsync"/> and
/// <see cref="ProcessDueSchedulesAsync"/> update through <see cref="UploadSchedule.Activate(DateTime)"/> and
/// <see cref="UploadSchedule.RecordExecution(DateTime)"/>. See the remarks on <see cref="ResumeScheduleAsync"/>.
/// </para>
/// </remarks>
public sealed class ScheduleManager
{
    private readonly ILogger<ScheduleManager> _logger;
    private readonly IScheduleRepository _scheduleRepository;
    private readonly IVideoUploader _videoUploader;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="ScheduleManager"/>
    /// </summary>
    /// <param name="logger">Logger for schedule activity</param>
    /// <param name="scheduleRepository">Repository that stores schedules</param>
    /// <param name="videoUploader">Uploader that publishes due videos</param>
    /// <param name="timeProvider">Clock used for all due-time decisions; defaults to the system clock</param>
    public ScheduleManager(
        ILogger<ScheduleManager> logger,
        IScheduleRepository scheduleRepository,
        IVideoUploader videoUploader,
        TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _scheduleRepository = scheduleRepository;
        _videoUploader = videoUploader;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Queues a video for upload at its publish time. Rejects a video that is already queued or published
    /// in the same schedule, and a publish time that another queued upload already occupies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="scheduledFor"/> is stored exactly as given. Its <see cref="DateTime.Kind"/> is ignored, so
    /// callers must pass UTC. Passing a local time shifts the upload by the local UTC offset.
    /// </para>
    /// <para>
    /// The <see cref="UploadSchedule.TimeZoneId"/> of the schedule is not applied here. The slot is compared
    /// to other queue entries by exact <see cref="DateTime"/> equality, so two times that differ by even one tick
    /// do not count as an overlap. No check is made that the time is in the future. A past time is queued and
    /// dispatched on the next <see cref="ProcessDueSchedulesAsync"/> call.
    /// </para>
    /// </remarks>
    /// <param name="scheduleId">Schedule to add the upload to</param>
    /// <param name="videoId">Video to upload</param>
    /// <param name="scheduledFor">Publish time in UTC</param>
    /// <returns>The persisted queue entry, in <see cref="ScheduledUploadStatus.Pending"/> state</returns>
    /// <exception cref="ResourceNotFoundException">Schedule does not exist</exception>
    /// <exception cref="DomainException">Duplicate video (<c>DUPLICATE_SCHEDULE_ENTRY</c>) or overlapping slot (<c>SCHEDULE_OVERLAP</c>)</exception>
    public async Task<ScheduledUpload> EnqueueUploadAsync(Guid scheduleId, Guid videoId, DateTime scheduledFor)
    {
        var schedule = await _scheduleRepository.GetByIdWithUploadsAsync(scheduleId)
            ?? throw new ResourceNotFoundException("Schedule not found", scheduleId, "UploadSchedule");

        var duplicate = schedule.ScheduledUploads
            .FirstOrDefault(u => u.VideoId == videoId && u.Status is not (ScheduledUploadStatus.Failed or ScheduledUploadStatus.Skipped));
        if (duplicate is not null)
        {
            throw new DomainException(
                $"Video {videoId} is already scheduled in schedule {scheduleId}", "DUPLICATE_SCHEDULE_ENTRY");
        }

        var overlap = schedule.ScheduledUploads
            .FirstOrDefault(u => u.ScheduledFor == scheduledFor &&
                                 u.Status is ScheduledUploadStatus.Pending or ScheduledUploadStatus.InProgress);
        if (overlap is not null)
        {
            throw new DomainException(
                $"Publish slot {scheduledFor:O} is already taken in schedule {scheduleId}", "SCHEDULE_OVERLAP");
        }

        var upload = new ScheduledUpload
        {
            Id = Guid.NewGuid(),
            ScheduleId = scheduleId,
            VideoId = videoId,
            ScheduledFor = scheduledFor,
            Status = ScheduledUploadStatus.Pending
        };

        await _scheduleRepository.AddScheduledUploadAsync(upload);
        _logger.LogInformation("Queued video {VideoId} for schedule {ScheduleId} at {ScheduledFor}",
            videoId, scheduleId, scheduledFor);

        return upload;
    }

    /// <summary>
    /// Uploads every queued video whose publish time has arrived, earliest first within each schedule
    /// </summary>
    /// <remarks>
    /// <para>
    /// An upload is due when its status is <see cref="ScheduledUploadStatus.Pending"/>, it has a video ID, and
    /// <see cref="ScheduledUpload.ScheduledFor"/> is at or before the current UTC time. Only active schedules are
    /// considered, so uploads in a paused schedule are not dispatched until the schedule is resumed.
    /// </para>
    /// <para>
    /// Each upload is marked <see cref="ScheduledUploadStatus.InProgress"/> and persisted before the upload starts.
    /// This prevents a restart mid-upload from dispatching the same entry again. A failed upload is marked
    /// <see cref="ScheduledUploadStatus.Failed"/> with its error message and is not retried by this method.
    /// </para>
    /// <para>
    /// Failures are contained. An exception from one schedule is logged and the remaining schedules still run. An
    /// exception from one upload is recorded on that entry and the remaining uploads still run. Cancellation stops
    /// the loop between items and returns the count so far. An upload interrupted by cancellation is returned to
    /// <see cref="ScheduledUploadStatus.Pending"/> and is not recorded as an execution. It does not throw
    /// <see cref="OperationCanceledException"/>.
    /// Only a failure to load the active schedules propagates to the caller, and the repository's exception is
    /// passed through unchanged.
    /// </para>
    /// <para>
    /// Time zones: the comparison uses UTC only. <see cref="UploadSchedule.TimeZoneId"/> does not affect which
    /// entries are dispatched. Each upload that finishes calls <see cref="UploadSchedule.RecordExecution(DateTime)"/>
    /// with the dispatch instant, which updates <see cref="UploadSchedule.NextScheduledTime"/> in the schedule's
    /// time zone.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token checked between schedules and between uploads</param>
    /// <returns>Number of uploads that completed successfully. Failed uploads are not counted.</returns>
    public async Task<int> ProcessDueSchedulesAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNow();
        var activeSchedules = await _scheduleRepository.GetActiveSchedulesAsync();

        var dueSchedules = activeSchedules.Where(s => HasDispatchableUploads(s, now)).ToList();

        _logger.LogInformation("Found {Count} schedules with due uploads", dueSchedules.Count);
        var executed = 0;

        foreach (var schedule in dueSchedules)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await ExecuteDueUploadsAsync(schedule, now, cancellationToken, () => executed++);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process schedule {ScheduleId}", schedule.Id);
            }
        }

        return executed;
    }

    /// <summary>
    /// Pauses a schedule, preventing further automatic executions
    /// </summary>
    /// <remarks>
    /// Pausing only sets <see cref="UploadSchedule.IsActive"/> to <c>false</c>. Queued entries stay in the
    /// <see cref="ScheduledUploadStatus.Pending"/> state, and <see cref="ProcessDueSchedulesAsync"/> skips them until
    /// the schedule is resumed. Pausing an already paused schedule succeeds without a write. The time zone is not
    /// used.
    /// </remarks>
    /// <param name="scheduleId">Schedule to pause</param>
    /// <returns>
    /// <c>true</c> if the schedule is paused on return, including when it was already paused. <c>false</c> if no
    /// schedule has this ID. A missing schedule is not an exception.
    /// </returns>
    public async Task<bool> PauseScheduleAsync(Guid scheduleId)
    {
        var schedule = await _scheduleRepository.GetByIdAsync(scheduleId);
        if (schedule is null)
        {
            _logger.LogWarning("Schedule {ScheduleId} not found", scheduleId);
            return false;
        }

        if (!schedule.IsActive)
        {
            _logger.LogInformation("Schedule {ScheduleId} is already paused", scheduleId);
            return true;
        }

        schedule.IsActive = false;
        await _scheduleRepository.UpdateAsync(schedule);
        _logger.LogInformation("Schedule {ScheduleId} paused", scheduleId);
        return true;
    }

    /// <summary>
    /// Resumes a paused schedule and recalculates the next run time
    /// </summary>
    /// <remarks>
    /// <para>
    /// Resuming is not a no-op for an active schedule. It always recalculates
    /// <see cref="UploadSchedule.NextScheduledTime"/> from the current UTC time, so resuming an active schedule
    /// also moves that value forward.
    /// </para>
    /// <para>
    /// Time zones: <see cref="UploadSchedule.CalculateNextScheduledTime(DateTime)"/> works out the next occurrence of
    /// <see cref="UploadSchedule.ScheduledTime"/> in <see cref="UploadSchedule.TimeZoneId"/>. It then returns that
    /// value without converting it back to UTC. <see cref="UploadSchedule.NextScheduledTime"/> is therefore a
    /// wall-clock time in the schedule's zone, not a UTC instant. Dispatch does not read this value, so queued uploads
    /// are not affected. Do not compare it with <see cref="DateTime.UtcNow"/>. The value is only logged here.
    /// </para>
    /// </remarks>
    /// <param name="scheduleId">Schedule to resume</param>
    /// <returns>
    /// <c>true</c> if the schedule was found and reactivated. <c>false</c> if no schedule has this ID.
    /// </returns>
    /// <exception cref="TimeZoneNotFoundException">
    /// The schedule's <see cref="UploadSchedule.TimeZoneId"/> does not resolve to a system time zone
    /// </exception>
    public async Task<bool> ResumeScheduleAsync(Guid scheduleId)
    {
        var schedule = await _scheduleRepository.GetByIdAsync(scheduleId);
        if (schedule is null)
        {
            _logger.LogWarning("Schedule {ScheduleId} not found", scheduleId);
            return false;
        }

        schedule.Activate(UtcNow());
        await _scheduleRepository.UpdateAsync(schedule);
        _logger.LogInformation("Schedule {ScheduleId} resumed, next run at {NextRun}",
            scheduleId, schedule.NextScheduledTime);
        return true;
    }

    /// <summary>
    /// Returns summary statistics about active, paused, and overdue schedules
    /// </summary>
    /// <remarks>
    /// "Overdue" means an active schedule that has at least one <see cref="ScheduledUploadStatus.Pending"/> entry
    /// whose <see cref="ScheduledUpload.ScheduledFor"/> is at or before the current UTC time. It is not based on
    /// <see cref="UploadSchedule.NextScheduledTime"/>, so the time zone does not affect the count. Each call reads all
    /// schedules and computes the counts from the current state. Nothing is cached. The method makes two repository
    /// reads, one for all schedules and one for active schedules, so a change between them can make the counts
    /// slightly inconsistent.
    /// </remarks>
    /// <returns>Counts of total, active, paused, and overdue schedules</returns>
    public async Task<ScheduleSummary> GetSummaryAsync()
    {
        var all = await _scheduleRepository.GetAllAsync();
        var now = UtcNow();
        var active = await _scheduleRepository.GetActiveSchedulesAsync();

        return new ScheduleSummary
        {
            TotalSchedules = all.Count,
            ActiveSchedules = all.Count(s => s.IsActive),
            PausedSchedules = all.Count(s => !s.IsActive),
            OverdueSchedules = active.Count(s => HasDispatchableUploads(s, now))
        };
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private static bool IsDispatchable(ScheduledUpload upload, DateTime now) =>
        upload.Status == ScheduledUploadStatus.Pending && upload.VideoId.HasValue && upload.ScheduledFor <= now;

    private static bool HasDispatchableUploads(UploadSchedule schedule, DateTime now) =>
        schedule.ScheduledUploads.Any(u => IsDispatchable(u, now));

    private async Task ExecuteDueUploadsAsync(
        UploadSchedule schedule,
        DateTime now,
        CancellationToken cancellationToken,
        Action onUploadCompleted)
    {
        _logger.LogInformation("Executing due uploads for schedule {ScheduleId} ({Name})",
            schedule.Id, schedule.ScheduleName);

        var dueUploads = schedule.ScheduledUploads
            .Where(u => IsDispatchable(u, now))
            .OrderBy(u => u.ScheduledFor)
            .ToList();

        foreach (var upload in dueUploads)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // Persist InProgress before uploading so a restart mid-upload cannot re-trigger the same entry
            upload.Status = ScheduledUploadStatus.InProgress;
            await _scheduleRepository.UpdateAsync(schedule);

            try
            {
                await _videoUploader.UploadWithRetryAsync(upload.VideoId!.Value, schedule.UserId, cancellationToken);
                upload.Status = ScheduledUploadStatus.Completed;
                upload.ExecutedAt = UtcNow();
                onUploadCompleted();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown is not an upload failure: return the entry to the queue so it is retried on the next run
                _logger.LogInformation("Upload of video {VideoId} from schedule {ScheduleId} cancelled; re-queued",
                    upload.VideoId, schedule.Id);
                upload.Status = ScheduledUploadStatus.Pending;
                await _scheduleRepository.UpdateAsync(schedule);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Upload of video {VideoId} from schedule {ScheduleId} failed",
                    upload.VideoId, schedule.Id);
                upload.Status = ScheduledUploadStatus.Failed;
                upload.ExecutionError = ex.Message;
            }

            schedule.RecordExecution(now);
            await _scheduleRepository.UpdateAsync(schedule);
        }
    }
}

/// <summary>
/// Summary statistics for schedules
/// </summary>
public sealed class ScheduleSummary
{
    /// <summary>Total number of schedules</summary>
    public int TotalSchedules { get; set; }

    /// <summary>Number of active schedules</summary>
    public int ActiveSchedules { get; set; }

    /// <summary>Number of paused schedules</summary>
    public int PausedSchedules { get; set; }

    /// <summary>Number of overdue schedules</summary>
    public int OverdueSchedules { get; set; }
}
