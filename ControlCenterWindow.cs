
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

using WpfButton = System.Windows.Controls.Button;
using WpfProgressBar = System.Windows.Controls.ProgressBar;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfRelativeSource = System.Windows.Data.RelativeSource;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfControl = System.Windows.Controls.Control;

namespace GoldControl.App;

/// <summary>
/// Compact, borderless headset status flyout opened from the tray.
/// </summary>
public sealed class ControlCenterWindow : Window
{
    private Ellipse _connectionDot;
    private TextBlock _battery;
    private TextBlock _volume;
    private WpfProgressBar _volumeBar;
    private TextBlock _microphone;
    private TextBlock _surround;
    private WpfComboBox _fallbackDeviceCombo;
    private bool _updatingFallbackDevice;
    private string _lastFallbackListKey = string.Empty;
    private string? _lastSelectedFallbackId;

    public event Action<string?>? FallbackDeviceSelectionChanged;
    public event Action? RefreshPlaybackDevicesRequested;

    public event Action? OpenGoldControlRequested;

    public ControlCenterWindow()
    {
        Title = "Sony Gold Headset";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;

        var root = new Border
        {
            Background = MakeBrush("#171E2A"),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(15),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 5,
                Opacity = 0.42
            }
        };

        root.SetResourceReference(Border.BackgroundProperty, "GoldSurfaceBackground");

        var stack = new StackPanel();

        // Header: device name followed by the live connection indicator.
        // Keep the battery percentage aligned to the far right of the same row.
        var headerRow = new Grid { Margin = new Thickness(1, 0, 0, 11) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var deviceTitleRow = new StackPanel();
        deviceTitleRow.Orientation = System.Windows.Controls.Orientation.Horizontal;
        deviceTitleRow.VerticalAlignment = VerticalAlignment.Center;
        deviceTitleRow.Children.Add(new TextBlock
        {
            Text = "Sony Gold Headset",
            Foreground = MakeBrush("#F4F6FA"),
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        _connectionDot = new Ellipse
        {
            Width = 8.4,
            Height = 8.4,
            Fill = MakeBrush("#70DDA5"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 1, 0, 0)
        };
        deviceTitleRow.Children.Add(_connectionDot);
        headerRow.Children.Add(deviceTitleRow);

        _battery = ValueText("Unknown", 18, "#70DDA5");
        _battery.FontWeight = FontWeights.Bold;
        _battery.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_battery, 2);
        headerRow.Children.Add(_battery);
        stack.Children.Add(headerRow);

        // Feature indicators sit at the top of the flyout.
        var featureGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        featureGrid.ColumnDefinitions.Add(new ColumnDefinition());
        featureGrid.ColumnDefinitions.Add(new ColumnDefinition());

        featureGrid.Children.Add(FeatureTile("MICROPHONE", out _microphone, "Unknown", 0));
        featureGrid.Children.Add(FeatureTile("SURROUND", out _surround, "Unknown", 1));
        stack.Children.Add(featureGrid);

        // Full-width volume control.
        var volumePanel = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 10),
            Margin = new Thickness(0, 0, 0, 2)
        };

        volumePanel.SetResourceReference(Border.BackgroundProperty, "GoldSurfaceAltBackground");
        volumePanel.SetResourceReference(Border.BorderBrushProperty, "GoldBorderBrush");

