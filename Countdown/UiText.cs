using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace Countdown;

internal static class UiText
{
    private static readonly ResourceManager Strings = new("Countdown.UiStrings", typeof(UiText).Assembly);

    public static XmlLanguage XamlLanguage => XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag);

    public static string Get(string key) => Strings.GetString(key)
        ?? throw new InvalidOperationException($"Missing Countdown UI resource: {key}");

    public static string Format(string key, params object?[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), arguments);
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizedTextExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Get(key);
}
