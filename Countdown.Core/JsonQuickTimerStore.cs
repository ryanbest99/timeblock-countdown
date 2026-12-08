using System.Text.Json;
using System.Text.Json.Serialization;

namespace Countdown.Core;

public enum QuickTimerStatus { InProgress, Completed, Stopped }

public sealed record QuickTimerBlock(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Title,
    [property: JsonRequired] DateTimeOffset StartedAt,
    [property: JsonRequired] DateTimeOffset PlannedEndAt,
    [property: JsonRequired] DateTimeOffset? EndedAt,
    [property: JsonRequired] QuickTimerStatus Status);

public sealed class JsonQuickTimerStore(string? directoryPath = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<QuickTimerStatus>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public string FilePath { get; } = Path.Combine(
        Path.GetFullPath(directoryPath ?? JsonScheduleStore.DefaultDirectoryPath), "quick-timers.json");

    internal Mutex? TryAcquireActiveTimer()
    {
        var lease = new Mutex(true, "TimeBlockCountdownQuickTimer-" + AtomicJsonFile.PathKey(FilePath), out var acquired);
        if (acquired)
            return lease;

        lease.Dispose();
        return null;
    }

    internal IReadOnlyList<QuickTimerBlock> Read() => Update(records => records);

    internal IReadOnlyList<QuickTimerBlock> Update(Func<IReadOnlyList<QuickTimerBlock>, IReadOnlyList<QuickTimerBlock>> change) =>
        AtomicJsonFile.WithWriteLock(FilePath, "QuickTimerWriteBusy", () =>
        {
            var contents = AtomicJsonFile.ReadIfPresent(FilePath);
            var records = contents is null ? Array.Empty<QuickTimerBlock>() : Deserialize(contents);
            var updated = change(records);
            if (!ReferenceEquals(updated, records))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                AtomicJsonFile.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions), contents is not null);
            }

            return updated;
        });

    private static QuickTimerBlock[] Deserialize(byte[] contents)
    {
        var records = JsonSerializer.Deserialize<QuickTimerBlock[]>(contents, JsonOptions)
            ?? throw new InvalidDataException(CoreText.Get("InvalidQuickTimerHistory"));
        var ids = new HashSet<Guid>();
        foreach (var record in records)
        {
            if (record is null || record.Id == Guid.Empty || !ids.Add(record.Id) || string.IsNullOrWhiteSpace(record.Title)
                || record.PlannedEndAt <= record.StartedAt || record.PlannedEndAt - record.StartedAt > TimeSpan.FromDays(1)
                || (record.Status == QuickTimerStatus.InProgress) != (record.EndedAt is null)
                || record.EndedAt < record.StartedAt
                || (record.Status == QuickTimerStatus.Completed && record.EndedAt != record.PlannedEndAt))
            {
                throw new InvalidDataException(CoreText.Get("InvalidQuickTimerHistory"));
            }
        }

        return records;
    }
}
