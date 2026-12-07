using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Countdown.Core;

public sealed record TimeBlock(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] TimeOnly Start,
    [property: JsonRequired] TimeOnly End,
    [property: JsonRequired] string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EndsNextDay = false,
    [property: JsonIgnore] DateOnly? OriginDate = null)
{
    [JsonIgnore]
    public string RangeLabel => FormattableString.Invariant(
        $"{Start.Hour:00}:{Start.Minute:00}–{End.Hour + (EndsNextDay ? 24 : 0):00}:{End.Minute:00}");

    public DateTime StartAt(DateOnly fallbackDate) => (OriginDate ?? fallbackDate).ToDateTime(Start);

    public DateTime EndAt(DateOnly fallbackDate)
    {
        var date = OriginDate ?? fallbackDate;
        return (EndsNextDay ? date.AddDays(1) : date).ToDateTime(End);
    }
}

public enum CountdownStatus { Now, Next, Idle }

public enum BlockStatus { Active, Past, Waiting }

public sealed record CountdownState(
    CountdownStatus Status,
    TimeBlock? Current,
    TimeBlock? Next,
    string Title,
    string RangeLabel,
    string RemainingText,
    double RemainingFraction,
    bool IsUrgent,
    double NowFraction);

public static class CountdownRules
{
    public static CountdownState Calculate(IReadOnlyList<TimeBlock> blocks, DateTime localNow)
    {
        var date = DateOnly.FromDateTime(localNow);
        TimeBlock? current = null;
        TimeBlock? next = null;

        foreach (var block in blocks)
        {
            var start = block.StartAt(date);
            if (start <= localNow && localNow < block.EndAt(date))
                current = block;
            if (start > localNow && (next is null || start < next.StartAt(date)))
                next = block;
        }

        var nowFraction = GetTimelineFraction(TimeOnly.FromDateTime(localNow));
        if (current is not null)
        {
            // The prototype samples whole seconds, so the color changes with the displayed second.
            var seconds = (int)Math.Ceiling((current.EndAt(date) - localNow).TotalSeconds);
            var length = (current.EndAt(date) - current.StartAt(date)).TotalSeconds;
            return new(CountdownStatus.Now, current, next, current.Title, current.RangeLabel,
                FormatRemaining(seconds), seconds / length, seconds < 300, nowFraction);
        }

        if (next is not null)
        {
            var seconds = (int)Math.Ceiling((next.StartAt(date) - localNow).TotalSeconds);
            return new(CountdownStatus.Next, null, next, next.Title, next.RangeLabel,
                FormatRemaining(seconds), 1, false, nowFraction);
        }

        return new(CountdownStatus.Idle, null, null, CoreText.Get("NoRemainingBlocks"), "--:--", "00:00", 0, false, nowFraction);
    }

    public static double GetTimelineFraction(TimeOnly time) =>
        Math.Clamp((time.ToTimeSpan().TotalHours - 6) / 18, 0, 1);

    public static BlockStatus GetBlockStatus(TimeBlock block, DateTime localNow)
    {
        var date = DateOnly.FromDateTime(localNow);
        if (localNow < block.StartAt(date))
            return BlockStatus.Waiting;
        return localNow < block.EndAt(date) ? BlockStatus.Active : BlockStatus.Past;
    }

    internal static bool TryCreateBlock(
        DateOnly date, string startText, string endText, string title,
        [NotNullWhen(true)] out TimeBlock? block, out string? error)
    {
        block = null;
        title = title.Trim();
        if (title.Length == 0)
        {
            error = CoreText.Get("TitleRequired");
            return false;
        }

        if (!TryParseMinutes(startText, 23, out var start))
        {
            error = CoreText.Get("InvalidStartTime");
            return false;
        }

        if (!TryParseMinutes(endText, 47, out var end))
        {
            error = CoreText.Get("InvalidEndTime");
            return false;
        }

        if (end <= start)
        {
            error = CoreText.Get("EndBeforeStart");
            return false;
        }

        const int minutesPerDay = 24 * 60;
        if (end - start > minutesPerDay)
        {
            error = CoreText.Get("BlockDurationLimit");
            return false;
        }

        block = new(Guid.NewGuid(), TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(start)),
            TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(end % minutesPerDay)), title, end >= minutesPerDay, date);
        error = null;
        return true;
    }

    internal static bool Intersects(TimeBlock left, TimeBlock right, DateOnly fallbackDate) =>
        left.StartAt(fallbackDate) < right.EndAt(fallbackDate) && right.StartAt(fallbackDate) < left.EndAt(fallbackDate);

    internal static string FormatRemaining(int seconds)
    {
        var hours = seconds / 3600;
        var minutes = seconds / 60 % 60;
        var secondPart = seconds % 60;
        return hours > 0
            ? FormattableString.Invariant($"{hours}:{minutes:00}:{secondPart:00}")
            : FormattableString.Invariant($"{minutes:00}:{secondPart:00}");
    }

    private static bool TryParseMinutes(string text, int maximumHour, out int minutes)
    {
        var value = text.AsSpan().Trim();
        minutes = 0;
        if (value.Length != 5 || value[2] != ':'
            || !int.TryParse(value[..2], NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour > maximumHour
            || !int.TryParse(value[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute >= 60)
            return false;

        minutes = hour * 60 + minute;
        return true;
    }
}
