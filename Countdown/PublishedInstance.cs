using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Countdown;

internal sealed class PublishedInstance : IDisposable
{
    private const int LaunchTimeoutMilliseconds = 15_000;
    private const int GracefulTimeoutMilliseconds = 5_000;
    private const int LegacyExitTimeoutMilliseconds = 3_000;
    private readonly Mutex lifetime;
    private readonly EventWaitHandle shutdown;
    private readonly RegisteredWaitHandle wait;
    private bool disposed;

    private PublishedInstance(Mutex lifetime, string eventName, Action requestShutdown)
    {
        this.lifetime = lifetime;
        shutdown = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        try
        {
            wait = ThreadPool.RegisterWaitForSingleObject(shutdown,
                (_, _) => requestShutdown(), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch
        {
            shutdown.Dispose();
            throw;
        }
    }

    public static bool TryStart(string? executablePath, bool replaceOlder, Action requestShutdown,
        out PublishedInstance? instance)
    {
        instance = null;
        var location = ReadLocation(executablePath);
        if (location is null)
            return true;

        try
        {
            var installationKey = PathKey(location.InstallationDirectory);
            using var launch = new Mutex(false, $@"Local\Countdown.launch.{installationKey}");
            if (!Acquire(launch, LaunchTimeoutMilliseconds))
                throw new InvalidOperationException(UiText.Get("InstanceStarting"));

            try
            {
                return TryStartWhileLocked(location, installationKey, replaceOlder, requestShutdown, out instance);
            }
            finally
            {
                launch.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException
            or WaitHandleCannotBeOpenedException)
        {
            throw new InvalidOperationException(UiText.Format("InstanceCheckFailed", error.Message), error);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        wait.Unregister(null);
        shutdown.Dispose();
        ReleaseLifetime(lifetime);
    }

    private static bool TryStartWhileLocked(PublishedLocation location, string installationKey, bool replaceOlder,
        Action requestShutdown, out PublishedInstance? instance)
    {
        instance = null;
        var lifetime = new Mutex(false, $@"Local\Countdown.build.{PathKey(location.ExecutablePath)}");
        var ownsLifetime = false;
        PublishedInstance? candidate = null;
        try
        {
            ownsLifetime = Acquire(lifetime, 0);
            if (!ownsLifetime)
                return false;

            candidate = new PublishedInstance(lifetime, ShutdownEventName(installationKey, Environment.ProcessId),
                requestShutdown);
            if (replaceOlder && location.PublishedAt is { } publishedAt
                && !ReplaceOlder(location, installationKey, publishedAt))
                return false;

            instance = candidate;
            return true;
        }
        finally
        {
            if (instance is null)
            {
                if (candidate is not null)
                    candidate.Dispose();
                else if (ownsLifetime)
                    ReleaseLifetime(lifetime);
                else
                    lifetime.Dispose();
            }
        }
    }

    private static bool ReplaceOlder(PublishedLocation location, string installationKey, DateTime publishedAt)
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("Countdown");
        try
        {
            var older = new List<(Process Process, string ExecutablePath)>();
            foreach (var process in processes)
            {
                var other = ReadVerifiedSibling(process, current, location);
                if (other is null)
                    continue;

                var eventName = ShutdownEventName(installationKey, process.Id);
                if (other.PublishedAt > publishedAt && EventWaitHandle.TryOpenExisting(eventName, out var newerSignal))
                {
                    newerSignal.Dispose();
                    return false;
                }

                if (other.PublishedAt is null || other.PublishedAt <= publishedAt)
                    older.Add((process, other.ExecutablePath));
            }

            foreach (var (process, executablePath) in older)
                StopOlder(process, ShutdownEventName(installationKey, process.Id), executablePath);

            return true;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static PublishedLocation? ReadVerifiedSibling(Process candidate, Process current, PublishedLocation location)
    {
        try
        {
            if (candidate.Id == current.Id || candidate.SessionId != current.SessionId)
                return null;

            // Retain the same process handle through path verification and any later exit request.
            _ = candidate.SafeHandle;
            var other = ReadLocation(candidate.MainModule?.FileName);
            return other is not null && !candidate.HasExited
                && PathEquals(other.InstallationDirectory, location.InstallationDirectory)
                && !PathEquals(other.ExecutablePath, location.ExecutablePath) ? other : null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void StopOlder(Process process, string eventName, string executablePath)
    {
        try
        {
            if (process.HasExited)
                return;

            if (EventWaitHandle.TryOpenExisting(eventName, out var signal))
            {
                using (signal)
                {
                    if (!signal.Set() || !process.WaitForExit(GracefulTimeoutMilliseconds))
                        throw new InvalidOperationException(UiText.Get("InstanceShutdownNotAcknowledged"));
                }
                return;
            }

            // Pre-upgrade builds have no shutdown event. Only the verified, held process is terminated.
            if (!process.WaitForExit(250))
            {
                process.Kill();
                if (!process.WaitForExit(LegacyExitTimeoutMilliseconds))
                    throw new InvalidOperationException(UiText.Get("InstanceDidNotExit"));
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            throw new InvalidOperationException(
                UiText.Format("InstanceCloseFailed", executablePath, error.Message),
                error);
        }
    }

    private static PublishedLocation? ReadLocation(string? executablePath)
    {
        if (string.IsNullOrEmpty(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return null;

        var path = Path.GetFullPath(executablePath);
        if (!PathEquals(Path.GetFileName(path), "Countdown.exe"))
            return null;

        var folder = Directory.GetParent(path);
        if (folder is null)
            return null;

        var releases = folder.Parent;
        var bin = releases?.Parent;
        var application = bin?.Parent;
        if (PathEquals(releases?.Name, "releases") && PathEquals(bin?.Name, "bin")
            && application is not null && PathEquals(application.Name, "Countdown")
            && TryReadReleaseTimestamp(folder.Name, out var publishedAt))
            return new PublishedLocation(path, application.FullName, publishedAt);

        var runtime = folder.Parent;
        var framework = runtime?.Parent;
        var configuration = framework?.Parent;
        bin = configuration?.Parent;
        application = bin?.Parent;
        if (IsLegacyFolder(folder.Name) && PathEquals(runtime?.Name, "win-x64")
            && PathEquals(framework?.Name, "net10.0-windows") && PathEquals(configuration?.Name, "Release")
            && PathEquals(bin?.Name, "bin") && application is not null && PathEquals(application.Name, "Countdown"))
            return new PublishedLocation(path, application.FullName, null);

        return null;
    }

    private static bool TryReadReleaseTimestamp(string name, out DateTime publishedAt)
    {
        publishedAt = default;
        return name.Length == 24 && name[15] == '-' && name.Skip(16).All(Uri.IsHexDigit)
            && DateTime.TryParseExact(name.AsSpan(0, 15), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out publishedAt);
    }

    private static bool IsLegacyFolder(string name) => PathEquals(name, "publish")
        || PathEquals(name, "publish-quick-timer") || PathEquals(name, "publish-quick-title");

    private static bool Acquire(Mutex mutex, int milliseconds)
    {
        try
        {
            return mutex.WaitOne(milliseconds);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private static void ReleaseLifetime(Mutex lifetime)
    {
        lifetime.ReleaseMutex();
        lifetime.Dispose();
    }

    private static string ShutdownEventName(string installationKey, int processId) =>
        FormattableString.Invariant($@"Local\Countdown.shutdown.{installationKey}.{processId}");

    private static string PathKey(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    private static bool PathEquals(string? left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed record PublishedLocation(string ExecutablePath, string InstallationDirectory, DateTime? PublishedAt);
}