        var volumeStack = new StackPanel();
        var volumeHeader = new Grid();
        volumeHeader.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        volumeHeader.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = GridLength.Auto
        });

        var volumeHeading = new TextBlock
        {
            Text = "HEADSET VOLUME",
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        volumeHeading.SetResourceReference(TextBlock.ForegroundProperty, "GoldTileHeadingBrush");
        volumeHeader.Children.Add(volumeHeading);

        _volume = ValueText("Unknown", 14);
        Grid.SetColumn(_volume, 1);
        volumeHeader.Children.Add(_volume);
        volumeStack.Children.Add(volumeHeader);

        _volumeBar = new WpfProgressBar
        {
            Minimum = 0,
            Maximum = 10,
            Value = 0,
            Height = 7,
            Margin = new Thickness(0, 8, 0, 0),
            Background = MakeBrush("#394557"),
            Foreground = MakeBrush("#70DDA5"),
            BorderThickness = new Thickness(0)
        };

        volumeStack.Children.Add(_volumeBar);
        volumePanel.Child = volumeStack;
        stack.Children.Add(volumePanel);

        var openButton = new WpfButton
        {
            Content = "Open GoldControl",
            Height = 39,
            Background = ThemeManager.AccentBrush,
            Foreground = MakeBrush("#F4F6FA"),
            BorderThickness = new Thickness(0),
            FocusVisualStyle = null,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        openButton.SetResourceReference(WpfControl.BackgroundProperty, "GoldAccentBrush");
        openButton.SetResourceReference(WpfControl.ForegroundProperty, "GoldButtonForeground");
        openButton.Template = BorderlessButtonTemplate(10);
        openButton.Click += (_, _) =>
        {
            Hide();
            OpenGoldControlRequested?.Invoke();
        };

        stack.Children.Add(openButton);
        var fallbackLabel = new TextBlock
        {
            Text = "FALLBACK / RESTORE PLAYBACK DEVICE",
            Foreground = MakeBrush("#929FB2"),
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(1, 12, 0, 5)
        };
        stack.Children.Add(fallbackLabel);

        var fallbackRow = new Grid { Margin = new Thickness(0, 0, 0, 1) };
        fallbackRow.ColumnDefinitions.Add(new ColumnDefinition());
        fallbackRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _fallbackDeviceCombo = new WpfComboBox
        {
            MinHeight = 31,
            Padding = new Thickness(6, 3, 6, 3),
            DisplayMemberPath = "FriendlyName",
            Style = (Style)System.Windows.Application.Current.FindResource("GoldPlaybackComboBoxStyle")
        };
        _fallbackDeviceCombo.SelectionChanged += (_, _) =>
        {
            if (!_updatingFallbackDevice && _fallbackDeviceCombo.SelectedItem is PlaybackDeviceOption selected)
            {
                _lastSelectedFallbackId = selected.DeviceId;
                FallbackDeviceSelectionChanged?.Invoke(selected.DeviceId);
            }
        };
        fallbackRow.Children.Add(_fallbackDeviceCombo);

        var refreshButton = new WpfButton
        {
            Content = "↻",
            Width = 34,
            Height = 31,
            Margin = new Thickness(6, 0, 0, 0),
            Background = ThemeManager.AccentBrush,
            Foreground = MakeBrush("#F4F6FA"),
            BorderThickness = new Thickness(0),
            ToolTip = "Refresh available Windows playback devices"
        };
        refreshButton.SetResourceReference(WpfControl.BackgroundProperty, "GoldAccentBrush");
        refreshButton.SetResourceReference(WpfControl.ForegroundProperty, "GoldButtonForeground");
        refreshButton.Template = BorderlessButtonTemplate(7);
        refreshButton.Click += (_, _) => RefreshPlaybackDevicesRequested?.Invoke();
        Grid.SetColumn(refreshButton, 1);
        fallbackRow.Children.Add(refreshButton);
        stack.Children.Add(fallbackRow);

        var fallbackHint = new TextBlock
        {
            Text = "Used when the headset disconnects or powers off.",
            Foreground = MakeBrush("#929FB2"),
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(1, 4, 0, 0)
        };
        stack.Children.Add(fallbackHint);

        root.Child = stack;
        Content = root;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Loaded += (_, _) => ThemeManager.ApplyToWindow(this);
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;

        Deactivated += (_, _) =>
        {
            if (!_fallbackDeviceCombo.IsDropDownOpen)
                Hide();
        };
        Loaded += (_, _) => PositionNearTray();
    }

    private void OnThemeChanged(object? sender, EventArgs e) =>
        ThemeManager.ApplyToWindow(this);

    public void UpdateStatus(
        string connection,
        string battery,
        string volume,
        string microphone,
        string surround,
        WpfBrush batteryBrush,
        WpfBrush connectionBrush,
        WpfBrush connectionDotBrush)
    {
        // The header always shows the device name; connection state is conveyed
        // exclusively by the adjacent indicator dot.
        _ = connection;
        _ = connectionBrush;
        _battery.Text = battery;
        _battery.Foreground = batteryBrush;
        _volume.Text = volume;
        _microphone.Text = microphone;
        _surround.Text = surround;

        _volumeBar.Value = TryParseVolume(volume, out int volumeLevel)
            ? volumeLevel
            : 0;

        _connectionDot.Fill = connectionDotBrush;

        bool muted =
            microphone.Contains("Muted", StringComparison.OrdinalIgnoreCase) &&
            !microphone.Contains("Unmuted", StringComparison.OrdinalIgnoreCase);

        _microphone.Foreground = muted
            ? MakeBrush("#FF666D")
            : microphone.Equals(
                "Unmuted",
                StringComparison.OrdinalIgnoreCase)
                ? MakeBrush("#70DDA5")
                : MakeBrush("#929FB2");

        _surround.Foreground = surround.Equals(
            "On",
            StringComparison.OrdinalIgnoreCase)
                ? MakeBrush("#70DDA5")
                : surround.Equals(
                    "Off",
                    StringComparison.OrdinalIgnoreCase)
                    ? MakeBrush("#FF666D")
                    : MakeBrush("#929FB2");
    }

    public void SetFallbackDevices(IEnumerable<PlaybackDeviceOption> devices, string? selectedDeviceId)
    {
        _updatingFallbackDevice = true;
        try
        {
            var items = devices.ToList();
            string listKey = string.Join("|", items.Select(item => item.DeviceId));
            if (!string.Equals(listKey, _lastFallbackListKey, StringComparison.Ordinal))
            {
                _fallbackDeviceCombo.ItemsSource = items;
                _lastFallbackListKey = listKey;
                _lastSelectedFallbackId = null;
            }

            if (!string.Equals(_lastSelectedFallbackId, selectedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                _fallbackDeviceCombo.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.DeviceId, selectedDeviceId, StringComparison.OrdinalIgnoreCase));
                _lastSelectedFallbackId = selectedDeviceId;
            }
        }
        finally
        {
            _updatingFallbackDevice = false;
        }
    }

    private static bool TryParseVolume(string value, out int level)
    {
        level = 0;
        int slash = value.IndexOf('/');

        if (slash < 0)
            return false;

        string number = value[..slash].Trim();

        return int.TryParse(number, out level) &&
               level is >= 0 and <= 10;
    }

    public void ShowFlyout()
    {
        PositionNearTray();

        if (!IsVisible)
            Show();

        Topmost = true;
        Activate();
    }

    private void PositionNearTray()
    {
        var area = SystemParameters.WorkArea;

        Left = Math.Max(
            area.Left + 8,
            area.Right - ActualWidth - 14);

        Top = Math.Max(
            area.Top + 8,
            area.Bottom - ActualHeight - 14);
    }

    private static UIElement FeatureTile(
        string label,
        out TextBlock value,
        string initial,
        int column)
    {
        var panel = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 8, 8),
            Margin = new Thickness(
                column == 0 ? 0 : 5,
                0,
                column == 0 ? 5 : 0,
                0)
        };
        panel.SetResourceReference(Border.BackgroundProperty, "GoldSurfaceAltBackground");
        panel.SetResourceReference(Border.BorderBrushProperty, "GoldBorderBrush");

        var content = new StackPanel();

        var heading = new TextBlock
        {
            Text = label,
            FontSize = 9,
            FontWeight = FontWeights.SemiBold
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "GoldTileHeadingBrush");
        content.Children.Add(heading);

        value = ValueText(initial, 14);
        value.Margin = new Thickness(0, 4, 0, 0);

        content.Children.Add(value);
        panel.Child = content;

        Grid.SetColumn(panel, column);

        return panel;
    }

    private static TextBlock ValueText(
        string text,
        double size,
        string color = "#F4F6FA") =>
        new()
        {
            Text = text,
            Foreground = MakeBrush(color),
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

    private static SolidColorBrush MakeBrush(string value)
    {
        var converted = WpfColorConverter.ConvertFromString(value);

        if (converted is not WpfColor color)
            throw new InvalidOperationException(
                $"Invalid colour value: {value}");

        var brush = new SolidColorBrush(color);
        brush.Freeze();

        return brush;
    }

    private static ControlTemplate BorderlessButtonTemplate(double radius)
    {
        var border = new FrameworkElementFactory(typeof(Border));

        border.SetBinding(
            Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background")
            {
                RelativeSource = WpfRelativeSource.TemplatedParent
            });

        border.SetValue(
            Border.CornerRadiusProperty,
            new CornerRadius(radius));

        var presenter = new FrameworkElementFactory(
            typeof(ContentPresenter));

        // Explicitly qualify the WPF enum to avoid name ambiguity.
        presenter.SetValue(
            ContentPresenter.HorizontalAlignmentProperty,
            System.Windows.HorizontalAlignment.Center);

        presenter.SetValue(
            ContentPresenter.VerticalAlignmentProperty,
            System.Windows.VerticalAlignment.Center);

        border.AppendChild(presenter);

        return new ControlTemplate(typeof(WpfButton))
        {
            VisualTree = border
        };
    }
}
