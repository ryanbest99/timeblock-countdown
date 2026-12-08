namespace Countdown.Core;

public enum TodayBlockStatus { Planned, InProgress, Completed, StoppedEarly, Overtime }

public sealed record TodayBlock(
    Guid Id,
    string Title,
    DateOnly Date,
    DateTimeOffset Start,
    DateTimeOffset PlannedEnd,
    DateTimeOffset? ActualEnd,
    TodayBlockStatus Status,
    bool IsQuick)
{
    public DateTimeOffset DisplayEnd => GetDisplayEnd(PlannedEnd, ActualEnd, Status);

    internal static DateTimeOffset GetDisplayEnd(DateTimeOffset plannedEnd, DateTimeOffset? actualEnd, TodayBlockStatus status) =>
        status == TodayBlockStatus.Overtime ? actualEnd ?? plannedEnd : plannedEnd;
}

public sealed record TodayTaskTotal(string Title, TimeSpan Focused, int Count);

public sealed record TodaySummary(
    TimeSpan Focused,
    int FinishedCount,
    int CompletedCount,
    TimeSpan Overtime,
    IReadOnlyList<TodayTaskTotal> Tasks);

public sealed record TodayDay(DateOnly Date, IReadOnlyList<TodayBlock> Blocks, TodaySummary Summary, string? LoadError);

public static class TodayProjection
{
    public static TodayDay Build(DateOnly date, IReadOnlyList<TimeBlock> scheduled, IReadOnlyList<QuickTimerBlock> quickRecords,
        DateTimeOffset now, string? loadError = null, bool includeCarryovers = false)
    {
        var blocks = new List<TodayBlock>();
        var localZone = TimeZoneInfo.Local;
        var localNow = now.LocalDateTime;
        foreach (var block in scheduled)
        {
            var owner = block.OriginDate ?? date;
            var start = block.StartAt(owner);
            var end = block.EndAt(owner);
            if (!IsVisible(owner, end, date, includeCarryovers))
                continue;

            var status = start <= localNow && localNow < end ? TodayBlockStatus.InProgress : TodayBlockStatus.Planned;
            blocks.Add(new TodayBlock(block.Id, block.Title, owner,
                new DateTimeOffset(start, localZone.GetUtcOffset(start)), new DateTimeOffset(end, localZone.GetUtcOffset(end)),
                null, status, IsQuick: false));
        }

        foreach (var record in quickRecords)
        {
            var owner = DateOnly.FromDateTime(record.StartedAt.DateTime);
            var status = GetQuickStatus(record);
            var displayEnd = TodayBlock.GetDisplayEnd(record.PlannedEndAt, record.EndedAt, status);
            if (IsVisible(owner, displayEnd.DateTime, date, includeCarryovers))
                blocks.Add(new TodayBlock(record.Id, record.Title, owner, record.StartedAt, record.PlannedEndAt,
                    record.EndedAt, status, IsQuick: true));
        }

        var sorted = blocks.OrderBy(block => block.Start.DateTime).ToArray();
        return new TodayDay(date, Array.AsReadOnly(sorted), Summarize(date, sorted, now), loadError);
    }

    private static bool IsVisible(DateOnly owner, DateTime displayEnd, DateOnly view, bool includeCarryovers) =>
        owner == view || (includeCarryovers && owner < view && displayEnd > view.ToDateTime(TimeOnly.MinValue));

    private static TodayBlockStatus GetQuickStatus(QuickTimerBlock block) => block.Status switch
    {
        QuickTimerStatus.InProgress => TodayBlockStatus.InProgress,
        _ when block.EndedAt > block.PlannedEndAt => TodayBlockStatus.Overtime,
        QuickTimerStatus.Stopped => TodayBlockStatus.StoppedEarly,
        _ => TodayBlockStatus.Completed
    };

    private static TodaySummary Summarize(DateOnly date, IEnumerable<TodayBlock> blocks, DateTimeOffset now)
    {
        var focused = TimeSpan.Zero;
        var overtime = TimeSpan.Zero;
        var finished = 0;
        var completed = 0;
        var byTask = new Dictionary<string, TodayTaskTotal>(StringComparer.Ordinal);

        foreach (var block in blocks)
        {
            if (!block.IsQuick || block.Date != date)
                continue;

            if (block.Status != TodayBlockStatus.InProgress)
                finished++;
            if (block.Status is TodayBlockStatus.Completed or TodayBlockStatus.Overtime)
                completed++;

            if (block.Status == TodayBlockStatus.Overtime && block.ActualEnd is { } actualEnd)
                overtime += actualEnd - block.PlannedEnd;

            var end = block.ActualEnd ?? (now < block.PlannedEnd ? now : block.PlannedEnd);
            var elapsed = end - block.Start;
            if (elapsed <= TimeSpan.Zero)
                continue;

            focused += elapsed;
            if (byTask.TryGetValue(block.Title, out var task))
                byTask[block.Title] = task with { Focused = task.Focused + elapsed, Count = task.Count + 1 };
            else
                byTask[block.Title] = new TodayTaskTotal(block.Title, elapsed, 1);
        }

        var tasks = byTask.Values.OrderByDescending(task => task.Focused).ThenBy(task => task.Title, StringComparer.Ordinal).ToArray();
        return new TodaySummary(focused, finished, completed, overtime, Array.AsReadOnly(tasks));
    }
}
