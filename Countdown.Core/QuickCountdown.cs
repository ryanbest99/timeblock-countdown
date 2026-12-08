using System.Globalization;
using System.Text.Json;

namespace Countdown.Core;

public sealed record QuickCountdownState(string Title, string RemainingText, double RemainingFraction, bool IsUrgent);

public sealed class QuickCountdown(TimeProvider? clock = null, JsonQuickTimerStore? store = null) : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private ActiveTimer? _active;
    private QuickTimerBlock? _pending;
    private long? _lastWriteAttempt;
    private Mutex? _activeLease;
    private bool _disposed;

    public IReadOnlyList<QuickTimerBlock> Records { get; private set; } = Array.Empty<QuickTimerBlock>();
    public string? StorageError { get; private set; }

    public void LoadHistory()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (store is null || _active is not null || _pending is not null)
            return;

        try
        {
            SetRecords(store.Read());
            StorageError = null;
            if (!Records.Any(record => record.Status == QuickTimerStatus.InProgress))
                return;

            _activeLease = store.TryAcquireActiveTimer();
            if (_activeLease is null)
                return;

            var now = _clock.GetLocalNow();
            var timestamp = _clock.GetTimestamp();
            if (TrySave(records => Reconcile(records, now)) && FindInProgress() is { } resumable)
                _active = Resume(resumable, now, timestamp);
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStorageError("QuickTimerReadFailure", exception);
        }
        finally
        {
            if (_active is null)
                ReleaseActiveLease();
        }
    }

    public bool TryStart(string title, string minutesText, out string? error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!int.TryParse(minutesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes is < 1 or > 1440)
        {
            error = CoreText.Get("InvalidQuickTimerMinutes");
            return false;
        }

        var trimmedTitle = title.Trim();
        return Start(trimmedTitle.Length == 0 ? CoreText.Get("QuickTimerTitle") : trimmedTitle,
            TimeSpan.FromMinutes(minutes), out error);
    }

    public bool TryRepeat(Guid recordId, out string? error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_active is not null)
        {
            error = CoreText.Get("QuickTimerAlreadyRunning");
            return false;
        }

        var record = Records.FirstOrDefault(item => item.Id == recordId);
        if (record is not { Status: QuickTimerStatus.Completed or QuickTimerStatus.Stopped })
        {
            error = CoreText.Get("QuickTimerNotRepeatable");
            return false;
        }

        return Start(record.Title, record.PlannedEndAt - record.StartedAt, out error);
    }

    public void Stop()
    {
        if (_disposed)
            return;

        if (_active is { } timer)
            Finish(timer, GetRemaining(timer) <= TimeSpan.Zero);
        else
            FlushPending(force: true);
    }

    public QuickCountdownState? GetState() => GetState(out _);

    public QuickCountdownState? GetState(out string? completedTitle)
    {
        completedTitle = null;
        if (_disposed)
            return null;

        if (_active is not { } timer)
        {
            FlushPending(force: false);
            return null;
        }

        var remaining = GetRemaining(timer);
        if (remaining <= TimeSpan.Zero)
        {
            Finish(timer, completed: true);
            completedTitle = timer.Record.Title;
            return null;
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        return new QuickCountdownState(
            timer.Record.Title,
            CountdownRules.FormatRemaining(seconds),
            Math.Clamp(remaining / timer.Duration, 0, 1),
            seconds < 300);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Stop();
        }
        finally
        {
            _disposed = true;
            ReleaseActiveLease();
        }
    }

    private bool Start(string title, TimeSpan duration, out string? error)
    {
        var now = _clock.GetLocalNow();
        var timestamp = _clock.GetTimestamp();
        var record = new QuickTimerBlock(Guid.NewGuid(), title, now, now.Add(duration), null, QuickTimerStatus.InProgress);

        if (store is null)
        {
            Stop();
            SetRecords(Records.Append(record).ToArray());
            _active = new ActiveTimer(record, timestamp, TimeSpan.Zero);
            error = null;
            return true;
        }

        if (_active is not null)
        {
            error = CoreText.Get("QuickTimerAlreadyRunning");
            return false;
        }

        if (!FlushPending(force: true))
        {
            error = StorageError;
            return false;
        }

        return TryStartPersisted(record, now, timestamp, out error);
    }

    private bool TryStartPersisted(QuickTimerBlock record, DateTimeOffset now, long timestamp, out string? error)
    {
        try
        {
            _activeLease = store!.TryAcquireActiveTimer();
            if (_activeLease is null)
            {
                error = CoreText.Get("QuickTimerAlreadyRunning");
                return false;
            }

            if (!TrySave(records =>
            {
                var current = Reconcile(records, now);
                return current.Any(item => item.Status == QuickTimerStatus.InProgress)
                    ? current
                    : current.Append(record).ToArray();
            }))
            {
                error = StorageError;
                return false;
            }

            var active = FindInProgress()!;
            _active = Resume(active, now, timestamp);
            error = active.Id == record.Id ? null : CoreText.Get("QuickTimerAlreadyRunning");
            return error is null;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStorageError("QuickTimerWriteFailure", exception);
            error = StorageError;
            return false;
        }
        finally
        {
            if (_active is null)
                ReleaseActiveLease();
        }
    }

    private void Finish(ActiveTimer timer, bool completed)
    {
        var updated = timer.Record with
        {
            Status = completed ? QuickTimerStatus.Completed : QuickTimerStatus.Stopped,
            EndedAt = completed ? timer.Record.PlannedEndAt : GetStopTime(timer)
        };
        _active = null;
        SetRecords(FinalizeRecord(Records, updated));
        if (store is not null)
        {
            _pending = updated;
            _lastWriteAttempt = null;
            FlushPending(force: true);
        }
    }

    private bool FlushPending(bool force)
    {
        if (_pending is not { } final)
            return true;

        var timestamp = _clock.GetTimestamp();
        if (!force && _lastWriteAttempt is { } prior && _clock.GetElapsedTime(prior, timestamp) < RetryInterval)
            return false;

        _lastWriteAttempt = timestamp;
        if (!TrySave(records => FinalizeRecord(records, final)))
            return false;

        _pending = null;
        ReleaseActiveLease();
        return true;
    }

    private bool TrySave(Func<IReadOnlyList<QuickTimerBlock>, IReadOnlyList<QuickTimerBlock>> change)
    {
        try
        {
            SetRecords(store!.Update(change));
            StorageError = null;
            return true;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStorageError("QuickTimerWriteFailure", exception);
            return false;
        }
    }

    private void SetRecords(IReadOnlyList<QuickTimerBlock> records)
    {
        if (!Records.SequenceEqual(records))
            Records = Array.AsReadOnly(records.ToArray());
    }

    private void SetStorageError(string key, Exception exception) =>
        StorageError = CoreText.Format(key, exception.Message, Environment.NewLine, store!.FilePath);

    private void ReleaseActiveLease()
    {
        if (_activeLease is not { } lease)
            return;

        _activeLease = null;
        lease.ReleaseMutex();
        lease.Dispose();
    }

    private TimeSpan GetRemaining(ActiveTimer timer) =>
        timer.Duration - timer.ElapsedAtAnchor - _clock.GetElapsedTime(timer.AnchorTimestamp);

    private DateTimeOffset GetStopTime(ActiveTimer timer)
    {
        var now = _clock.GetLocalNow();
        return now >= timer.Record.StartedAt
            ? now
            : timer.Record.StartedAt + timer.ElapsedAtAnchor + _clock.GetElapsedTime(timer.AnchorTimestamp);
    }

    private QuickTimerBlock? FindInProgress() => Records.FirstOrDefault(item => item.Status == QuickTimerStatus.InProgress);

    private static ActiveTimer Resume(QuickTimerBlock record, DateTimeOffset now, long timestamp) =>
        new(record, timestamp, now > record.StartedAt ? now - record.StartedAt : TimeSpan.Zero);

    private static IReadOnlyList<QuickTimerBlock> Reconcile(IReadOnlyList<QuickTimerBlock> records, DateTimeOffset now)
    {
        var newest = records.Where(item => item.Status == QuickTimerStatus.InProgress).MaxBy(item => item.StartedAt);
        QuickTimerBlock[]? updated = null;
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (record.Status != QuickTimerStatus.InProgress || (record.Id == newest?.Id && now < record.PlannedEndAt))
                continue;

            updated ??= records.ToArray();
            var expired = now >= record.PlannedEndAt;
            updated[index] = record with
            {
                Status = expired ? QuickTimerStatus.Completed : QuickTimerStatus.Stopped,
                EndedAt = expired ? record.PlannedEndAt : now < record.StartedAt ? record.StartedAt : now
            };
        }

        return updated ?? records;
    }

    private static IReadOnlyList<QuickTimerBlock> FinalizeRecord(IReadOnlyList<QuickTimerBlock> records, QuickTimerBlock final)
    {
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (record.Id != final.Id)
                continue;

            if (record.Status != QuickTimerStatus.InProgress)
                return records;

            var updated = records.ToArray();
            updated[index] = final;
            return updated;
        }

        return records.Append(final).ToArray();
    }

    private static bool IsStorageError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or WaitHandleCannotBeOpenedException;

    private sealed record ActiveTimer(QuickTimerBlock Record, long AnchorTimestamp, TimeSpan ElapsedAtAnchor)
    {
        public TimeSpan Duration => Record.PlannedEndAt - Record.StartedAt;
    }
}
