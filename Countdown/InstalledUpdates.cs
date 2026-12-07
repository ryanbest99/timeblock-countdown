using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Countdown;

internal sealed class InstalledUpdates(string version, IVelopackLocator locator) : IDisposable
{
    private static readonly Regex GitHubRepository = new(
        @"\Ahttps://github\.com/[a-z0-9-]+/[a-z0-9_.-]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly CancellationTokenSource lifetime = new();
    private UpdateManager? manager;
    private VelopackAsset? ready;
    private bool busy;
    private bool disposed;

    public event Action? Changed;
    public string Version { get; } = version;
    public string Status { get; private set; } = "업데이트 확인 대기 중";
    public bool CanCheck => !disposed && !busy && ready is null;
    public bool CanApply => !disposed && !busy && ready is not null;

    public async Task CheckAsync()
    {
        if (!CanCheck)
            return;

        busy = true;
        SetStatus("업데이트 확인 중…");
        var token = lifetime.Token;

        try
        {
            var updateManager = manager ?? await Task.Run(CreateManager, token);
            token.ThrowIfCancellationRequested();
            manager = updateManager;

            var pending = await Task.Run(() => updateManager.UpdatePendingRestart, token);
            token.ThrowIfCancellationRequested();
            if (pending is not null)
            {
                SetReady(pending);
                return;
            }

            var update = await Task.Run(updateManager.CheckForUpdatesAsync, token);
            token.ThrowIfCancellationRequested();
            if (update is null)
            {
                Status = "최신 버전을 사용 중입니다.";
                return;
            }

            SetStatus($"{update.TargetFullRelease.Version} 다운로드 중…");
            await Task.Run(() => updateManager.DownloadUpdatesAsync(update, cancelToken: token), token);
            token.ThrowIfCancellationRequested();
            SetReady(update.TargetFullRelease);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The app is exiting.
        }
        catch (Exception error)
        {
            Status = $"업데이트 확인 또는 다운로드에 실패했습니다. {error.Message}";
        }
        finally
        {
            busy = false;
            if (!disposed)
                Changed?.Invoke();
        }
    }

    public bool TryApplyAndRestart()
    {
        if (!CanApply || manager is null)
            return false;

        busy = true;
        SetStatus("업데이트를 설치하고 Countdown을 다시 시작합니다…");
        try
        {
            manager.ApplyUpdatesAndRestart(ready);
            return true;
        }
        catch (Exception error)
        {
            busy = false;
            SetStatus($"업데이트 설치를 시작하지 못했습니다. {error.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private UpdateManager CreateManager()
    {
        var sourcePath = Path.Combine(AppContext.BaseDirectory, "update-source.txt");
        var config = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(sourcePath));
        using var reader = new StringReader(config.TrimStart('\uFEFF'));
        var sourceText = reader.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(sourceText) || reader.ReadLine() is not null)
            throw new InvalidDataException("update-source.txt에 업데이트 주소를 한 줄로 입력해야 합니다.");

        IUpdateSource source;
        if (GitHubRepository.IsMatch(sourceText) && Path.GetFileName(sourceText) is not ("." or ".."))
        {
            source = new GithubSource(sourceText, accessToken: null, prerelease: false);
        }
        else if (sourceText.Length >= 3 && char.IsAsciiLetter(sourceText[0]) && sourceText[1] == ':'
            && Path.IsPathFullyQualified(sourceText))
        {
            source = new SimpleFileSource(new DirectoryInfo(sourceText));
        }
        else
        {
            throw new InvalidDataException("업데이트 주소는 공개 GitHub 저장소 주소 또는 로컬 폴더의 절대 경로여야 합니다.");
        }

        return new UpdateManager(source, locator: locator);
    }

    private void SetReady(VelopackAsset package)
    {
        ready = package;
        Status = $"{package.Version} 업데이트를 설치할 수 있습니다.";
    }

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
