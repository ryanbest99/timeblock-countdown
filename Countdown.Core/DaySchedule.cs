using System.Text.Json;

namespace Countdown.Core;

public sealed class DaySchedule(JsonScheduleStore store)
{
    private ScheduleSnapshot today = ScheduleSnapshot.Empty;
    private ScheduleSnapshot previous = ScheduleSnapshot.Empty;

    public DateOnly? Date { get; private set; }
    public IReadOnlyList<TimeBlock> Blocks { get; private set; } = Array.Empty<TimeBlock>();
    public string? LoadError { get; private set; }
    public string? AdjacentLoadError { get; private set; }

    public void Refresh(DateOnly date)
    {
        if (Date == date)
            return;

        Date = date;
        today = ReadSnapshot(date, out var loadError);
        previous = ReadPrevious(date, out var adjacentError);
        LoadError = loadError;
        AdjacentLoadError = adjacentError;
        UpdateVisibleBlocks(date);
    }

    public bool TryAdd(string start, string end, string title, out string? error)
    {
        error = LoadError;
        if (Date is not { } date)
        {
            error = "오늘의 일정을 아직 불러오지 못했습니다.";
            return false;
        }

        if (error is not null || !CountdownRules.TryCreateBlock(date, start, end, title, out var block, out error))
            return false;

        return TryWrite(date, () => AddWhileLocked(date, block), out error);
    }

    public bool TryDelete(Guid id, out string? error)
    {
        var block = Blocks.FirstOrDefault(item => item.Id == id);
        if (Date is not { } date || block is null)
        {
            error = LoadError ?? "삭제할 블록을 찾지 못했습니다.";
            return false;
        }

        var ownerDate = block.OriginDate ?? date;
        return TryWrite(ownerDate, () =>
        {
            var source = ownerDate == date ? today : previous;
            var updated = source.Blocks.Where(item => item.Id != id).ToArray();
            var saved = store.Save(ownerDate, updated, source.Contents);
            if (ownerDate == date)
                today = saved;
            else
                previous = saved;

            UpdateVisibleBlocks(date);
            return null;
        }, out error);
    }

    private string? AddWhileLocked(DateOnly date, TimeBlock block)
    {
        var latestPrevious = ReadPrevious(date, out var previousError);
        AdjacentLoadError = previousError;
        if (previousError is not null)
            return previousError;

        previous = latestPrevious;
        UpdateVisibleBlocks(date);

        var next = ScheduleSnapshot.Empty;
        if (block.EndsNextDay)
        {
            if (date == DateOnly.MaxValue)
                return "다음 날의 일정은 저장할 수 없어요.";

            if (block.End != TimeOnly.MinValue)
            {
                next = ReadSnapshot(date.AddDays(1), out var nextError);
                if (nextError is not null)
                    return nextError;
            }
        }

        if (Blocks.Concat(next.Blocks).Any(item => CountdownRules.Intersects(item, block, date)))
            return "다른 블록과 시간이 겹쳐요.";

        var updated = today.Blocks.Append(block).OrderBy(item => item.Start).ToArray();
        today = store.Save(date, updated, today.Contents);
        UpdateVisibleBlocks(date);
        return null;
    }

    private void UpdateVisibleBlocks(DateOnly date)
    {
        var start = date.ToDateTime(TimeOnly.MinValue);
        var carryovers = previous.Blocks.Where(block => block.EndAt(date) > start);
        Blocks = Array.AsReadOnly(carryovers.Concat(today.Blocks).ToArray());
    }

    private ScheduleSnapshot ReadPrevious(DateOnly date, out string? error)
    {
        if (date > DateOnly.MinValue)
            return ReadSnapshot(date.AddDays(-1), out error);

        error = null;
        return ScheduleSnapshot.Empty;
    }

    private ScheduleSnapshot ReadSnapshot(DateOnly date, out string? error)
    {
        error = null;
        try
        {
            return store.Load(date);
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            error = $"일정 파일을 읽지 못했습니다. {exception.Message}{Environment.NewLine}{store.GetFilePath(date)}";
            return ScheduleSnapshot.Empty;
        }
    }

    private bool TryWrite(DateOnly date, Func<string?> write, out string? error)
    {
        try
        {
            error = store.WithWriteLock(write);
            return error is null;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            error = $"일정 파일을 저장하지 못했습니다. {exception.Message}{Environment.NewLine}{store.GetFilePath(date)}";
            return false;
        }
    }

    private static bool IsStorageError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
}
