using System.Security.Cryptography;
using System.Text;

namespace Countdown.Core;

internal static class AtomicJsonFile
{
    public static string PathKey(string path)
    {
        var normalizedPath = Path.TrimEndingDirectorySeparator(path).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath)));
    }

    public static T WithWriteLock<T>(string scope, string busyMessageKey, Func<T> write)
    {
        using var gate = new Mutex(false, "TimeBlockCountdown-" + PathKey(scope));
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException(CoreText.Get(busyMessageKey));
        }
        catch (AbandonedMutexException)
        {
            // The protected data is re-read before writing after an interrupted process.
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

    public static byte[]? ReadIfPresent(string path)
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

    public static void Write(string path, byte[] contents, bool overwrite)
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
