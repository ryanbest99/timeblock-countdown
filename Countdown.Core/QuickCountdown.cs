using System.Globalization;

namespace Countdown.Core;

public sealed record QuickCountdownState(string Title, string RemainingText, double RemainingFraction, bool IsUrgent);

public sealed class QuickCountdown(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private ActiveTimer? _active;

    public bool TryStart(string title, string minutesText, out string? error)
    {
        if (!int.TryParse(minutesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes is < 1 or > 1440)
        {
            error = CoreText.Get("InvalidQuickTimerMinutes");
            return false;
        }

        var trimmedTitle = title.Trim();
        _active = new ActiveTimer(trimmedTitle.Length == 0 ? CoreText.Get("QuickTimerTitle") : trimmedTitle,
            _clock.GetTimestamp(), TimeSpan.FromMinutes(minutes));
        error = null;
        return true;
    }

    public void Stop() => _active = null;

    public QuickCountdownState? GetState() => GetState(out _);

    public QuickCountdownState? GetState(out string? completedTitle)
    {
        completedTitle = null;
        if (_active is not { } timer)
        {
            return null;
        }

        var remaining = timer.Duration - _clock.GetElapsedTime(timer.StartTimestamp);
        if (remaining <= TimeSpan.Zero)
        {
            Stop();
            completedTitle = timer.Title;
            return null;
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        return new QuickCountdownState(
            timer.Title,
            CountdownRules.FormatRemaining(seconds),
            Math.Clamp(remaining / timer.Duration, 0, 1),
            seconds < 300);
    }

    private sealed record ActiveTimer(string Title, long StartTimestamp, TimeSpan Duration);
}
