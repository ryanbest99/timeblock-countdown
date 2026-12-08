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
    private readonly DaySchedule schedule;
    private readonly DaySchedule planner;
    private readonly QuickCountdown quickCountdown = new(store: new JsonQuickTimerStore());
    private readonly ScheduledCompletion scheduledCompletion = new();
    private readonly CompletionSound completionSound = new();
    private readonly Dictionary<DateOnly, (IReadOnlyList<TimeBlock> Blocks, string? Error)> observedDays = [];
    private Dictionary<DateOnly, IReadOnlyList<QuickTimerBlock>> quickDays = [];
    private IReadOnlyList<QuickTimerBlock>? projectedQuickRecords;
    private readonly DispatcherTimer clock = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private readonly DispatcherTimer updatePoll = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromHours(6)
    };
    private WidgetWindow widget = null!;
    private TodayWindow? todayWindow;
    private PublishedInstance? publishedInstance;
    private Mutex? installedInstance;
    private InstalledUpdates? updates;
    private string? alarmTitle;
    private bool countdownActive;

    public App()
    {
        var store = new JsonScheduleStore();
        schedule = new DaySchedule(store);
        planner = new DaySchedule(store);
    }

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
                DismissAlarm();
            else
                OpenToday();
        };
        widget.TodayTimelineRequested += (_, _) =>
        {
            if (alarmTitle is not null)
                DismissAlarm();
            else if (todayWindow is not null)
                todayWindow.Close();
            else
                OpenToday();
        };
        widget.StopQuickRequested += (_, _) => StopQuick();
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

    private void OpenToday()
    {
        if (todayWindow is not null)
        {
            todayWindow.Activate();
            return;
        }

        var window = new TodayWindow(ReadDay, AddBlock, DeleteBlock, StartQuick, StopQuick, RepeatQuick,
            DismissAlarm, CheckForUpdates, ApplyUpdate) { Topmost = true };
        todayWindow = window;
        widget.SetTodayOpen(true);
        window.Closed += (_, _) =>
        {
            todayWindow = null;
            observedDays.Clear();
            widget.SetTodayOpen(false);
        };

        Update(DateTime.Now, agendaChanged: true);
        window.Show();
        window.Activate();
    }

    private TodayDay ReadDay(DateOnly date)
    {
        if (!observedDays.TryGetValue(date, out var selected))
        {
            selected = planner.ReadOwned(date);
            observedDays.Add(date, selected);
        }

        var error = selected.Error ?? (schedule.Date == date ? schedule.AdjacentLoadError : null);
        return TodayProjection.Build(date, selected.Blocks, QuickRecordsFor(date), DateTimeOffset.Now, error);
    }

    private string? AddBlock(DateOnly date, string start, string end, string title)
    {
        planner.Refresh(date, forceReload: true);
        if (!planner.TryAdd(start, end, title, out var error))
            return error;

        RefreshAfterPlanChange(date);
        return null;
    }

    private string? DeleteBlock(DateOnly date, Guid id)
    {
        planner.Refresh(date, forceReload: true);
        if (!planner.TryDelete(id, out var error))
            return error;

        scheduledCompletion.Forget(id);
        RefreshAfterPlanChange(date);
        return null;
    }

    private void RefreshAfterPlanChange(DateOnly editedDate)
    {
        observedDays.Remove(editedDate);
        var now = DateTime.Now;
        schedule.Refresh(DateOnly.FromDateTime(now), forceReload: true);
        Update(now, agendaChanged: true);
    }

    private string? StartQuick(string title, string minutes) =>
        RenderQuickStart(quickCountdown.TryStart(title, minutes, out var error), error);

    private string? RepeatQuick(Guid id) => RenderQuickStart(quickCountdown.TryRepeat(id, out var error), error);

    private string? RenderQuickStart(bool started, string? error)
    {
        if (started && alarmTitle is not null)
            DismissAlarm();
        else
            Update(DateTime.Now);
        return started ? null : error;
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
        if (todayWindow is null || updates is null)
            return;

        var status = updates.Status;
        if (updates.CanApply && countdownActive)
            status = UiText.Format("AppUpdateWaitingForTimer", status);

        todayWindow.RenderUpdates(updates.Version, status, updates.CanCheck, updates.CanApply && !countdownActive);
    }

    private bool RefreshQuickDates()
    {
        var records = quickCountdown.Records;
        if (ReferenceEquals(projectedQuickRecords, records))
            return false;

        projectedQuickRecords = records;
        quickDays = records.GroupBy(record => DateOnly.FromDateTime(record.StartedAt.Date))
            .ToDictionary(group => group.Key, group => (IReadOnlyList<QuickTimerBlock>)group.ToArray());
        return true;
    }

    private IReadOnlyList<QuickTimerBlock> QuickRecordsFor(DateOnly date) =>
        quickDays.TryGetValue(date, out var records) ? records : Array.Empty<QuickTimerBlock>();

    private void Update(DateTime now, bool suppressAlarm = false, bool agendaChanged = false)
    {
        var date = DateOnly.FromDateTime(now);
        var localNow = new DateTimeOffset(now);
        agendaChanged |= schedule.Date != date;
        schedule.Refresh(date);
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
        agendaChanged |= RefreshQuickDates();
        var quickToday = QuickRecordsFor(date);
        var previousQuick = date == DateOnly.MinValue ? Array.Empty<QuickTimerBlock>() : QuickRecordsFor(date.AddDays(-1));
        var visibleQuick = previousQuick.Count == 0 ? quickToday : previousQuick.Concat(quickToday).ToArray();
        var todayTimeline = TodayProjection.Build(date, schedule.Blocks, visibleQuick, localNow, includeCarryovers: true);
        widget.Render(state, todayTimeline.Blocks, now, schedule.LoadError is not null, quick, alarmTitle);
        todayWindow?.Render(localNow, quick, alarmTitle, quickCountdown.StorageError, agendaChanged);
        RenderUpdates();
    }
}
