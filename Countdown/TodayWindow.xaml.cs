using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Countdown.Core;

namespace Countdown;

public partial class TodayWindow : Window
{
    private static readonly Brush InactivePlan = WidgetBrush.Create(0x2a, 0x2d, 0x33);
    private static readonly Brush[] Heat = [
        WidgetBrush.Create(0x1a, 0x1c, 0x20), WidgetBrush.Create(0x1f, 0x2d, 0x4a),
        WidgetBrush.Create(0x24, 0x42, 0x7a), WidgetBrush.Create(0x2f, 0x5b, 0xb0),
        WidgetBrush.Create(0x3b, 0x6f, 0xd8)
    ];

    private readonly Func<DateOnly, TodayDay> _readDay;
    private readonly Func<DateOnly, string, string, string, string?> _addPlan;
    private readonly Func<DateOnly, Guid, string?> _deletePlan;
    private readonly Func<string, string, string?> _startQuick;
    private readonly Action _stopQuick;
    private readonly Func<Guid, string?> _repeatQuick;
    private readonly Action _dismissAlarm;
    private readonly Action _checkUpdates;
    private readonly Action _applyUpdate;

    private DateTimeOffset _now = DateTimeOffset.Now;
    private DateOnly _selectedDate;
    private TodayDay? _day;
    private IReadOnlyList<TodayBlock>? _pickerBlocks;
    private Guid? _selectedBlock;
    private bool _updatingPicker;
    private bool _hasClock;
    private bool _showMonth;
    private bool _showPlan;
    private bool _showTasks;
    private bool _quickActive;
    private string? _quickStorageError;
    private string? _monthLoadError;
    private DateOnly? _calendarMonth;
    private CalendarCell[] _calendarCells = [];

    public TodayWindow(
        Func<DateOnly, TodayDay> readDay,
        Func<DateOnly, string, string, string, string?> addPlan,
        Func<DateOnly, Guid, string?> deletePlan,
        Func<string, string, string?> startQuick, Action stopQuick, Func<Guid, string?> repeatQuick,
        Action dismissAlarm, Action checkUpdates, Action applyUpdate)
    {
        _readDay = readDay;
        _addPlan = addPlan;
        _deletePlan = deletePlan;
        _startQuick = startQuick;
        _stopQuick = stopQuick;
        _repeatQuick = repeatQuick;
        _dismissAlarm = dismissAlarm;
        _checkUpdates = checkUpdates;
        _applyUpdate = applyUpdate;
        _selectedDate = LocalToday;

        InitializeComponent();
        Language = UiText.XamlLanguage;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        Timeline.BlockSelected += SelectBlock;
        Timeline.EmptyTimeSelected += PlanAt;
        PrepareTimelineLabels();
        var weekdays = CultureInfo.CurrentUICulture.DateTimeFormat.AbbreviatedDayNames;
        CalendarWeekdays.ItemsSource = Enumerable.Range(1, 7).Select(day => weekdays[day % 7]).ToArray();
        RenderUpdates(null, string.Empty, false, false);
    }

    private DateOnly LocalToday => DateOnly.FromDateTime(_now.DateTime);

    public void Render(DateTimeOffset now, QuickCountdownState? quick, string? alarmTitle,
        string? quickStorageError, bool dataChanged = false)
    {
        var previousDay = LocalToday;
        var changedMinute = now.ToUnixTimeSeconds() / 60 != _now.ToUnixTimeSeconds() / 60;
        _now = now;
        var newDay = previousDay != LocalToday;
        if (!_hasClock || (newDay && !_showMonth && _selectedDate == previousDay))
        {
            _selectedDate = LocalToday;
        }

        _quickStorageError = quickStorageError;
        RenderBanners(quick, alarmTitle);
        if (!_hasClock || dataChanged || newDay)
        {
            RefreshVisibleData();
        }
        else if (_showMonth)
        {
            if (changedMinute && _calendarMonth == MonthStart(LocalToday))
            {
                UpdateCalendarDay(_readDay(LocalToday));
            }
        }
        else if (changedMinute && _selectedDate == LocalToday)
        {
            RefreshDay();
        }
        else
        {
            if (_selectedDate == LocalToday)
            {
                UpdateTimeline();
            }

            if (SelectedBlock() is { Status: TodayBlockStatus.InProgress } running)
            {
                RenderSelectionStatus(running);
            }
        }

        UpdateStorageError();
        _hasClock = true;
    }

