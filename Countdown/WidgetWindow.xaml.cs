using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Countdown.Core;

namespace Countdown;

public partial class WidgetWindow : Window
{
    private const double StackedLayoutWidth = 380;
    private const double CompactPaddingWidth = 200;
    private static readonly DependencyProperty RevealProperty = DependencyProperty.Register(
        "Reveal", typeof(double), typeof(WidgetWindow), new PropertyMetadata(0d, RevealChanged));
    private static readonly Brush Active = WidgetBrush.Create(0xff, 0xb0, 0x20);
    private static readonly Brush Urgent = WidgetBrush.Create(0xff, 0x4d, 0x4d);
    private static readonly Brush Inactive = WidgetBrush.Create(0x6b, 0x70, 0x79);

    private readonly DispatcherTimer placementTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private OverlayPlacement? placement;
    private WidgetWidths widths = WidgetWidths.FromScreenWidth(double.NaN);
    private string currentTime = "--:--";
    private bool alarmActive;
    private bool isExpanded;
    private bool settingsOpen;

    public WidgetWindow()
    {
        InitializeComponent();
        Language = UiText.XamlLanguage;
        ApplyScreenWidth(SystemParameters.PrimaryScreenWidth);
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;
        Loaded += (_, _) => placement?.Refresh();
        placementTimer.Tick += (_, _) => placement?.Refresh();
    }

    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this);
        placement = new OverlayPlacement(source, ApplyScreenWidth);
        placementTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        placementTimer.Stop();
        base.OnClosed(e);
    }

    public void SetSettingsOpen(bool open)
    {
        settingsOpen = open;
        if (open)
        {
            SetExpanded(false);
        }
        else
        {
            RestoreHover();
        }
    }

    public void Render(CountdownState state, IReadOnlyList<TimeBlock> blocks, DateTime now,
        bool readFailed, QuickCountdownState? quick, string? completedTitle = null)
    {
        alarmActive = completedTitle is not null;
        var title = completedTitle ?? quick?.Title ?? (readFailed ? UiText.Get("WidgetScheduleUnavailable") : state.Title);
        var scheduleBar = state.Status == CountdownStatus.Now ? (state.IsUrgent ? Urgent : Active) : Inactive;
        var urgent = alarmActive || (quick?.IsUrgent ?? state.IsUrgent);
        var bar = quick is null && !alarmActive ? scheduleBar : (urgent ? Urgent : Active);
        var digits = urgent ? Urgent : Brushes.White;
        var remaining = alarmActive ? "00:00" : quick?.RemainingText ?? state.RemainingText;
        CompactTitle.Text = alarmActive ? UiText.Format("WidgetAlarmTitle", title) : title;
        ExpandedTitle.Text = title;
        CompactDot.Fill = ExpandedDot.Fill = bar;
        CompactDigits.Text = ExpandedDigits.Text = remaining;
        CompactDigits.Foreground = ExpandedDigits.Foreground = digits;
        CompactBar.Value = ExpandedBar.Value = alarmActive ? 0 : quick?.RemainingFraction ?? state.RemainingFraction;
        CompactBar.Foreground = ExpandedBar.Foreground = bar;

        NextTitle.Text = UiText.Format("WidgetNextTitle", state.Next?.Title ?? UiText.Get("WidgetNextNone"));
        if (alarmActive)
        {
            StatusRange.Text = UiText.Get("WidgetAlarmStatus");
            Subtitle.Text = UiText.Get("WidgetAlarmHint");
        }
        else
        {
            var (statusKey, subtitleKey) = state.Status switch
            {
                CountdownStatus.Now => ("WidgetStatusNow", "WidgetSubtitleNow"),
                CountdownStatus.Next => ("WidgetStatusNext", "WidgetSubtitleNext"),
                _ => ("WidgetStatusIdle", "WidgetSubtitleIdle")
            };
            StatusRange.Text = quick is not null ? UiText.Get("WidgetQuickStatus")
                : UiText.Format("WidgetScheduleStatus", UiText.Get(statusKey), state.RangeLabel);
            Subtitle.Text = UiText.Get(quick is not null ? "WidgetQuickSubtitle" : readFailed ? "WidgetScheduleErrorHint" : subtitleKey);
        }

        currentTime = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        UpdateNowLabel();
        Timeline.Update(blocks, state, now, scheduleBar);
        AutomationProperties.SetName(Surface, alarmActive ? UiText.Format("WidgetAlarmStopName", title)
            : UiText.Format("WidgetOpenSettingsStatus", title, remaining));
    }

    internal void ApplyScreenWidth(double widthDip)
    {
        var newWidths = WidgetWidths.FromScreenWidth(widthDip);
        if (widths == newWidths)
        {
            return;
        }

        widths = newWidths;
        var narrowCompact = widths.Compact < CompactPaddingWidth;
        var compactPadding = narrowCompact ? 8 : 14;
        var barInset = 14 - compactPadding;
        Compact.Margin = new Thickness(compactPadding, 0, compactPadding, 0);
        CompactTitle.Margin = new Thickness(0, 0, narrowCompact ? 6 : 10, 2);
        CompactBar.Margin = new Thickness(barInset, 0, barInset, 0);

        var stacked = widths.Expanded < StackedLayoutWidth;
        Expanded.Margin = new Thickness(stacked ? 12 : 20, stacked ? 10 : 16,
            stacked ? 12 : 20, stacked ? 10 : 16);
        ExpandedDetailsRow.Height = new GridLength(stacked ? 93 : 63);
        ExpandedTitleGroup.Margin = new Thickness(0, 0, stacked ? 0 : 12, 2);
        Grid.SetColumnSpan(ExpandedTitleGroup, stacked ? 2 : 1);
        Grid.SetRow(ExpandedDigits, stacked ? 1 : 0);
        Grid.SetColumn(ExpandedDigits, stacked ? 0 : 1);
        Grid.SetColumnSpan(ExpandedDigits, stacked ? 2 : 1);
        ExpandedDigits.HorizontalAlignment = stacked ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        ExpandedDigits.FontSize = stacked ? Math.Clamp((widths.Expanded - 24) / 5.2, 32, 40) : 48;

        UpdateNowLabel();
        ApplyReveal((double)GetValue(RevealProperty));
    }

    private void UpdateNowLabel()
    {
        NowLabel.Text = UiText.Format(alarmActive || widths.Expanded < StackedLayoutWidth
            ? "WidgetTimelineNow"
            : "WidgetTimelineNowWithHint", currentTime);
    }

    private void Surface_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!settingsOpen)
        {
            SetExpanded(true);
        }
    }

    private void Surface_MouseLeave(object sender, MouseEventArgs e)
    {
        if (Surface.ContextMenu?.IsOpen != true)
        {
            SetExpanded(false);
        }
    }

    private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Menu_Closed(object sender, RoutedEventArgs e) => RestoreHover();

    private void RestoreHover() =>
        Dispatcher.InvokeAsync(() => SetExpanded(!settingsOpen && Surface.IsMouseOver), DispatcherPriority.Input);

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke(this, EventArgs.Empty);

    private void SetExpanded(bool expanded)
    {
        if (isExpanded == expanded)
        {
            return;
        }

        isExpanded = expanded;
        BeginAnimation(RevealProperty, new DoubleAnimation
        {
            From = (double)GetValue(RevealProperty),
            To = expanded ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });
    }

    private static void RevealChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e) =>
        ((WidgetWindow)dependencyObject).ApplyReveal((double)e.NewValue);

    private void ApplyReveal(double reveal)
    {
        var radius = 14 + 8 * reveal;
        Surface.Width = widths.Compact + (widths.Expanded - widths.Compact) * reveal;
        Surface.Height = 32 + 168 * reveal;
        Surface.CornerRadius = new CornerRadius(0, 0, radius, radius);
        Compact.Visibility = reveal < 0.32 ? Visibility.Visible : Visibility.Collapsed;
        Expanded.Visibility = reveal < 0.32 ? Visibility.Collapsed : Visibility.Visible;
    }
}
