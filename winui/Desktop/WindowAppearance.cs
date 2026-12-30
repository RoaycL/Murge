using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Windows.UI.ViewManagement;
using Colors = Microsoft.UI.Colors;
using ThemeSettings = Microsoft.UI.System.ThemeSettings;

namespace Client;

internal sealed record DesktopAppearance(string Theme = "system", bool Translucent = true,
    bool HighContrast = false, bool ReduceMotion = false)
{
    private static string FileName => Path.Combine(Ui.DataDirectory, "winui-appearance.json");

    internal static DesktopAppearance Read()
    {
        try
        {
            var value = File.Exists(FileName)
                ? JsonSerializer.Deserialize<DesktopAppearance>(File.ReadAllText(FileName)) ?? new()
                : new DesktopAppearance(File.ReadAllText(Path.Combine(Ui.DataDirectory, "winui-theme.txt")).Trim());
            return value.Theme is "light" or "dark" or "system" ? value : value with { Theme = "system" };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal void Save()
    {
        var folder = Directory.CreateDirectory(Ui.DataDirectory);
        var temp = Path.Combine(folder.FullName, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, FileName, true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed partial class MainWindow
{
    private readonly UISettings _systemUi = new();
    private ThemeSettings _themeSettings = null!;
    private bool _advancedEffects;
    private bool _animations;
    private readonly bool _customTitle = AppWindowTitleBar.IsCustomizationSupported();
    private Color? _customAccent;
    internal DesktopAppearance Appearance { get; private set; } = new();
    internal bool SystemContrast => _themeSettings.HighContrast;
    internal bool ContrastEnabled => SystemContrast || Appearance.HighContrast;
    internal bool TransparencyAvailable => !ContrastEnabled && _advancedEffects;
    internal bool MotionEnabled => !Appearance.ReduceMotion && _animations;
    internal string Material { get; private set; } = "";
    internal Color PopoverColor { get; private set; }
    internal event Action? AppearanceChanged;
    internal bool BlurBehindDrawers => Appearance.Translucent && _advancedEffects &&
        !Appearance.HighContrast && !_themeSettings.HighContrast;

    private void InitializeAppearance()
    {
        // AccessibilitySettings.HighContrastChanged requires a CoreWindow. WinUI desktop
        // windows have an AppWindow ID instead, including when launched to the tray.
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        if (_customTitle)
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(DragRegion);
        }
        else
        {
            DragRegion.Visibility = Visibility.Collapsed;
        }
        Navigation.DisplayModeChanged += (_, _) => ArrangeNavigation();
        Navigation.Loaded += (_, _) => ArrangeNavigation();
        Surface.ActualThemeChanged += (_, _) => UpdateMaterials();
        var queue = DispatcherQueue;
        void SystemChanged(object sender, object args) =>
            queue.TryEnqueue(() => { if (!_closed) UpdateMaterials(); });
        _themeSettings.Changed += SystemChanged;
        Closed += (_, _) => _themeSettings.Changed -= SystemChanged;
        // Re-read display preferences after returning from Windows Settings.
        Activated += (_, args) =>
        {
            if (!_closed && args.WindowActivationState != WindowActivationState.Deactivated &&
                (_advancedEffects != _systemUi.AdvancedEffectsEnabled || _animations != _systemUi.AnimationsEnabled))
                UpdateMaterials();
        };
        UpdateMaterials();
    }

    private void ArrangeNavigation()
    {
        bool compact = Navigation.DisplayMode != NavigationViewDisplayMode.Expanded;
        bool back = Back.Visibility == Visibility.Visible;
        Navigation.IsPaneToggleButtonVisible = compact;
        UpdateNavigationMargins();
        PaneSpace.Height = compact ? 0 : _customTitle ? 54 : 26;
        PageLayout.Padding = compact
            ? new Thickness(16, _customTitle || back ? 42 : 16, 12, 8)
            : new Thickness(25, _customTitle || back ? 45 : 24, 22, 16);
        // Keep the native title bar's drag region clear of the back and menu buttons.
        Back.Margin = compact ? new Thickness(16, 6, 0, 0) : new Thickness(25, 14, 0, 0);
        double start = compact ? Navigation.CompactPaneLength : Navigation.OpenPaneLength;
        DragRegion.Margin = new Thickness(back ? start + 64 : compact ? 56 : 0, 0, 0, 0);
    }

    internal void SetAppearance(DesktopAppearance appearance)
    {
        Appearance = appearance;
        Surface.RequestedTheme = appearance.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        UpdateMaterials();
    }

    internal void SetTextStyle(FontFamily font, double size, Color? accent)
    {
        var resources = Application.Current.Resources;
        resources["ContentControlThemeFontFamily"] = font;
        resources["ControlContentThemeFontSize"] = size;
        resources["SectionFontSize"] = Ui.Scale(13);
        resources["CaptionFontSize"] = Ui.Scale(11);
        resources["DetailFontSize"] = Ui.Scale(12);
        Navigation.FontFamily = font;
        Navigation.FontSize = size;
        Heading.FontFamily = font;
        Heading.FontSize = size * 2;
        _customAccent = accent;
        UpdateMaterials();
    }

    // Windows still owns the final material (battery saver, remote sessions, inactive windows).
    private bool SetBackdrop(bool enabled)
    {
        if (enabled)
        {
            try
            {
                if (DesktopAcrylicController.IsSupported())
                {
                    if (SystemBackdrop is not DesktopAcrylicBackdrop) SystemBackdrop = new DesktopAcrylicBackdrop();
                    Material = "Acrylic";
                    return true;
                }
            }
            catch (System.Runtime.InteropServices.COMException) { /* Try the wallpaper-backed material. */ }
            try
            {
                if (MicaController.IsSupported())
                {
                    if (SystemBackdrop is not MicaBackdrop) SystemBackdrop = new MicaBackdrop();
                    Material = "Mica";
                    return true;
                }
            }
            catch (System.Runtime.InteropServices.COMException) { /* The opaque palette remains usable. */ }
        }
        if (SystemBackdrop != null) SystemBackdrop = null;
        Material = "";
        return false;
    }

    // Keep the original tokens.css distinction between the window, inset content and cards.
    private void UpdateMaterials()
    {
        _animations = _systemUi.AnimationsEnabled;
        _advancedEffects = _systemUi.AdvancedEffectsEnabled;
        bool systemContrast = _themeSettings.HighContrast;
        bool contrast = systemContrast || Appearance.HighContrast;
        bool dark = Surface.ActualTheme == ElementTheme.Dark;
        bool translucent = !contrast && Appearance.Translucent && _advancedEffects;
        // RenderTargetBitmap excludes DWM. Keep the panel and cards on the same
        // opaque fallback as the window whenever the backdrop cannot be rendered.
        bool glass = SetBackdrop(translucent) && !Smoke.Enabled;
        Color Tone(uint light, uint night) => Argb(dark ? night : light);
        Color SystemTone(UIElementType type, Color fallback) => systemContrast ? _systemUi.UIElementColor(type) : fallback;
        var paper = SystemTone(UIElementType.Window, Tone(0xFFFFFFFF, 0xFF111318));
        var ink = SystemTone(UIElementType.WindowText, Tone(0xFF000000, 0xFFFFFFFF));
        var accent = SystemTone(UIElementType.Highlight, contrast ? Tone(0xFF0054A6, 0xFF8AC9FF) : _customAccent ?? Argb(0xFF1587F8));
        var onAccent = SystemTone(UIElementType.HighlightText,
            !contrast && !_customAccent.HasValue ? Colors.White : AccentInk(accent));
        var start = Tone(0xFFEDF3F9, 0xFF171B23);
        var end = Tone(0xFFF7F4FB, 0xFF201E29);
        if (contrast)
            Surface.Background = new SolidColorBrush(paper);
        else if (glass)
            Surface.Background = new SolidColorBrush(Tone(0xA8F2F4F8, 0x381C1E26));
        else
            Surface.Background = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(1, 1),
                GradientStops = { new GradientStop { Color = start }, new GradientStop { Color = end, Offset = 1 } }
            };

        void Paint(string key, Color color) => ((SolidColorBrush)Application.Current.Resources[key]).Color = color;
        Paint("ContentPanelBrush", contrast ? paper : glass ? Tone(0xBDFAFBFD, 0x6B1A1C24) : Tone(0xE6FBFCFE, 0xDB20232C));
        Paint("ContentEdgeBrush", contrast ? ink : glass ? Tone(0xBFFFFFFF, 0x12FFFFFF) : Tone(0xE6FFFFFF, 0x0FFFFFFF));
        Paint("CardBackgroundFillColorDefaultBrush", contrast ? paper : glass ? Tone(0xF0FFFFFF, 0x8C14161D) : Tone(0xD1FFFFFF, 0xF0272A33));
        Paint("CardStrokeColorDefaultBrush", contrast ? ink : glass ? Tone(0xE6FFFFFF, 0x0FFFFFFF) : Tone(0xD1FFFFFF, 0x0DFFFFFF));
        Paint("DividerStrokeColorDefaultBrush", contrast ? ink : Tone(0x33828892, 0x29BEC4CE));
        Paint("TextFillColorPrimaryBrush", contrast ? ink : Tone(0xFF191A1D, 0xFFF1F3F6));
        Paint("TextFillColorSecondaryBrush", contrast ? ink : Tone(0xFF858B95, 0xFF9CA3AE));
        Paint("SectionBrush", contrast ? ink : Argb(0xFFC32BBF));
        Paint("UploadBrush", contrast ? ink : Argb(0xFF6652ED));
        Paint("DownloadBrush", contrast ? accent : Argb(0xFF19BDD6));
        Paint("NavigationViewItemBackgroundSelected", contrast ? accent : Tone(0xC2D7DCE4, 0xB8444954));
        Paint("NavigationViewItemForegroundSelected", contrast ? onAccent : ink);
        Paint("NavigationViewSelectionIndicatorForeground", contrast ? onAccent : Colors.Transparent);
        Paint("ProfileGreen", contrast ? ink : Argb(0xFF31C95A));
        Paint("SwitchTrackOff", contrast ? ink : Tone(0xFFD6D9DE, 0xFF474952));
        Paint("SwitchKnobBrush", contrast ? paper : Colors.White);
        Paint("FormPanelBrush", contrast ? paper : Argb(0x0D7F7F7F));
        Paint("ButtonBackground", contrast ? paper : Argb(0x207F7F7F));
        Paint("ButtonBackgroundPointerOver", contrast ? paper : Argb(0x337F7F7F));
        Paint("ButtonBackgroundPressed", contrast ? paper : Argb(0x457F7F7F));
        Paint("ButtonBackgroundDisabled", contrast ? paper : Argb(0x127F7F7F));
        Paint("ButtonBorderBrush", contrast ? ink : Colors.Transparent);
        Paint("TextControlBackground", contrast ? paper : Tone(0x80FFFFFF, 0xFF20232C));
        Paint("AccentFillColorDefaultBrush", accent);
        Paint("AccentButtonBackground", accent);
        // Keep hover and pressed text readable even for a very pale or dark user accent.
        Color Variant(double amount)
        {
            byte Shift(byte channel) => (byte)Math.Round(channel + (onAccent.R == 0 ? 255 - channel : -channel) * amount);
            return Color.FromArgb(255, Shift(accent.R), Shift(accent.G), Shift(accent.B));
        }
        Paint("AccentFillColorSecondaryBrush", contrast ? accent : Variant(.09));
        Paint("AccentFillColorTertiaryBrush", contrast ? accent : Variant(.18));
        Paint("TextOnAccentFillColorPrimaryBrush", onAccent);
        Paint("AccentTextFillColorPrimaryBrush", contrast ? ink :
            _customAccent is { } custom && (dark ? Luminance(custom) >= .32 : Luminance(custom) <= .14)
                ? custom : Tone(0xFF1587F8, 0xFF71B8FF));
        var popover = (AcrylicBrush)Application.Current.Resources["DesktopPopoverBrush"];
        PopoverColor = contrast ? paper : Tone(0xFFFBFBFC, 0xFF292C34);
        popover.TintColor = popover.FallbackColor = PopoverColor;
        popover.AlwaysUseFallback = !translucent || Smoke.Enabled;
        if (_customTitle)
        {
            var caption = AppWindow.TitleBar;
            caption.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
            caption.ButtonBackgroundColor = caption.ButtonInactiveBackgroundColor = Colors.Transparent;
            caption.ButtonForegroundColor = ink;
        }
        Host.ChildrenTransitions = MotionEnabled && !Smoke.Enabled
            ? new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 8 } } : null;
        AppearanceChanged?.Invoke();
    }

    // Compare black and white using linear sRGB, not the average of encoded channels.
    internal static Color AccentInk(Color color) => Luminance(color) > .179 ? Colors.Black : Colors.White;

    private static double Luminance(Color color)
    {
        static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
    }

    private static Color Argb(uint color) =>
        Color.FromArgb((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
}
