namespace Countdown.Core;

public sealed class ScheduledCompletion
{
    private readonly HashSet<(Guid Id, DateTime End)> completed = [];
    private Watch? watch;

    public string? Observe(TimeBlock? displayedBlock, DateTime now, bool observeForAlarm = true)
    {
        if (!observeForAlarm)
        {
            watch = null;
            return null;
        }

        var previous = watch;
        watch = GetActiveWatch(displayedBlock, now);
        if (previous is { } ending && now >= ending.End && completed.Add((ending.Id, ending.End)))
            return ending.Title;

        return null;
    }

    public void Forget(Guid id)
    {
        if (watch?.Id == id)
            watch = null;
    }

    private static Watch? GetActiveWatch(TimeBlock? block, DateTime now)
    {
        if (block is null)
            return null;

        var date = DateOnly.FromDateTime(now);
        var start = block.StartAt(date);
        var end = block.EndAt(date);
        return start <= now && now < end ? new Watch(block.Id, end, block.Title) : null;
    }

    private readonly record struct Watch(Guid Id, DateTime End, string Title);
}
