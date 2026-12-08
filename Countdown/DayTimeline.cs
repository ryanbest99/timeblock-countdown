using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Countdown.Core;

namespace Countdown;

public sealed class DayTimeline : FrameworkElement
{
    private const int StartMinute = 6 * 60;
    private const int EndMinute = 24 * 60;
    private const int Duration = EndMinute - StartMinute;
    private static readonly Brush Track = WidgetBrush.Create(0x0e, 0x0f, 0x12);
    private static readonly Brush MiniTrack = WidgetBrush.Create(0x15, 0x17, 0x1a);
    private static readonly Brush GridLine = WidgetBrush.Create(0x1c, 0x1e, 0x22);
    private static readonly Brush Completed = WidgetBrush.Create(0x3b, 0x6f, 0xd8);
    private static readonly Brush Overtime = WidgetBrush.Create(0xd9, 0x36, 0x36);
    private static readonly Brush Elapsed = WidgetBrush.Create(0xff, 0xb0, 0x20);
    private static readonly Brush Remaining = WidgetBrush.Create(0x6b, 0x54, 0x20);
    private static readonly Brush StoppedRemainder = CreateHatch();
    private static readonly Pen TrackOutline = CreatePen(WidgetBrush.Create(0x1f, 0x21, 0x25), 1);
    private static readonly Pen PlannedOutline = CreatePen(WidgetBrush.Create(0x8d, 0x92, 0x9b), 1, DashStyles.Dash);
    private static readonly Pen SelectionOutline = CreatePen(Brushes.White, 2);

