using System.Globalization;
using System.Resources;

namespace Countdown.Core;

internal static class CoreText
{
    private static readonly ResourceManager Strings = new("Countdown.Core.CoreStrings", typeof(CoreText).Assembly);

    public static string Get(string key) => Strings.GetString(key, CultureInfo.CurrentUICulture)
        ?? throw new MissingManifestResourceException($"Missing Countdown.Core resource '{key}'.");

    public static string Format(string key, params object[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), arguments);
}
