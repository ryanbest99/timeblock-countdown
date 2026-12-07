using System.Windows;
using System.Windows.Media;
using Countdown.Core;

namespace Countdown;

public sealed class DayTimeline : FrameworkElement
{
    private static readonly Brush Track = WidgetBrush.Create(0x15, 0x17, 0x1a);
    private static readonly Brush Past = WidgetBrush.Create(0x2c, 0x31, 0x3b);
    private static readonly Brush Future = WidgetBrush.Create(0x4a, 0x51, 0x63);
    private IReadOnlyList<TimeBlock> blocks = Array.Empty<TimeBlock>();
    private CountdownState? state;
    private DateTime now;
    private Brush currentBrush = Brushes.Transparent;

    internal void Update(IReadOnlyList<TimeBlock> blocks, CountdownState state, DateTime now, Brush currentBrush)
    {
        this.blocks = blocks;
        this.state = state;
        this.now = now;
        this.currentBrush = currentBrush;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        if (state is null || width < 2)
        {
            return;
        }

        drawingContext.DrawRoundedRectangle(Track, null, new Rect(0, 0, width, 10), 3, 3);
        var today = DateOnly.FromDateTime(now);
        foreach (var block in blocks)
        {
            var endsAt = block.EndAt(today);
            var start = GetDayFraction(block.StartAt(today), now.Date);
            var end = GetDayFraction(endsAt, now.Date);
            if (end <= start)
            {
                continue;
            }

            var left = start * width;
            var blockWidth = Math.Min(width - left, Math.Max(0.004, end - start) * width);
            var brush = block == state.Current ? currentBrush : endsAt <= now ? Past : Future;
            drawingContext.DrawRoundedRectangle(brush, null, new Rect(left, 2, blockWidth, 6), 2, 2);
        }

        var marker = Math.Clamp(state.NowFraction * width - 1, 0, width - 2);
        drawingContext.DrawRectangle(Brushes.White, null, new Rect(marker, -3, 2, 16));
    }

    private static double GetDayFraction(DateTime time, DateTime day)
    {
        var date = time.Date;
        if (date != day)
        {
            return date < day ? 0 : 1;
        }

        return CountdownRules.GetTimelineFraction(TimeOnly.FromDateTime(time));
    }
}

internal static class WidgetBrush
{
    public static Brush Create(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
