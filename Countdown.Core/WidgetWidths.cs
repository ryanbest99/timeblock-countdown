namespace Countdown.Core;

public readonly record struct WidgetWidths(double Compact, double Expanded)
{
    private const double ReferenceScreenWidth = 2560;
    private const double ReferenceCompact = 300;
    private const double ReferenceExpanded = 460;

    public static WidgetWidths FromScreenWidth(double widthDip)
    {
        if (!double.IsFinite(widthDip) || widthDip <= 0)
            return new(ReferenceCompact, ReferenceExpanded);

        var scale = Math.Clamp(widthDip / ReferenceScreenWidth, 0.5, 1);
        return new(ScaleToFit(ReferenceCompact, scale, widthDip), ScaleToFit(ReferenceExpanded, scale, widthDip));
    }

    private static double ScaleToFit(double referenceWidth, double scale, double screenWidth) =>
        Math.Min(Math.Round(referenceWidth * scale, MidpointRounding.AwayFromZero), screenWidth);
}
