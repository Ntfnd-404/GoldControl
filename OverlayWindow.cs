
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

using MediaBrush = System.Windows.Media.Brush;
using WpfSystemColors = System.Windows.SystemColors;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;

namespace GoldControl.App;

/// <summary>
/// Compact, non-activating Sony Gold headset notification.
/// </summary>
public sealed class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly TextBlock _detail;
    private readonly TextBlock _heading;
    private readonly Border _panel;
    private readonly Path _icon;
    private readonly DispatcherTimer _timer;
    private bool _persistentNotificationActive;

    private static readonly MediaBrush TextBrush = MakeBrush("#F5F7FB");
    private static readonly MediaBrush GreenBrush = MakeBrush("#70DDA5");
    private static readonly MediaBrush RedBrush = MakeBrush("#FF5B63");
    private static readonly MediaBrush YellowBrush = MakeBrush("#FFC33D");
    private static readonly MediaBrush BlueBrush = MakeBrush("#65B7FF");

    public OverlayWindow()
    {
        Width = 365;
        Height = 91;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = MediaBrushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;

        _panel = new Border
        {
            Background = MakeBrush("#F21A202B"),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(15, 12, 17, 12)
        };

        var layout = new Grid();
        layout.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(46) });
        layout.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _icon = new Path
        {
            Data = HeadsetGeometry,
            Stroke = GreenBrush,
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = MediaBrushes.Transparent,
            Width = 34,
            Height = 34,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };

        layout.Children.Add(_icon);

        var textStack = new StackPanel
        {
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0)
        };

        _heading = new TextBlock
        {
            Text = "Sony Gold Headset",
            Foreground = TextBrush,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        };
        textStack.Children.Add(_heading);

        _detail = new TextBlock
        {
            Text = "Waiting for headset status",
            Foreground = MakeBrush("#E3E8F0"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 270
        };

        textStack.Children.Add(_detail);
        Grid.SetColumn(textStack, 1);
        layout.Children.Add(textStack);

        _panel.Child = layout;
        Content = _panel;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Loaded += (_, _) => ApplyTheme();
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };

        _timer.Tick += (_, _) =>
        {
            _timer.Stop();

            if (!_persistentNotificationActive)
                Hide();
        };

        SourceInitialized += (_, _) => MakeClickThroughAndNonActivating();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    private void ApplyTheme()
    {
        if (ThemeManager.IsHighContrast)
        {
            _panel.Background = WpfSystemColors.WindowBrush;
            _panel.BorderBrush = WpfSystemColors.WindowTextBrush;
            _panel.BorderThickness = new Thickness(1);
            _heading.Foreground = WpfSystemColors.WindowTextBrush;
            _detail.Foreground = WpfSystemColors.WindowTextBrush;
            return;
        }

        _panel.BorderThickness = new Thickness(1);
        _panel.BorderBrush = ThemeManager.AccentBrush;
        MediaColor window = ThemeManager.WindowBackgroundColor;
        _panel.Background = new SolidColorBrush(
            MediaColor.FromArgb(242, window.R, window.G, window.B));
        bool lightBackground = (0.2126 * window.R + 0.7152 * window.G + 0.0722 * window.B) > 140;
        _heading.Foreground = MakeBrush(lightBackground ? "#FF202630" : "#FFF5F7FB");
        _detail.Foreground = MakeBrush(lightBackground ? "#FF414B59" : "#FFE3E8F0");
    }

    public void ShowNotification(
        string heading,
        string detail,
        int durationSeconds = 3,
        MediaBrush? indicatorBrush = null)
    {
        if (_persistentNotificationActive)
            return;

        _detail.Text = FormatStatus(heading, detail);
        SetIcon(heading, indicatorBrush);
        ShowForDuration(durationSeconds);
    }

    public void ShowPersistentNotification(
        string heading,
        string detail,
        MediaBrush? indicatorBrush = null)
    {
        _persistentNotificationActive = true;
        _timer.Stop();

        _detail.Text = FormatStatus(heading, detail);
        SetIcon(heading, indicatorBrush ?? RedBrush);

        PositionOverlay();

        if (!IsVisible)
            Show();

        Topmost = true;
    }

    public void ClosePersistentNotification()
    {
        if (!_persistentNotificationActive)
            return;

        _persistentNotificationActive = false;
        _timer.Stop();
        Hide();
    }

    // Compatibility wrappers for existing callers.
    public void ShowPersistentMuteNotification(
        string heading,
        string detail,
        MediaBrush? indicatorBrush = null) =>
        ShowPersistentNotification(heading, detail, indicatorBrush);

    public void ClosePersistentMuteNotification() =>
        ClosePersistentNotification();

    private void ShowForDuration(int durationSeconds)
    {
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(
            Math.Clamp(durationSeconds, 1, 8));

        PositionOverlay();

        if (!IsVisible)
            Show();

        Topmost = true;
        _timer.Start();
    }

    private static string FormatStatus(string heading, string detail)
    {
        string cleanDetail = detail
            .Replace("\r", " ")
            .Replace("\n", " · ")
            .Trim();

        cleanDetail = cleanDetail.Replace(
            "Microphone mute is ON · this warning stays visible until unmuted or disconnected",
            "");

        cleanDetail = cleanDetail
            .Replace("Microphone mute is ON", "")
            .Trim(' ', '·');

        if (heading.Contains("connected", StringComparison.OrdinalIgnoreCase) &&
            !heading.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(cleanDetail)
                ? "Connected"
                : cleanDetail;
        }

        if (heading.Contains("disconnected", StringComparison.OrdinalIgnoreCase))
            return "Disconnected";

        if (heading.Contains("connecting", StringComparison.OrdinalIgnoreCase))
            return "Connecting";

        if (heading.Contains("microphone muted", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(cleanDetail)
                ? "Microphone muted"
                : $"Microphone muted · {cleanDetail}";
        }

        if (heading.Contains("microphone unmuted", StringComparison.OrdinalIgnoreCase))
            return "Microphone unmuted";

        if (heading.Contains("volume", StringComparison.OrdinalIgnoreCase))
            return cleanDetail;

        if (heading.Contains("charging", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(cleanDetail)
                ? "Charging"
                : cleanDetail;
        }

        if (heading.Contains("battery", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(cleanDetail)
                ? heading
                : $"{heading} · {cleanDetail}";
        }

        if (string.IsNullOrWhiteSpace(cleanDetail))
            return heading;

        return $"{heading} · {cleanDetail}";
    }

    private void SetIcon(string heading, MediaBrush? suppliedBrush)
    {
        string key = heading.ToLowerInvariant();

        _icon.Data =
            key.Contains("microphone") ? MicrophoneGeometry :
            key.Contains("volume") ? SpeakerGeometry :
            key.Contains("battery") || key.Contains("charg") ? BatteryGeometry :
            HeadsetGeometry;

        _icon.Stroke = suppliedBrush ??
            (key.Contains("disconnect") ||
             (key.Contains("muted") && !key.Contains("unmuted"))
                ? RedBrush
                : key.Contains("connect") ||
                  key.Contains("unmuted") ||
                  key.Contains("charg")
                    ? GreenBrush
                    : key.Contains("volume")
                        ? BlueBrush
                        : YellowBrush);
    }

    private void PositionOverlay()
    {
        var area = SystemParameters.WorkArea;

        Left = Math.Max(area.Left, area.Right - Width - 22);
        Top = Math.Max(area.Top, area.Bottom - Height - 22);
    }

    private void MakeClickThroughAndNonActivating()
    {
        var handle = new WindowInteropHelper(this).Handle;

        long style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        style |= WsExTransparent | WsExToolWindow | WsExNoActivate;

        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style));
    }

    private static SolidColorBrush MakeBrush(string color)
    {
        var converted = MediaColorConverter.ConvertFromString(color);

        if (converted is not MediaColor mediaColor)
            throw new InvalidOperationException($"Invalid colour value: {color}");

        var brush = new SolidColorBrush(mediaColor);
        brush.Freeze();

        return brush;
    }

    private static readonly Geometry HeadsetGeometry =
        Geometry.Parse(
            "M 3,16 C 3,7 9,2 16,2 C 23,2 29,7 29,16 " +
            "M 3,16 L 3,23 Q 3,27 7,27 L 9,27 L 9,14 " +
            "L 7,14 Q 3,14 3,18 " +
            "M 29,16 L 29,23 Q 29,27 25,27 L 23,27 " +
            "L 23,14 L 25,14 Q 29,14 29,18");

    private static readonly Geometry MicrophoneGeometry =
        Geometry.Parse(
            "M 16,3 C 12,3 10,6 10,10 L 10,17 " +
            "C 10,21 12,23 16,23 C 20,23 22,21 22,17 " +
            "L 22,10 C 22,6 20,3 16,3 " +
            "M 6,15 C 6,22 10,27 16,27 C 22,27 26,22 26,15 " +
            "M 16,27 L 16,31 M 11,31 L 21,31");

    private static readonly Geometry SpeakerGeometry =
        Geometry.Parse(
            "M 3,12 L 9,12 L 17,5 L 17,27 L 9,20 L 3,20 Z " +
            "M 22,11 C 25,14 25,18 22,21 " +
            "M 25,7 C 31,13 31,19 25,25");

    private static readonly Geometry BatteryGeometry =
        Geometry.Parse(
            "M 6,8 L 26,8 Q 28,8 28,10 L 28,25 " +
            "Q 28,27 26,27 L 6,27 Q 4,27 4,25 L 4,10 " +
            "Q 4,8 6,8 M 11,5 L 21,5 " +
            "M 13,12 L 10,20 L 16,20 L 14,25 " +
            "L 22,16 L 16,16 L 18,12");

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(
        IntPtr hWnd,
        int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(
        IntPtr hWnd,
        int nIndex,
        IntPtr dwNewLong);
}
