using Microsoft.Win32;
using System;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfApplication = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfControl = System.Windows.Controls.Control;
using WpfPanel = System.Windows.Controls.Panel;
using WpfSystemColors = System.Windows.SystemColors;

namespace GoldControl.App;

/// <summary>Follows Windows light/dark, accent-colour and High Contrast settings.</summary>
public static class ThemeManager
{
    private sealed class OriginalBrushes
    {
        public bool Captured;
        public WpfBrush? Background;
        public WpfBrush? Foreground;
        public WpfBrush? BorderBrush;
        public WpfBrush? Fill;
        public WpfBrush? Stroke;
    }

    private static readonly ConditionalWeakTable<DependencyObject, OriginalBrushes> Originals = new();

    public static event EventHandler? ThemeChanged;
    public static bool IsLightTheme { get; private set; }
    public static bool IsHighContrast { get; private set; }
    public static bool IsEffectiveLightTheme => Luminance(WindowBackgroundColor) > 0.55;
    public static WpfColor AccentColor { get; private set; } = WpfColor.FromRgb(0, 120, 215);
    public static WpfColor WindowBackgroundColor { get; private set; } = WpfColor.FromRgb(13, 17, 25);
    public static WpfColor ButtonColor { get; private set; } = WpfColor.FromRgb(0, 120, 215);
    public static WpfColor ButtonForegroundColor { get; private set; } = Colors.White;
    public static WpfBrush AccentBrush => new SolidColorBrush(ButtonColor);

    private static string? _customBackgroundColorHex;
    private static string? _customButtonColorHex;
    private static string? _customTileHeadingColorHex;
    public static WpfColor TileHeadingColor { get; private set; } = WpfColor.FromRgb(146, 159, 178);

    public static void SetCustomColors(string? backgroundHex, string? buttonHex, string? tileHeadingHex = null)
    {
        _customBackgroundColorHex = NormalizeHexColor(backgroundHex);
        _customButtonColorHex = NormalizeHexColor(buttonHex);
        _customTileHeadingColorHex = NormalizeHexColor(tileHeadingHex);
        ApplyApplicationPalette();
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string? NormalizeHexColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string candidate = value.Trim();
        if (!candidate.StartsWith('#')) candidate = "#" + candidate;
        if (candidate.Length == 7 && candidate[1..].All(Uri.IsHexDigit))
            return candidate.ToUpperInvariant();
        return null;
    }

    private static bool TryParseHexColor(string? value, out WpfColor color)
    {
        color = default;
        string? normalized = NormalizeHexColor(value);
        if (normalized is null) return false;
        try
        {
            color = WpfColor.FromRgb(
                Convert.ToByte(normalized.Substring(1, 2), 16),
                Convert.ToByte(normalized.Substring(3, 2), 16),
                Convert.ToByte(normalized.Substring(5, 2), 16));
            return true;
        }
        catch { return false; }
    }

    public static void Initialize()
    {
        ReadWindowsSettings();
        try { SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; }
        catch { /* Startup palette remains usable if the registry notification hook is unavailable. */ }
        ApplyApplicationPalette();
    }

