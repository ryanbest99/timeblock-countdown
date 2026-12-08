using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using Countdown.Core;

namespace Countdown;

public partial class SettingsWindow : Window
{
    private static readonly DependencyPropertyKey CanRepeatQuickTimerPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(CanRepeatQuickTimer), typeof(bool), typeof(SettingsWindow), new PropertyMetadata(false));

    public static readonly DependencyProperty CanRepeatQuickTimerProperty = CanRepeatQuickTimerPropertyKey.DependencyProperty;

    private readonly Action<string, string, string> _addBlock;
    private readonly Action<Guid> _deleteBlock;
    private readonly Action<string, string> _startQuick;
    private readonly Action _stopQuick;
    private readonly Action _dismissAlarm;
    private readonly Action _checkForUpdate;
    private readonly Action _applyUpdate;
    private readonly Action<Guid>? _repeatQuick;
    private TimeBlock[] _scheduledBlocks = [];
    private QuickTimerBlock[] _displayedQuickTimers = [];
    private (IReadOnlyList<QuickTimerBlock>? Records, DateTime DayStart, TimeZoneInfo? TimeZone) _quickTimerView;
    private SettingsRow[] _rows = [];
    private DateTime _localNow = DateTime.Now;

    public SettingsWindow(
        Action<string, string, string> addBlock, Action<Guid> deleteBlock,
        Action<string, string> startQuick, Action stopQuick, Action dismissAlarm,
        Action checkForUpdate, Action applyUpdate, Action<Guid>? repeatQuick = null)
    {
        _addBlock = addBlock;
        _deleteBlock = deleteBlock;
        _startQuick = startQuick;
        _stopQuick = stopQuick;
        _dismissAlarm = dismissAlarm;
        _checkForUpdate = checkForUpdate;
        _applyUpdate = applyUpdate;
        _repeatQuick = repeatQuick;
        InitializeComponent();
        Language = UiText.XamlLanguage;
        BlockCount.Text = UiText.Format("SettingsBlockCountPlural", 0);
        SetValue(CanRepeatQuickTimerPropertyKey, repeatQuick is not null);

        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width - 24);
        MaxHeight = Math.Min(MaxHeight, workArea.Height - 24);
    }

    public bool CanRepeatQuickTimer => (bool)GetValue(CanRepeatQuickTimerProperty);

    public void Render(DateTime now, IReadOnlyList<TimeBlock> blocks, string remaining, string? storageError,
        IReadOnlyList<QuickTimerBlock>? quickTimers = null)
    {
        _localNow = now;
        var today = DateOnly.FromDateTime(now);
        var quickTimersChanged = RefreshVisibleQuickTimers(quickTimers, now.Date);
        var rowsChanged = quickTimersChanged || !_scheduledBlocks.SequenceEqual(blocks);
        if (rowsChanged)
        {
            _scheduledBlocks = blocks.ToArray();
            _rows = _scheduledBlocks.Select(block => new SettingsRow(block, today))
                .Concat(_displayedQuickTimers.Select(timer => new SettingsRow(timer, _repeatQuick is not null)))
                .OrderBy(row => row.StartedAt)
                .ToArray();
        }

        foreach (var row in _rows)
        {
            row.Update(now, remaining);
        }

        if (rowsChanged)
        {
            BlockList.ItemsSource = _rows;
            BlockCount.Text = UiText.Format(_rows.Length == 1 ? "SettingsBlockCountSingular" : "SettingsBlockCountPlural", _rows.Length);
            EmptyState.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateMessage(StorageError, storageError);
    }

    private bool RefreshVisibleQuickTimers(IReadOnlyList<QuickTimerBlock>? records, DateTime dayStart)
    {
        var timeZone = TimeZoneInfo.Local;
        if (ReferenceEquals(_quickTimerView.Records, records) && _quickTimerView.DayStart == dayStart
            && ReferenceEquals(_quickTimerView.TimeZone, timeZone))
        {
            return false;
        }

        var timeZoneChanged = _quickTimerView.TimeZone is not null && !ReferenceEquals(_quickTimerView.TimeZone, timeZone);
        _quickTimerView = (records, dayStart, timeZone);
        var visible = (records ?? Array.Empty<QuickTimerBlock>())
            .Where(timer => IsQuickTimerVisible(timer, dayStart)).ToArray();
        var changed = !_displayedQuickTimers.SequenceEqual(visible) || (timeZoneChanged && visible.Length > 0);
        _displayedQuickTimers = visible;
        return changed;
    }

    private static bool IsQuickTimerVisible(QuickTimerBlock timer, DateTime dayStart)
    {
        var start = timer.StartedAt.LocalDateTime;
        return start.Date == dayStart || (start < dayStart && GetQuickTimerEnd(timer)?.LocalDateTime > dayStart);
    }

    private static DateTimeOffset? GetQuickTimerEnd(QuickTimerBlock timer) =>
        timer.Status == QuickTimerStatus.InProgress ? timer.PlannedEndAt : timer.EndedAt;

    public void RenderQuick(QuickCountdownState? quick)
    {
        QuickRemaining.Text = quick?.RemainingText ?? string.Empty;
        if (quick is not null && QuickTitle.Text != quick.Title)
        {
            QuickTitle.Text = quick.Title;
        }

        var active = quick is not null;
        if (active == (QuickStop.Visibility == Visibility.Visible))
        {
            return;
        }

        SetValue(CanRepeatQuickTimerPropertyKey, _repeatQuick is not null && !active);
        var previous = active ? QuickStart : QuickStop;
        var next = active ? QuickStop : QuickStart;
        var transferFocus = previous.IsKeyboardFocused || (active && QuickMinutes.IsKeyboardFocused);
        QuickTitle.IsReadOnly = active;
        QuickRemaining.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        QuickDuration.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        next.Visibility = Visibility.Visible;
        previous.Visibility = Visibility.Collapsed;

        UpdateMessage(QuickError, null);
        if (transferFocus)
        {
            next.Focus();
        }
    }

    public void ShowQuickError(string message) => UpdateMessage(QuickError, message);

    public void RenderAlarm(string? completedTitle)
    {
        AlarmBanner.Visibility = completedTitle is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateMessage(AlarmTitle, completedTitle is null ? null : UiText.Format("SettingsAlarmTitle", completedTitle));
    }

    public void RenderUpdates(string? version, string status, bool canCheck, bool canApply)
    {
        UpdateFooter.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        if (version is null)
        {
            return;
        }

        InstalledVersion.Text = UiText.Format("SettingsVersion", version);
        UpdateCheck.IsEnabled = canCheck;
        UpdateApply.Visibility = canApply ? Visibility.Visible : Visibility.Collapsed;
        UpdateMessage(UpdateStatus, status);
    }

    public void ShowInputError(string message)
    {
        UpdateMessage(InputError, message);
        if (message.Length > 0)
        {
            Dispatcher.InvokeAsync(() => InputError.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    public void ResetDraft()
    {
        FillDraft();
        TitleInput.Focus();
    }

    private void FillDraft()
    {
        var today = DateOnly.FromDateTime(_localNow);
        var midnight = today.ToDateTime(TimeOnly.MinValue);
        var currentMinute = (int)_localNow.TimeOfDay.TotalMinutes;
        var lastEnd = _scheduledBlocks.Length == 0
            ? currentMinute
            : (int)(_scheduledBlocks.Max(block => block.EndAt(today)) - midnight).TotalMinutes;
        var start = Math.Min(Math.Max(lastEnd + 10, currentMinute + 1), 23 * 60 + 59);
        var end = start + 60;

        StartInput.Text = FormatMinute(start);
        EndInput.Text = FormatMinute(end);
        TitleInput.Clear();
        UpdateMessage(InputError, null);
    }

    private static string FormatMinute(int minute) =>
        FormattableString.Invariant($"{minute / 60:00}:{minute % 60:00}");

    private static void UpdateMessage(TextBlock target, string? message)
    {
        var text = message ?? string.Empty;
        if (target.Text == text)
        {
            return;
        }

        target.Text = text;
        target.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (text.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            UIElementAutomationPeer.CreatePeerForElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => FillDraft();

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        // A new error belongs to the submitted values, so clear it after an edit.
        if (InputError is not null)
        {
            UpdateMessage(InputError, null);
        }
    }

    private void OnAddClick(object sender, RoutedEventArgs e) =>
        _addBlock(StartInput.Text, EndInput.Text, TitleInput.Text);

    private void OnQuickInputChanged(object sender, TextChangedEventArgs e)
    {
        if (QuickError is not null)
        {
            UpdateMessage(QuickError, null);
        }
    }

    private void OnQuickInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (QuickStart.IsVisible)
            {
                StartQuickFromDraft();
            }
        }
    }

    private void OnQuickStartClick(object sender, RoutedEventArgs e) => StartQuickFromDraft();

    private void StartQuickFromDraft() => _startQuick(QuickTitle.Text, QuickMinutes.Text);

    private void OnQuickStopClick(object sender, RoutedEventArgs e) => _stopQuick();

    private void OnAlarmStopClick(object sender, RoutedEventArgs e) => _dismissAlarm();

    private void OnCheckForUpdateClick(object sender, RoutedEventArgs e) => _checkForUpdate();

    private void OnApplyUpdateClick(object sender, RoutedEventArgs e) => _applyUpdate();

    private void OnRepeatQuickClick(object sender, RoutedEventArgs e)
    {
        if (_repeatQuick is null || !CanRepeatQuickTimer || sender is not Button { Tag: Guid id } button)
        {
            return;
        }

        var hadFocus = button.IsKeyboardFocused;
        _repeatQuick(id);
        if (hadFocus && QuickStop.IsVisible)
        {
            QuickStop.Focus();
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id })
        {
            _deleteBlock(id);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private sealed class SettingsRow : INotifyPropertyChanged
    {
        private readonly TimeBlock? _scheduledBlock;

        public SettingsRow(TimeBlock block, DateOnly today)
        {
            _scheduledBlock = block;
            Title = block.Title;
            RangeLabel = block.RangeLabel;
            StartedAt = new DateTimeOffset(block.StartAt(today));
            StatusText = UiText.Get("SettingsStatusWaiting");
        }

        public SettingsRow(QuickTimerBlock timer, bool supportsRepeat)
        {
            Title = timer.Title;
            StartedAt = timer.StartedAt;
            var start = timer.StartedAt.LocalDateTime;
            var end = GetQuickTimerEnd(timer)?.LocalDateTime;
            RangeLabel = FormatQuickRange(start, end, "HH:mm");
            RangeDetails = FormatQuickRange(start, end, "yyyy-MM-dd HH:mm:ss");
            if (supportsRepeat && (timer.Status is QuickTimerStatus.Completed or QuickTimerStatus.Stopped))
            {
                RepeatId = timer.Id;
            }

            Status = timer.Status == QuickTimerStatus.InProgress ? BlockStatus.Active : BlockStatus.Past;
            StatusText = UiText.Get(timer.Status switch
            {
                QuickTimerStatus.InProgress => "SettingsQuickRecordActive",
                QuickTimerStatus.Completed => "SettingsQuickRecordCompleted",
                _ => "SettingsQuickRecordStopped"
            });
        }

        public DateTimeOffset StartedAt { get; }
        public string Title { get; }
        public string RangeLabel { get; }
        public string? RangeDetails { get; }
        public bool IsQuickTimer => _scheduledBlock is null;
        public Guid? RepeatId { get; }
        public bool CanRepeat => RepeatId.HasValue;
        public string RepeatLabel => UiText.Format("SettingsQuickRepeatName", Title);
        public Guid? ScheduledId => _scheduledBlock?.Id;
        public string DeleteLabel => UiText.Format("SettingsDeleteName", Title);
        public BlockStatus Status { get; private set; } = BlockStatus.Waiting;
        public string StatusText { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(DateTime now, string remaining)
        {
            if (_scheduledBlock is null)
            {
                return;
            }

            var status = CountdownRules.GetBlockStatus(_scheduledBlock, now);
            if (Status != status)
            {
                Status = status;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }

            var text = status switch
            {
                BlockStatus.Active => UiText.Format("SettingsStatusActive", remaining),
                BlockStatus.Past => UiText.Get("SettingsStatusPast"),
                _ => UiText.Get("SettingsStatusWaiting")
            };
            if (StatusText != text)
            {
                StatusText = text;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
            }
        }

        private static string FormatQuickRange(DateTime start, DateTime? end, string format) =>
            UiText.Format("SettingsQuickRecordRange", start.ToString(format, CultureInfo.InvariantCulture),
                end?.ToString(format, CultureInfo.InvariantCulture) ?? "--:--");
    }
}
