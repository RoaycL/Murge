global using static Client.Locale;

using Microsoft.UI.Xaml.Markup;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Client;

// Only application-owned literals enter the catalog. Interpolated values (e.g. a
// policy called "规则") and strings from profiles, logs and IPC are never looked up.
internal static partial class Locale
{
    internal static string LanguageTag { get; private set; } = "zh-CN";

    // Match the tray's choice of Windows display language, independent of regional formats.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort GetUserDefaultUILanguage();

    internal static string ResolveLanguage(string preference, ushort displayLanguage) => preference switch
    {
        "en" => "en-US",
        "zh-CN" => "zh-CN",
        _ => (displayLanguage & 0x03ff) == 0x04 ? "zh-CN" : "en-US"
    };

    internal static void SelectLanguage(string preference) =>
        LanguageTag = ResolveLanguage(preference, GetUserDefaultUILanguage());

    internal static string L(string message) =>
        LanguageTag == "en-US" ? Translations.GetValueOrDefault(message, message) : message;

    internal static string LF(FormattableString message) =>
        string.Format(CultureInfo.CurrentCulture, L(message.Format), message.GetArguments());
}

// XAML pages are recreated after a language change, including their item templates.
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class LocalExtension : MarkupExtension
{
    public string Text { get; set; } = "";
    protected override object ProvideValue() => L(Text);
}