    public static void Shutdown()
    {
        try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; }
        catch { }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.Color or UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle))
            return;

        WpfApplication.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            ReadWindowsSettings();
            ApplyApplicationPalette();
            ThemeChanged?.Invoke(null, EventArgs.Empty);
        }));
    }

    private static void ReadWindowsSettings()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("AppsUseLightTheme");
            IsLightTheme = value is null || Convert.ToInt32(value) != 0;
        }
        catch { IsLightTheme = true; }

        IsHighContrast = SystemParameters.HighContrast;
        AccentColor = IsHighContrast ? WpfSystemColors.HighlightColor : ReadAccentColor();
    }

    private static WpfColor ReadAccentColor()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            object? raw = key?.GetValue("AccentColor");
            if (raw is int signed)
            {
                uint value = unchecked((uint)signed);
                return WpfColor.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16));
            }
        }
        catch { }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            object? raw = key?.GetValue("AccentColorMenu");
            if (raw is int signed)
            {
                uint value = unchecked((uint)signed);
                return WpfColor.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16));
            }
        }
        catch { }

        return WpfColor.FromRgb(0, 120, 215);
    }

    private static void ApplyApplicationPalette()
    {
        var app = WpfApplication.Current;
        if (app is null) return;

        WpfColor window = IsHighContrast ? WpfSystemColors.WindowColor : IsLightTheme
            ? WpfColor.FromRgb(246, 247, 249) : WpfColor.FromRgb(13, 17, 25);
        WpfColor accent = IsHighContrast
            ? WpfSystemColors.HighlightColor
            : AccentColor;

        if (!IsHighContrast && TryParseHexColor(_customBackgroundColorHex, out WpfColor customBackground))
            window = customBackground;
        if (!IsHighContrast && TryParseHexColor(_customButtonColorHex, out WpfColor customButton))
            accent = customButton;

        double windowLuminance = Luminance(window);
        bool lightSurface = windowLuminance > 0.55;
        WpfColor surface = IsHighContrast ? WpfSystemColors.WindowColor
            : Blend(window, lightSurface ? Colors.Black : Colors.White, lightSurface ? 0.035 : 0.085);
        WpfColor surfaceAlt = IsHighContrast ? WpfSystemColors.WindowColor
            : Blend(window, lightSurface ? Colors.Black : Colors.White, lightSurface ? 0.075 : 0.15);
        WpfColor text = IsHighContrast ? WpfSystemColors.WindowTextColor
            : windowLuminance > 0.55 ? WpfColor.FromRgb(31, 37, 46) : WpfColor.FromRgb(245, 246, 250);
        WpfColor secondary = IsHighContrast ? WpfSystemColors.WindowTextColor
            : windowLuminance > 0.55 ? WpfColor.FromRgb(76, 86, 101) : WpfColor.FromRgb(186, 196, 211);
        WpfColor muted = IsHighContrast ? WpfSystemColors.WindowTextColor
            : windowLuminance > 0.55 ? WpfColor.FromRgb(111, 121, 135) : WpfColor.FromRgb(146, 159, 178);
        WpfColor tileHeading = IsHighContrast ? WpfSystemColors.WindowTextColor : muted;
        if (!IsHighContrast && TryParseHexColor(_customTileHeadingColorHex, out WpfColor customTileHeading))
            tileHeading = customTileHeading;
        WpfColor border = IsHighContrast ? WpfSystemColors.WindowTextColor
            : Blend(window, lightSurface ? Colors.Black : Colors.White, 0.22);
        WpfColor hover = IsHighContrast ? WpfSystemColors.HighlightColor
            : Blend(accent, window, 0.78);

        WindowBackgroundColor = window;
        ButtonColor = accent;
        ButtonForegroundColor = Luminance(accent) > 0.58
            ? WpfColor.FromRgb(24, 28, 35)
            : Colors.White;

        SetBrush(app, "GoldWindowBackground", window);
        SetBrush(app, "GoldSurfaceBackground", surface);
        SetBrush(app, "GoldSurfaceAltBackground", surfaceAlt);
        SetBrush(app, "GoldTextPrimary", text);
        SetBrush(app, "GoldTextSecondary", secondary);
        SetBrush(app, "GoldTextMuted", muted);
        TileHeadingColor = tileHeading;
        SetBrush(app, "GoldTileHeadingBrush", tileHeading);
        SetBrush(app, "GoldBorderBrush", border);
        SetBrush(app, "GoldComboHoverBrush", hover);
        SetBrush(app, "GoldAccentBrush", accent);
        SetBrush(app, "GoldButtonForeground", ButtonForegroundColor);
        SetBrush(app, "GoldAccentHoverBrush", IsHighContrast
            ? WpfSystemColors.HighlightColor
            : Blend(accent, ButtonForegroundColor, 0.13));
        app.Resources["GoldAccentColor"] = accent;
    }

    private static double Luminance(WpfColor color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static void SetBrush(WpfApplication app, string key, WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        app.Resources[key] = brush;
    }

    private static WpfColor Blend(WpfColor a, WpfColor b, double amount)
    {
        byte Mix(byte x, byte y) => (byte)Math.Clamp((int)Math.Round(x * (1 - amount) + y * amount), 0, 255);
        return WpfColor.FromRgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }

    public static void ApplyToWindow(Window window)
    {
        if (window is null) return;
        ApplyApplicationPalette();
        ApplyTree(window);
    }

    private static void ApplyTree(DependencyObject node)
    {
        ApplyElement(node);
        int count;
        try { count = VisualTreeHelper.GetChildrenCount(node); }
        catch { return; }
        for (int i = 0; i < count; i++) ApplyTree(VisualTreeHelper.GetChild(node, i));
    }

    private static void ApplyElement(DependencyObject node)
    {
        OriginalBrushes original = Originals.GetValue(node, _ => new OriginalBrushes());

        if (!original.Captured)
        {
            if (node is WpfControl c)
            {
                original.Background = c.Background;
                original.Foreground = c.Foreground;
                original.BorderBrush = c.BorderBrush;
            }
            else if (node is Border b)
            {
                original.Background = b.Background;
                original.BorderBrush = b.BorderBrush;
            }
            else if (node is WpfPanel p) original.Background = p.Background;
            else if (node is TextBlock t) original.Foreground = t.Foreground;
            else if (node is Shape s)
            {
                original.Fill = s.Fill;
                original.Stroke = s.Stroke;
            }
            original.Captured = true;
        }

        if (IsHighContrast)
        {
            if (node is WpfControl hc)
            {
                hc.SetCurrentValue(WpfControl.BackgroundProperty, WpfSystemColors.WindowBrush);
                hc.SetCurrentValue(WpfControl.ForegroundProperty, WpfSystemColors.WindowTextBrush);
                hc.SetCurrentValue(WpfControl.BorderBrushProperty, WpfSystemColors.WindowTextBrush);
            }
            else if (node is Border hb)
            {
                hb.SetCurrentValue(Border.BackgroundProperty, WpfSystemColors.WindowBrush);
                hb.SetCurrentValue(Border.BorderBrushProperty, WpfSystemColors.WindowTextBrush);
            }
            else if (node is WpfPanel hp && original.Background is not null)
                hp.SetCurrentValue(WpfPanel.BackgroundProperty, WpfSystemColors.WindowBrush);
            else if (node is TextBlock ht)
                ht.SetCurrentValue(TextBlock.ForegroundProperty, WpfSystemColors.WindowTextBrush);
            return;
        }

        if (!IsEffectiveLightTheme)
        {
            RestoreOriginals(node, original);
            return;
        }

        if (node is WpfControl control)
        {
            control.SetCurrentValue(WpfControl.BackgroundProperty, Transform(original.Background, BrushRole.Background));
            control.SetCurrentValue(WpfControl.ForegroundProperty, Transform(original.Foreground, BrushRole.Foreground));
            control.SetCurrentValue(WpfControl.BorderBrushProperty, Transform(original.BorderBrush, BrushRole.Border));
        }
        else if (node is Border border)
        {
            border.SetCurrentValue(Border.BackgroundProperty, Transform(original.Background, BrushRole.Background));
            border.SetCurrentValue(Border.BorderBrushProperty, Transform(original.BorderBrush, BrushRole.Border));
        }
        else if (node is WpfPanel panel && original.Background is not null)
            panel.SetCurrentValue(WpfPanel.BackgroundProperty, Transform(original.Background, BrushRole.Background));
        else if (node is TextBlock text)
            text.SetCurrentValue(TextBlock.ForegroundProperty, Transform(original.Foreground, BrushRole.Foreground));
        else if (node is Shape shape)
        {
            shape.SetCurrentValue(Shape.FillProperty, Transform(original.Fill, BrushRole.Shape));
            shape.SetCurrentValue(Shape.StrokeProperty, Transform(original.Stroke, BrushRole.Border));
        }
    }

    private enum BrushRole { Background, Foreground, Border, Shape }

    private static WpfBrush? Transform(WpfBrush? brush, BrushRole role)
    {
        if (brush is not SolidColorBrush solid) return brush;
        WpfColor c = solid.Color;
        // Preserve the exact user-selected colours instead of mapping them
        // through the automatic light/dark compatibility transform.
        if (c == WindowBackgroundColor || c == ButtonColor || c == ButtonForegroundColor)
            return brush;

        double max = Math.Max(c.R, Math.Max(c.G, c.B));
        double min = Math.Min(c.R, Math.Min(c.G, c.B));
        double saturation = max == 0 ? 0 : (max - min) / max;
        // Preserve semantic red/green/orange/purple status colours and other saturated accents.
        if (saturation > 0.28 || role == BrushRole.Shape) return brush;

        double luminance = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
        WpfColor mapped = role switch
        {
            BrushRole.Background => luminance < 0.16 ? WpfColor.FromRgb(246, 247, 249)
                : luminance < 0.42 ? WpfColor.FromRgb(255, 255, 255)
                : luminance < 0.72 ? WpfColor.FromRgb(237, 240, 244)
                : WpfColor.FromRgb(229, 233, 239),
            BrushRole.Foreground => luminance < 0.42 ? WpfColor.FromRgb(31, 37, 46)
                : luminance < 0.72 ? WpfColor.FromRgb(76, 86, 101)
                : WpfColor.FromRgb(91, 101, 116),
            BrushRole.Border => luminance < 0.55 ? WpfColor.FromRgb(211, 216, 224)
                : WpfColor.FromRgb(190, 198, 208),
            _ => c
        };
        var result = new SolidColorBrush(mapped);
        result.Freeze();
        return result;
    }

    private static void RestoreOriginals(DependencyObject node, OriginalBrushes original)
    {
        if (node is WpfControl c)
        {
            c.SetCurrentValue(WpfControl.BackgroundProperty, original.Background);
            c.SetCurrentValue(WpfControl.ForegroundProperty, original.Foreground);
            c.SetCurrentValue(WpfControl.BorderBrushProperty, original.BorderBrush);
        }
        else if (node is Border b)
        {
            b.SetCurrentValue(Border.BackgroundProperty, original.Background);
            b.SetCurrentValue(Border.BorderBrushProperty, original.BorderBrush);
        }
        else if (node is WpfPanel p && original.Background is not null)
            p.SetCurrentValue(WpfPanel.BackgroundProperty, original.Background);
        else if (node is TextBlock t)
            t.SetCurrentValue(TextBlock.ForegroundProperty, original.Foreground);
        else if (node is Shape s)
        {
            s.SetCurrentValue(Shape.FillProperty, original.Fill);
            s.SetCurrentValue(Shape.StrokeProperty, original.Stroke);
        }
    }
}
