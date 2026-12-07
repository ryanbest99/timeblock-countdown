using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using Countdown.Core;

namespace Countdown;

public partial class SettingsWindow : Window
{
    private readonly Action<string, string, string> _addBlock;
    private readonly Action<Guid> _deleteBlock;
    private readonly Action<string, string> _startQuick;
    private readonly Action _stopQuick;
    private readonly Action _dismissAlarm;
    private readonly Action _checkForUpdate;
    private readonly Action _applyUpdate;
    private TimeBlock[] _displayedBlocks = [];
    private SettingsRow[] _rows = [];
    private DateTime _localNow = DateTime.Now;

    public SettingsWindow(
        Action<string, string, string> addBlock, Action<Guid> deleteBlock,
        Action<string, string> startQuick, Action stopQuick, Action dismissAlarm,
        Action checkForUpdate, Action applyUpdate)
    {
        _addBlock = addBlock;
        _deleteBlock = deleteBlock;
        _startQuick = startQuick;
        _stopQuick = stopQuick;
        _dismissAlarm = dismissAlarm;
        _checkForUpdate = checkForUpdate;
        _applyUpdate = applyUpdate;
        InitializeComponent();
        Language = UiText.XamlLanguage;
        BlockCount.Text = UiText.Format("SettingsBlockCountPlural", 0);

        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width - 24);
        MaxHeight = Math.Min(MaxHeight, workArea.Height - 24);
    }

    public void Render(DateTime now, IReadOnlyList<TimeBlock> blocks, string remaining, string? storageError)
    {
        _localNow = now;
        var scheduleChanged = !_displayedBlocks.SequenceEqual(blocks);
        if (scheduleChanged)
        {
            var today = DateOnly.FromDateTime(now);
            _displayedBlocks = blocks.OrderBy(block => block.StartAt(today)).ToArray();
            _rows = _displayedBlocks.Select(block => new SettingsRow(block)).ToArray();
        }

        foreach (var row in _rows)
        {
            row.Update(now, remaining);
        }

        if (scheduleChanged)
        {
            BlockList.ItemsSource = _rows;
            BlockCount.Text = UiText.Format(_rows.Length == 1 ? "SettingsBlockCountSingular" : "SettingsBlockCountPlural", _rows.Length);
            EmptyState.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateMessage(StorageError, storageError);
    }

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
        var lastEnd = _displayedBlocks.Length == 0
            ? currentMinute
            : (int)(_displayedBlocks[^1].EndAt(today) - midnight).TotalMinutes;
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

    private sealed class SettingsRow(TimeBlock block) : INotifyPropertyChanged
    {
        public TimeBlock Block { get; } = block;
        public string DeleteLabel => UiText.Format("SettingsDeleteName", Block.Title);
        public BlockStatus Status { get; private set; } = BlockStatus.Waiting;
        public string StatusText { get; private set; } = UiText.Get("SettingsStatusWaiting");
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(DateTime now, string remaining)
        {
            var status = CountdownRules.GetBlockStatus(Block, now);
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
    }
}