    public static readonly DependencyProperty InteractiveProperty = DependencyProperty.Register(
        nameof(Interactive), typeof(bool), typeof(DayTimeline),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private IReadOnlyList<TodayBlock> blocks = Array.Empty<TodayBlock>();
    private readonly List<HitRegion> hitRegions = [];
    private DateOnly date;
    private DateTimeOffset? now;
    private Guid? selectedId;

    public bool Interactive
    {
        get => (bool)GetValue(InteractiveProperty);
        set => SetValue(InteractiveProperty, value);
    }

    public event Action<Guid>? BlockSelected;
    public event Action<int>? EmptyTimeSelected;

    public void Update(IReadOnlyList<TodayBlock> blocks, DateOnly date, DateTimeOffset? now, Guid? selectedId = null)
    {
        this.blocks = blocks;
        this.date = date;
        this.now = now;
        this.selectedId = selectedId;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var height = ActualHeight;
        hitRegions.Clear();
        if (width < 2 || height < 2)
        {
            return;
        }

        var track = new Rect(0, 0, width, height);
        var trackRadius = Interactive ? 8 : 3;
        drawingContext.DrawRoundedRectangle(Interactive ? Track : MiniTrack, null, track, trackRadius, trackRadius);
        drawingContext.PushClip(new RectangleGeometry(track, trackRadius, trackRadius));
        if (Interactive)
        {
            for (var minute = StartMinute + 120; minute < EndMinute; minute += 120)
            {
                var x = Math.Floor(ToX(minute));
                drawingContext.DrawRectangle(GridLine, null, new Rect(x, 0, 1, height));
            }

            var border = track;
            border.Inflate(-0.5, -0.5);
            drawingContext.DrawRoundedRectangle(null, TrackOutline, border, trackRadius, trackRadius);
        }

        TodayBlock? selected = null;
        foreach (var block in blocks)
        {
            if (Interactive && block.Id == selectedId)
            {
                selected = block;
            }
            else
            {
                DrawBlock(drawingContext, block);
            }
        }

        if (selected is not null)
        {
            DrawBlock(drawingContext, selected, true);
        }
        drawingContext.Pop();

        if (now is { } current && DateOnly.FromDateTime(current.DateTime) == date)
        {
            var minute = GetMinute(current, date);
            if (!Interactive || minute >= StartMinute)
            {
                var x = Math.Clamp(ToX(minute) - 1, 0, width - 2);
                var extension = Interactive ? 4 : 3;
                drawingContext.DrawRectangle(Brushes.White, null, new Rect(x, -extension, 2, height + 2 * extension));
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Interactive)
        {
            SetCurrentValue(CursorProperty, FindBlock(e.GetPosition(this)) is null ? Cursors.Cross : Cursors.Hand);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!Interactive || ActualWidth < 2)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (!new Rect(RenderSize).Contains(point))
        {
            return;
        }

        e.Handled = true;
        if (FindBlock(point) is { } id)
        {
            BlockSelected?.Invoke(id);
        }
        else
        {
            var minute = StartMinute + (int)Math.Floor(point.X / ActualWidth * Duration);
            EmptyTimeSelected?.Invoke(Math.Min(EndMinute - 1, minute));
        }
    }

    private void DrawBlock(DrawingContext drawingContext, TodayBlock block, bool selected = false)
    {
        var start = Math.Max(StartMinute, GetMinute(block.Start, date));
        var end = Math.Min(EndMinute, GetMinute(block.DisplayEnd, date));
        if (end <= start)
        {
            return;
        }

        var minWidth = Interactive ? 4 : 2;
        var width = Math.Min(ActualWidth, Math.Max(minWidth, ToX(end) - ToX(start)));
        var left = Math.Min(ToX(start), ActualWidth - width);
        var inset = Math.Min(Interactive ? 12 : 2, (ActualHeight - 1) / 2);
        var bounds = new Rect(left, inset, width, ActualHeight - 2 * inset);
        var radius = Interactive ? 4 : 2;
        double SplitAt(DateTimeOffset? at) =>
            at is { } instant ? Math.Clamp((GetMinute(instant, date) - start) / (end - start), 0, 1) : 0;

        switch (block.Status)
        {
            case TodayBlockStatus.Planned:
                var outline = bounds;
                outline.Inflate(-0.5, -0.5);
                drawingContext.DrawRoundedRectangle(null, PlannedOutline, outline, radius, radius);
                break;
            case TodayBlockStatus.InProgress:
                DrawSplit(drawingContext, bounds, radius, Elapsed, Remaining, SplitAt(now));
                break;
            case TodayBlockStatus.StoppedEarly:
                DrawSplit(drawingContext, bounds, radius, Completed, StoppedRemainder, SplitAt(block.ActualEnd));
                break;
            case TodayBlockStatus.Overtime:
                DrawSplit(drawingContext, bounds, radius, Completed, Overtime, SplitAt(block.PlannedEnd));
                break;
            case TodayBlockStatus.Completed:
                drawingContext.DrawRoundedRectangle(Completed, null, bounds, radius, radius);
                break;
        }

        if (selected)
        {
            var outline = bounds;
            outline.Inflate(1, 1);
            drawingContext.DrawRoundedRectangle(null, SelectionOutline, outline, radius + 1, radius + 1);
        }

        if (Interactive)
        {
            hitRegions.Add(new HitRegion(bounds, block.Id));
        }
    }

    private static void DrawSplit(DrawingContext context, Rect bounds, double radius,
        Brush first, Brush second, double fraction)
    {
        context.DrawRoundedRectangle(fraction >= 1 ? first : second, null, bounds, radius, radius);
        if (fraction is > 0 and < 1)
        {
            context.PushClip(new RectangleGeometry(bounds, radius, radius));
            context.DrawRectangle(first, null, new Rect(bounds.X, bounds.Y, bounds.Width * fraction, bounds.Height));
            context.Pop();
        }
    }

    private Guid? FindBlock(Point point)
    {
        for (var index = hitRegions.Count - 1; index >= 0; index--)
        {
            if (hitRegions[index].Bounds.Contains(point))
            {
                return hitRegions[index].Id;
            }
        }

        return null;
    }

    private double ToX(double minute) => (minute - StartMinute) / Duration * ActualWidth;

    private static double GetMinute(DateTimeOffset time, DateOnly date) =>
        (DateOnly.FromDateTime(time.DateTime).DayNumber - date.DayNumber) * 1440.0 + time.TimeOfDay.TotalMinutes;

    private static Pen CreatePen(Brush brush, double thickness, DashStyle? dashStyle = null)
    {
        var pen = new Pen(brush, thickness);
        if (dashStyle is not null)
        {
            pen.DashStyle = dashStyle;
        }
        pen.Freeze();
        return pen;
    }

    private static DrawingBrush CreateHatch()
    {
        const double size = 8;
        var tile = new Rect(0, 0, size, size);
        var stripe = CreatePen(WidgetBrush.Create(0x4a, 0x4f, 0x59), 2.8);
        var drawing = new DrawingGroup { ClipGeometry = new RectangleGeometry(tile) };
        using (var context = drawing.Open())
        {
            context.DrawRectangle(WidgetBrush.Create(0x1d, 0x1f, 0x24), null, tile);
            context.DrawLine(stripe, new Point(-size, 0), new Point(0, size));
            context.DrawLine(stripe, new Point(0, 0), new Point(size, size));
            context.DrawLine(stripe, new Point(size, 0), new Point(size * 2, size));
        }

        var hatch = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = tile,
            Viewport = tile
        };
        hatch.Freeze();
        return hatch;
    }

    private readonly record struct HitRegion(Rect Bounds, Guid Id);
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