    public void RenderUpdates(string? version, string status, bool canCheck, bool canApply)
    {
        UpdateVersion.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateVersion.Text = version is null ? string.Empty : UiText.Format("SettingsVersion", version);
        ShowMessage(UpdateStatus, version is null ? UiText.Get("TodayUpdatesUnavailable") : status);
        UpdateCheck.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCheck.IsEnabled = canCheck;
        UpdateApply.Visibility = version is not null && canApply ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hasClock)
        {
            Render(DateTimeOffset.Now, null, null, null);
        }
    }

    private void RenderBanners(QuickCountdownState? quick, string? alarmTitle)
    {
        _quickActive = quick is not null;
        RunningBanner.Visibility = _quickActive ? Visibility.Visible : Visibility.Collapsed;
        RunningTitle.Text = quick?.Title ?? string.Empty;
        RunningRemaining.Text = quick?.RemainingText ?? string.Empty;
        QuickStart.IsEnabled = !_quickActive;
        RepeatButton.IsEnabled = !_quickActive;
        AlarmBanner.Visibility = alarmTitle is null ? Visibility.Collapsed : Visibility.Visible;
        ShowMessage(AlarmTitle, alarmTitle is null ? null : UiText.Format("SettingsAlarmTitle", alarmTitle));
    }

    private void RefreshVisibleData()
    {
        UpdateHeader();
        DayContent.Visibility = _showMonth ? Visibility.Collapsed : Visibility.Visible;
        MonthContent.Visibility = _showMonth ? Visibility.Visible : Visibility.Collapsed;
        if (_showMonth)
        {
            RefreshMonth();
        }
        else
        {
            RefreshDay();
        }

        UpdateStorageError();
    }

    private void UpdateHeader()
    {
        var culture = CultureInfo.CurrentUICulture;
        DateToggle.Content = _selectedDate.ToString(_showMonth ? "MMMM yyyy ▾" : "dddd, MMMM d ▾", culture);
        AutomationProperties.SetName(DateToggle, UiText.Get(_showMonth ? "TodayViewDay" : "TodayViewMonth"));
        AutomationProperties.SetName(PreviousDateButton, UiText.Get(_showMonth ? "TodayPreviousMonth" : "TodayPreviousDay"));
        AutomationProperties.SetName(NextDateButton, UiText.Get(_showMonth ? "TodayNextMonth" : "TodayNextDay"));
        PreviousDateButton.IsEnabled = _showMonth ? MonthStart(_selectedDate) != DateOnly.MinValue : _selectedDate != DateOnly.MinValue;
        NextDateButton.IsEnabled = _showMonth ? MonthStart(_selectedDate) != MonthStart(DateOnly.MaxValue) : _selectedDate != DateOnly.MaxValue;
        TodayButton.Visibility = _showMonth || _selectedDate != LocalToday ? Visibility.Visible : Visibility.Collapsed;
        PlanHeading.Text = UiText.Format("TodayPlanHeading", _selectedDate.ToString("MMM d", culture));
    }

    private void RefreshDay()
    {
        _day = _readDay(_selectedDate);
        var summary = _day.Summary;
        FocusedValue.Text = Duration(summary.Focused);
        CompletedValue.Text = summary.FinishedCount == 0 ? "–"
            : ((double)summary.CompletedCount / summary.FinishedCount).ToString("P0", CultureInfo.CurrentUICulture);
        OvertimeValue.Text = summary.Overtime > TimeSpan.Zero
            ? UiText.Format("TodayOvertimeValue", Duration(summary.Overtime)) : Duration(TimeSpan.Zero);
        OvertimeValue.Foreground = (Brush)FindResource(summary.Overtime > TimeSpan.Zero ? "Warning" : "BodyText");
        EmptyTrackHint.Text = UiText.Get(_selectedDate > LocalToday ? "TodayEmptyFuture" : "TodayEmptyDay");
        EmptyTrackHint.Visibility = _day.Blocks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshBlockPicker(_day.Blocks);
        UpdateTimeline();
        RenderSelection();
        RenderTasks();
    }

    private void RefreshBlockPicker(IReadOnlyList<TodayBlock> blocks)
    {
        if (_pickerBlocks?.SequenceEqual(blocks) == true)
        {
            return;
        }

        _pickerBlocks = blocks;
        _selectedBlock = blocks.Any(block => block.Id == _selectedBlock)
            ? _selectedBlock
            : (blocks.FirstOrDefault(block => block.IsQuick && block.Status == TodayBlockStatus.InProgress)
                ?? blocks.FirstOrDefault(block => block.Status == TodayBlockStatus.InProgress)
                ?? blocks.FirstOrDefault())?.Id;
        _updatingPicker = true;
        BlockPicker.ItemsSource = blocks.Select(block => new PickerEntry(
            block.Id, UiText.Format("TodayPickerCaption", Clock(block.Start, block.Date), block.Title))).ToArray();
        BlockPicker.SelectedValue = _selectedBlock;
        _updatingPicker = false;
    }

    private void UpdateTimeline()
    {
        if (_day is not null)
        {
            Timeline.Update(_day.Blocks, _selectedDate, _selectedDate == LocalToday ? _now : null, _selectedBlock);
        }
    }

    private void SelectBlock(Guid id)
    {
        if (_updatingPicker || _selectedBlock == id || _day?.Blocks.Any(block => block.Id == id) != true)
        {
            return;
        }

        _selectedBlock = id;
        if (!Equals(BlockPicker.SelectedValue, id))
        {
            BlockPicker.SelectedValue = id;
        }

        ShowMessage(SelectionError, null);
        UpdateTimeline();
        RenderSelection();
    }

    private TodayBlock? SelectedBlock() =>
        _day?.Blocks.FirstOrDefault(block => block.Id == _selectedBlock);

    private void RenderSelection()
    {
        var block = SelectedBlock();
        SelectionPanel.Visibility = block is null ? Visibility.Collapsed : Visibility.Visible;
        if (block is null)
        {
            return;
        }

        var displayedEnd = block.Status == TodayBlockStatus.StoppedEarly ? block.ActualEnd ?? block.DisplayEnd : block.DisplayEnd;
        var range = UiText.Format("SettingsQuickRecordRange", Clock(block.Start, block.Date), Clock(displayedEnd, block.Date));
        SelectionRange.Text = block.IsQuick ? UiText.Format("TodayQuickRange", range) : range;
        var exactRange = UiText.Format("SettingsQuickRecordRange", ExactClock(block.Start), ExactClock(displayedEnd));
        SelectionRange.ToolTip = exactRange;
        AutomationProperties.SetHelpText(SelectionRange, exactRange);
        SelectionTitle.Text = block.Title;
        RenderSelectionStatus(block);

        var repeatable = block.IsQuick
            && block.Status is TodayBlockStatus.Completed or TodayBlockStatus.StoppedEarly or TodayBlockStatus.Overtime;
        RepeatButton.Visibility = repeatable ? Visibility.Visible : Visibility.Collapsed;
        RepeatButton.IsEnabled = !_quickActive;
        AutomationProperties.SetName(RepeatButton, UiText.Format("SettingsQuickRepeatName", block.Title));
        DeleteButton.Visibility = block.IsQuick ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(DeleteButton, UiText.Format("SettingsDeleteName", block.Title));
    }

    private void RenderSelectionStatus(TodayBlock block)
    {
        var recordedEnd = block.ActualEnd ?? block.PlannedEnd;
        var actual = Duration(recordedEnd - block.Start);
        var planned = Duration(block.PlannedEnd - block.Start);
        SelectionStatus.Text = block.Status switch
        {
            TodayBlockStatus.Completed => UiText.Format("TodaySelectedCompleted", actual),
            TodayBlockStatus.StoppedEarly => UiText.Format("TodaySelectedStopped", Clock(recordedEnd, block.Date), actual, planned),
            TodayBlockStatus.Overtime => UiText.Format("TodaySelectedOvertime", Duration(recordedEnd - block.PlannedEnd), actual),
            TodayBlockStatus.InProgress => UiText.Format("TodaySelectedRunning", Duration(block.PlannedEnd - _now)),
            _ => UiText.Format("TodaySelectedPlanned", planned)
        };
        SelectionStatus.Foreground = (Brush)FindResource(block.Status switch
        {
            TodayBlockStatus.StoppedEarly or TodayBlockStatus.Overtime => "Warning",
            TodayBlockStatus.InProgress => "Accent",
            _ => "Muted"
        });
    }

    private void RenderTasks()
    {
        if (_day is null)
        {
            return;
        }

        var tasks = _day.Summary.Tasks;
        TasksToggle.Content = UiText.Format(_showTasks ? "TodayTasksHide" : "TodayTasksShow", tasks.Count);
        TaskTotals.Visibility = _showTasks && tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_showTasks || tasks.Count == 0)
        {
            return;
        }

        var longest = Math.Max(1, tasks.Max(task => task.Focused.TotalSeconds));
        TaskTotals.ItemsSource = tasks.Select(task => new TaskEntry(task.Title,
            task.Focused.TotalSeconds / longest, UiText.Format("TodayTaskCaption", Duration(task.Focused), task.Count))).ToArray();
    }

    private void RefreshMonth()
    {
        var first = MonthStart(_selectedDate);
        var length = DateTime.DaysInMonth(first.Year, first.Month);
        if (_calendarMonth != first)
        {
            _calendarMonth = first;
            var leading = ((int)first.DayOfWeek + 6) % 7;
            var trailing = (7 - (leading + length) % 7) % 7;
            _calendarCells = Enumerable.Range(0, leading + length + trailing)
                .Select(index => new CalendarCell(index < leading || index >= leading + length
                    ? null : first.AddDays(index - leading))).ToArray();
            CalendarDays.ItemsSource = _calendarCells;
        }

        _monthLoadError = null;
        foreach (var cell in _calendarCells)
        {
            if (cell.Date is { } date)
            {
                var day = _readDay(date);
                UpdateCalendarCell(cell, day);
                _monthLoadError ??= day.LoadError;
            }
        }
    }

    private void UpdateCalendarDay(TodayDay day)
    {
        var cell = _calendarCells.FirstOrDefault(item => item.Date == day.Date);
        if (cell is not null)
        {
            UpdateCalendarCell(cell, day);
        }
    }

    private void UpdateCalendarCell(CalendarCell cell, TodayDay day)
    {
        var future = day.Date > LocalToday;
        var focused = day.Summary.Focused;
        var planned = day.Blocks.Count(block => !block.IsQuick && block.Status == TodayBlockStatus.Planned);
        var caption = future ? (planned == 0 ? string.Empty : UiText.Format("TodayMonthPlanned", planned))
            : (focused > TimeSpan.Zero ? Duration(focused) : "–");
        var accessible = future ? caption : UiText.Format("TodayMonthFocused", Duration(focused));
        var dateText = day.Date.ToString("D", CultureInfo.CurrentUICulture);
        cell.Show(new CalendarAppearance(
            future ? Brushes.Transparent : Heat[HeatIndex(focused.TotalMinutes)], caption,
            accessible.Length == 0 ? dateText : UiText.Format("TodayMonthDateName", dateText, accessible),
            future, day.Date == LocalToday, day.Date == _selectedDate));
    }

    private static int HeatIndex(double minutes) => minutes switch
    {
        <= 0 => 0, < 60 => 1, < 150 => 2, < 240 => 3, _ => 4
    };

    private void Navigate(DateOnly date, bool month)
    {
        if (_selectedDate != date)
        {
            _selectedBlock = null;
            _pickerBlocks = null;
            PlanStart.Clear();
            PlanEnd.Clear();
        }

        _selectedDate = date;
        _showMonth = month;
        ShowMessage(SelectionError, null);
        ShowPlanError(null);
        RefreshVisibleData();
        if (_showPlan)
        {
            FillPlanTimes();
        }
        BodyScroll.ScrollToTop();
    }

    private void SetPlanVisible(bool visible)
    {
        _showPlan = visible;
        PlanPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        PlanToggle.Background = visible ? (Brush)FindResource("Accent") : InactivePlan;
        PlanToggle.Foreground = visible ? Brushes.Black : (Brush)FindResource("BodyText");
        if (visible)
        {
            FillPlanTimes();
            PlanPanel.BringIntoView();
        }
    }

    private void FillPlanTimes()
    {
        if (PlanStart.Text.Length > 0 || PlanEnd.Text.Length > 0)
        {
            return;
        }

        var day = _day is { } displayed && displayed.Date == _selectedDate ? displayed : _readDay(_selectedDate);
        var scheduledEnd = day.Blocks.Where(block => !block.IsQuick)
            .Select(block => MinutesOnDate(block.PlannedEnd, _selectedDate)).DefaultIfEmpty(0).Max();
        var now = _selectedDate == LocalToday ? MinutesOnDate(_now, _selectedDate) : 0;
        var latest = Math.Max(scheduledEnd, now);
        var start = latest == 0 && _selectedDate != LocalToday ? 9 * 60
            : Math.Clamp((latest + 14) / 5 * 5, 0, 23 * 60 + 59);
        SetPlanTimes(start);
    }

    private void PlanAt(int minute)
    {
        var start = Math.Clamp((minute + 7) / 15 * 15, 6 * 60, 23 * 60 + 45);
        SetPlanTimes(start);
        SetPlanVisible(true);
        PlanTask.Focus();
    }

    private void SetPlanTimes(int start)
    {
        PlanStart.Text = MinuteText(start);
        PlanEnd.Text = MinuteText(start + 60);
    }

    private void AddPlan()
    {
        var error = _addPlan(_selectedDate, PlanStart.Text, PlanEnd.Text, PlanTask.Text);
        ShowPlanError(error);
        if (error is not null)
        {
            return;
        }

        PlanStart.Clear();
        PlanEnd.Clear();
        PlanTask.Clear();
        Navigate(_selectedDate, month: false);
        PlanTask.Focus();
    }

    private void StartQuick()
    {
        if (!_quickActive)
        {
            var error = _startQuick(QuickTask.Text, QuickMinutes.Text);
            ShowMessage(QuickError, error);
            if (error is null && RunningStop.IsVisible)
            {
                RunningStop.Focus();
            }
        }
    }

    private void OnRepeatClick(object sender, RoutedEventArgs e)
    {
        if (!_quickActive && SelectedBlock() is { IsQuick: true } block)
        {
            var error = _repeatQuick(block.Id);
            ShowMessage(SelectionError, error);
            if (error is null && RunningStop.IsVisible)
            {
                RunningStop.Focus();
            }
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (SelectedBlock() is { IsQuick: false } block)
        {
            var error = _deletePlan(_selectedDate, block.Id);
            ShowMessage(SelectionError, error);
            if (error is null)
            {
                RefreshVisibleData();
            }
        }
    }

    private void UpdateStorageError()
    {
        var dayError = _showMonth ? _monthLoadError : _day?.LoadError;
        var message = dayError is null ? _quickStorageError
            : _quickStorageError is null ? dayError : dayError + Environment.NewLine + _quickStorageError;
        ShowMessage(StorageError, message);
    }

    private void ShowPlanError(string? error)
    {
        PlanHint.Foreground = (Brush)FindResource(error is null ? "Dim" : "Warning");
        ShowMessage(PlanHint, error ?? UiText.Get("SettingsOvernightHint"));
    }

    private void PrepareTimelineLabels()
    {
        for (var hour = 6; hour <= 24; hour += 2)
        {
            TimelineLabels.Children.Add(new TextBlock
            {
                Text = MinuteText(hour * 60), FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"), Foreground = (Brush)FindResource("Dim")
            });
        }
    }

    private void OnTimelineLabelsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        for (var index = 0; index < TimelineLabels.Children.Count; index++)
        {
            var label = (TextBlock)TimelineLabels.Children[index];
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var left = index * width / 9 - label.DesiredSize.Width / 2;
            Canvas.SetLeft(label, Math.Clamp(left, 0, Math.Max(0, width - label.DesiredSize.Width)));
        }
    }

    private static string MinuteText(int minutes) =>
        FormattableString.Invariant($"{minutes / 60:00}:{minutes % 60:00}");

    private static string Clock(DateTimeOffset time, DateOnly origin) => MinuteText(MinutesOnDate(time, origin));

    private static string ExactClock(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static int MinutesOnDate(DateTimeOffset instant, DateOnly date) =>
        (DateOnly.FromDateTime(instant.DateTime).DayNumber - date.DayNumber) * 1440 + instant.Hour * 60 + instant.Minute;

    private static DateOnly MonthStart(DateOnly date) => new(date.Year, date.Month, 1);

    private static string Duration(TimeSpan value)
    {
        var minutes = (long)Math.Round(Math.Max(0, value.TotalMinutes), MidpointRounding.AwayFromZero);
        return minutes >= 60 ? UiText.Format("TodayDurationHours", minutes / 60, minutes % 60)
            : UiText.Format("TodayDurationMinutes", minutes);
    }

    private static void ShowMessage(TextBlock target, string? message)
    {
        message ??= string.Empty;
        if (target.Text == message && (target.Visibility == Visibility.Visible) == (message.Length > 0))
        {
            return;
        }

        target.Text = message;
        target.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            UIElementAutomationPeer.CreatePeerForElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e) =>
        Navigate(_showMonth ? _selectedDate.AddMonths(-1) : _selectedDate.AddDays(-1), _showMonth);

    private void OnNextClick(object sender, RoutedEventArgs e) =>
        Navigate(_showMonth ? _selectedDate.AddMonths(1) : _selectedDate.AddDays(1), _showMonth);

    private void OnDateToggleClick(object sender, RoutedEventArgs e) => Navigate(_selectedDate, !_showMonth);
    private void OnTodayClick(object sender, RoutedEventArgs e) => Navigate(LocalToday, month: false);
    private void OnPlanToggleClick(object sender, RoutedEventArgs e) => SetPlanVisible(!_showPlan);
    private void OnAddPlanClick(object sender, RoutedEventArgs e) => AddPlan();
    private void OnQuickStartClick(object sender, RoutedEventArgs e) => StartQuick();
    private void OnQuickStopClick(object sender, RoutedEventArgs e) => _stopQuick();
    private void OnAlarmStopClick(object sender, RoutedEventArgs e) => _dismissAlarm();
    private void OnCheckUpdatesClick(object sender, RoutedEventArgs e) => _checkUpdates();
    private void OnApplyUpdateClick(object sender, RoutedEventArgs e) => _applyUpdate();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnGearClick(object sender, RoutedEventArgs e) =>
        UpdatePopupPanel.Visibility = UpdatePopupPanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (UpdatePopupPanel.IsVisible && !UpdatePopupPanel.IsMouseOver && !GearButton.IsMouseOver)
        {
            UpdatePopupPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTasksToggleClick(object sender, RoutedEventArgs e)
    {
        _showTasks = !_showTasks;
        RenderTasks();
    }

    private void OnMonthDayClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DateOnly day })
        {
            Navigate(day, month: false);
            DateToggle.Focus();
        }
    }

    private void OnBlockPickerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BlockPicker.SelectedValue is Guid id)
        {
            SelectBlock(id);
        }
    }

    private void OnPlanInputChanged(object sender, TextChangedEventArgs e)
    {
        if (PlanHint is not null)
        {
            ShowPlanError(null);
        }
    }

    private void OnQuickInputChanged(object sender, TextChangedEventArgs e)
    {
        if (QuickError is not null)
        {
            ShowMessage(QuickError, null);
        }
    }

    private void OnQuickPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            StartQuick();
        }
    }

    private void OnPlanPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddPlan();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        if (UpdatePopupPanel.IsVisible)
        {
            UpdatePopupPanel.Visibility = Visibility.Collapsed;
            GearButton.Focus();
        }
        else
        {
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

    private sealed record PickerEntry(Guid Id, string Caption);
    private sealed record TaskEntry(string Title, double Fraction, string Caption);

    private readonly record struct CalendarAppearance(Brush Background, string Caption,
        string AccessibleName, bool IsFuture, bool IsToday, bool IsSelected);

    private sealed class CalendarCell(DateOnly? date) : INotifyPropertyChanged
    {
        private CalendarAppearance _appearance = new(Brushes.Transparent, string.Empty, string.Empty, false, false, false);
        public DateOnly? Date { get; } = date;
        public string Day { get; } = date?.Day.ToString(CultureInfo.CurrentUICulture) ?? string.Empty;
        public Brush Background => _appearance.Background;
        public string Caption => _appearance.Caption;
        public string AccessibleName => _appearance.AccessibleName;
        public bool IsFuture => _appearance.IsFuture;
        public bool IsToday => _appearance.IsToday;
        public bool IsSelected => _appearance.IsSelected;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Show(CalendarAppearance appearance)
        {
            if (_appearance != appearance)
            {
                _appearance = appearance;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            }
        }
    }
}
