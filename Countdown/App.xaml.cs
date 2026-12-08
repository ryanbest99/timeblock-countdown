using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Countdown.Core;
using Velopack;
using Velopack.Locators;

namespace Countdown;

public partial class App : Application
{
    private const string DesktopShortcut = "--desktop-shortcut";
    private readonly DaySchedule schedule = new(new JsonScheduleStore());
    private readonly QuickCountdown quickCountdown = new(store: new JsonQuickTimerStore());
    private readonly ScheduledCompletion scheduledCompletion = new();
    private readonly CompletionSound completionSound = new();
    private readonly DispatcherTimer clock = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private readonly DispatcherTimer updatePoll = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromHours(6)
    };
    private WidgetWindow widget = null!;
    private SettingsWindow? settings;
    private PublishedInstance? publishedInstance;
    private Mutex? installedInstance;
    private InstalledUpdates? updates;
    private string? alarmTitle;
    private bool countdownActive;

    [STAThread]
    private static void Main()
    {
        var displayCulture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentUICulture = displayCulture;
        CultureInfo.CurrentUICulture = displayCulture;

        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        widget = new WidgetWindow();
        try
        {
            if (!TryStartInstance(e.Args))
            {
                Shutdown();
                return;
            }
        }
        catch (InvalidOperationException error)
        {
            MessageBox.Show(UiText.Format("AppStartupFailed", error.Message), "Countdown",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        quickCountdown.LoadHistory();
        MainWindow = widget;
        widget.ExitRequested += (_, _) => Shutdown();
        widget.SettingsRequested += (_, _) =>
        {
            if (alarmTitle is not null)
            {
                DismissAlarm();
            }
            else
            {
                OpenSettings();
            }
        };
        Update(DateTime.Now);
        widget.Show();

        clock.Tick += (_, _) => Update(DateTime.Now);
        clock.Start();
        if (updates is not null)
        {
            updates.Changed += RenderUpdates;
            updatePoll.Tick += (_, _) => CheckForUpdates();
            updatePoll.Start();
            CheckForUpdates();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        updatePoll.Stop();
        updates?.Dispose();
        clock.Stop();
        quickCountdown.Dispose();
        completionSound.Dispose();
        publishedInstance?.Dispose();
        installedInstance?.ReleaseMutex();
        installedInstance?.Dispose();
        base.OnExit(e);
    }

    private bool TryStartInstance(string[] arguments)
    {
        var locator = VelopackLocator.Current;
        if (locator.CurrentlyInstalledVersion is { } version && locator.RootAppDir is { } directory
            && File.Exists(locator.UpdateExePath))
        {
            installedInstance = TryAcquireInstalledInstance(directory);
            if (installedInstance is null)
                return false;

            updates = new InstalledUpdates(version.ToString(), locator);
            return true;
        }

        var replaceOlder = arguments.Contains(DesktopShortcut, StringComparer.Ordinal);
        return PublishedInstance.TryStart(Environment.ProcessPath, replaceOlder,
            () => Dispatcher.InvokeAsync(() => Shutdown(), DispatcherPriority.Send), out publishedInstance);
    }

    private static Mutex? TryAcquireInstalledInstance(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        Mutex? mutex = null;
        var acquired = false;
        try
        {
            mutex = new Mutex(false, $@"Local\Countdown.installed.{key}");
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            return acquired ? mutex : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            throw new InvalidOperationException(UiText.Format("AppInstalledInstanceCheckFailed", error.Message), error);
        }
        finally
        {
            if (!acquired)
                mutex?.Dispose();
        }
    }

    private void OpenSettings()
    {
        if (settings is not null)
        {
            settings.Activate();
            return;
        }

        widget.SetSettingsOpen(true);
        var window = new SettingsWindow(AddBlock, DeleteBlock, StartQuick, StopQuick, DismissAlarm,
            CheckForUpdates, ApplyUpdate, RepeatQuick) { Topmost = true };
        settings = window;
        window.Closed += (_, _) =>
        {
            settings = null;
            widget.SetSettingsOpen(false);
        };

        Update(DateTime.Now);
        window.Show();
        window.Activate();
    }

    private void AddBlock(string start, string end, string title)
    {
        var now = DateTime.Now;
        schedule.Refresh(DateOnly.FromDateTime(now));
        var saved = schedule.TryAdd(start, end, title, out var error);
        Update(now);
        if (saved)
        {
            settings?.ResetDraft();
        }
        else if (error is not null && schedule.LoadError is null)
        {
            settings?.ShowInputError(error);
        }
    }

    private void DeleteBlock(Guid id)
    {
        var now = DateTime.Now;
        schedule.Refresh(DateOnly.FromDateTime(now));
        if (schedule.TryDelete(id, out var error))
        {
            scheduledCompletion.Forget(id);
        }
        Update(now);
        if (schedule.LoadError is null)
        {
            settings?.ShowInputError(error ?? string.Empty);
        }
    }

    private void StartQuick(string title, string minutes)
    {
        var started = quickCountdown.TryStart(title, minutes, out var error);
        RenderQuickStart(started, error);
    }

    private void RepeatQuick(Guid id)
    {
        var started = quickCountdown.TryRepeat(id, out var error);
        if (started && alarmTitle is not null)
        {
            DismissAlarm();
            return;
        }

        RenderQuickStart(started, error);
    }

    private void RenderQuickStart(bool started, string? error)
    {
        Update(DateTime.Now);
        if (!started && error is not null && error != quickCountdown.StorageError)
            settings?.ShowQuickError(error);
    }

    private void StopQuick()
    {
        quickCountdown.Stop();
        Update(DateTime.Now);
    }

    private void DismissAlarm()
    {
        if (alarmTitle is null)
        {
            return;
        }

        completionSound.Stop();
        alarmTitle = null;
        Update(DateTime.Now, suppressAlarm: true);
    }

    private void CheckForUpdates()
    {
        if (updates is not null)
            _ = updates.CheckAsync();
    }

    private void ApplyUpdate()
    {
        if (updates?.CanApply != true)
            return;

        // Sample through the usual render path so an alarm due at this instant is still raised.
        Update(DateTime.Now);
        if (countdownActive)
            return;

        clock.Stop();
        completionSound.Stop();
        if (!updates.TryApplyAndRestart())
            clock.Start();
    }

    private void RenderUpdates()
    {
        if (settings is null || updates is null)
            return;

        var status = updates.Status;
        if (updates.CanApply && countdownActive)
            status = UiText.Format("AppUpdateWaitingForTimer", status);

        settings.RenderUpdates(updates.Version, status, updates.CanCheck, updates.CanApply && !countdownActive);
    }

    private void Update(DateTime now, bool suppressAlarm = false)
    {
        schedule.Refresh(DateOnly.FromDateTime(now));
        var state = CountdownRules.Calculate(schedule.Blocks, now);
        var quick = quickCountdown.GetState(out var completedQuickTitle);
        var completedBlockTitle = scheduledCompletion.Observe(state.Current, now,
            observeForAlarm: quick is null && completedQuickTitle is null && alarmTitle is null);
        if (!suppressAlarm && alarmTitle is null && (completedQuickTitle ?? completedBlockTitle) is { } completedTitle)
        {
            alarmTitle = completedTitle;
            completionSound.Start();
        }

        countdownActive = state.Current is not null || quick is not null || alarmTitle is not null;
        widget.Render(state, schedule.Blocks, now, schedule.LoadError is not null, quick, alarmTitle);
        if (settings is { } window)
        {
            var storageError = schedule.LoadError ?? schedule.AdjacentLoadError;
            if (quickCountdown.StorageError is { } quickError)
                storageError = storageError is null ? quickError : storageError + Environment.NewLine + quickError;
            window.Render(now, schedule.Blocks, state.RemainingText, storageError, quickCountdown.Records);
            window.RenderQuick(quick);
            window.RenderAlarm(alarmTitle);
        }
        RenderUpdates();
    }
}
