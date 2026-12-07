using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Countdown.Core;

public sealed class JsonScheduleStore(string? directoryPath = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string DefaultDirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "TimeBlockCountdown");

    public string DirectoryPath { get; } = Path.GetFullPath(directoryPath ?? DefaultDirectoryPath);

    public string GetFilePath(DateOnly date) =>
        Path.Combine(DirectoryPath, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");

    internal ScheduleSnapshot Load(DateOnly date)
    {
        var contents = ReadIfPresent(GetFilePath(date));
        if (contents is null)
            return ScheduleSnapshot.Empty;

        var blocks = JsonSerializer.Deserialize<TimeBlock[]>(contents.AsSpan(), JsonOptions)
            ?? throw new InvalidDataException(CoreText.Get("NullScheduleData"));
        var ids = new HashSet<Guid>();
        for (var index = 0; index < blocks.Length; index++)
        {
            var block = blocks[index];
            if (block is null || block.Id == Guid.Empty || !ids.Add(block.Id)
                || string.IsNullOrWhiteSpace(block.Title)
                || (block.EndsNextDay ? date == DateOnly.MaxValue || block.End > block.Start : block.End <= block.Start)
                || block.Start.Ticks % TimeSpan.TicksPerMinute != 0 || block.End.Ticks % TimeSpan.TicksPerMinute != 0)
                throw new InvalidDataException(CoreText.Get("InvalidScheduleData"));

            blocks[index] = block with { OriginDate = date };
        }

        Array.Sort(blocks, (left, right) => left.Start.CompareTo(right.Start));
        for (var index = 1; index < blocks.Length; index++)
        {
            if (blocks[index - 1].EndsNextDay || blocks[index].Start < blocks[index - 1].End)
                throw new InvalidDataException(CoreText.Get("OverlappingScheduleData"));
        }

        return new(Array.AsReadOnly(blocks), contents);
    }

    internal T WithWriteLock<T>(Func<T> write)
    {
        var lockPath = Path.TrimEndingDirectorySeparator(DirectoryPath).ToUpperInvariant();
        var lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockPath)));
        using var gate = new Mutex(false, "TimeBlockCountdown-" + lockName);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException(CoreText.Get("ScheduleWriteBusy"));
        }
        catch (AbandonedMutexException)
        {
            // A previous process exited during a write. The revision check still applies.
        }

        try
        {
            return write();
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    internal ScheduleSnapshot Save(DateOnly date, TimeBlock[] blocks, byte[]? expectedContents)
    {
        var path = GetFilePath(date);
        Directory.CreateDirectory(DirectoryPath);
        var existingContents = ReadIfPresent(path);
        if ((existingContents is null) != (expectedContents is null)
            || !existingContents.AsSpan().SequenceEqual(expectedContents))
            throw new IOException(CoreText.Get("ScheduleFileChanged"));

        var contents = JsonSerializer.SerializeToUtf8Bytes(blocks, JsonOptions);
        WriteAtomically(path, contents, existingContents is not null);
        return new(Array.AsReadOnly(blocks), contents);
    }

    private static byte[]? ReadIfPresent(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void WriteAtomically(string path, byte[] contents, bool overwrite)
    {
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var temporaryCreated = false;
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                file.Write(contents);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite);
            temporaryCreated = false;
        }
        finally
        {
            if (temporaryCreated)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Keep the original save error. Subsequent writes use a new temporary name.
                }
            }
        }
    }
}

internal sealed record ScheduleSnapshot(IReadOnlyList<TimeBlock> Blocks, byte[]? Contents)
{
    public static ScheduleSnapshot Empty { get; } = new(Array.Empty<TimeBlock>(), null);
}
