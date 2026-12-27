
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using GoldControl.App.Services;
using NAudio.CoreAudioApi;
using System.Windows.Threading;
using System.ComponentModel;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;

namespace GoldControl.App;

public partial class MainWindow : Window
{
    private readonly SonyHidService _sony = new();

    private readonly string _cachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GoldControl",
        "last-headset-status.json");

    private readonly string _windowSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GoldControl",
        "window-settings.json");

    private sealed class WindowSettings
    {
        public double Width { get; set; }
        public double Height { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public WindowState WindowState { get; set; }
    }

    private bool _windowSettingsRestored;
    private WindowState _restoredWindowState = WindowState.Normal;

    private OverlayWindow? _overlay;
    private OverlayWindow Overlay => _overlay ??= new OverlayWindow();
    private UserSettings _settings = new();

    private bool _loadingSettings;
    private readonly ObservableCollection<PlaybackDeviceOption> _availablePlaybackDevices = new();
    private bool _hasReceivedLiveReport;
    private bool _liveDataActive;
    private bool _allowClose;

    // Monitoring and standby state.
    private bool _activeLogging;
    private bool _receiverAvailable;
    private bool _standbyDashboardShown;

    private CancellationTokenSource? _monitorCancellation;
    private Task? _monitorTask;

    private byte[]? _lastPersistedReport;

    private readonly DispatcherTimer _audioRefreshTimer =
        new() { Interval = TimeSpan.FromSeconds(1) };

    private int? _lastAppliedHeadsetVolume;
    private string? _lastAudioDeviceId;
    private bool _audioApiWarningLogged;

    private int? _currentHeadsetVolumeStep;

    private int? _previousBattery;
    private int? _previousVolume;
    private bool? _previousMuted;
    private bool? _previousCharging;
    private HeadsetLinkState? _previousHeadsetLinkState;
    private int? _previousBatteryForFullCharge;

    private int? _lastKnownBatteryPercent;
    private bool? _currentMicMuted;

    private readonly HashSet<int> _batteryThresholdsNotified = new();

    private Forms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _currentTrayIcon;
    private string? _lastTrayIconLabel;
    private string? _lastTrayIconTooltip;
    private ControlCenterWindow? _controlCenter;

    // BATTERY COLOURS

    private static readonly SolidColorBrush BatteryUnknownBrush =
        CreateBatteryBrush(146, 159, 178);

    private static readonly SolidColorBrush BatteryLowBrush =
        CreateBatteryBrush(255, 91, 99);

    private static readonly SolidColorBrush[] BatteryPalette =
        CreateBatteryPalette();

    private static SolidColorBrush CreateBatteryBrush(
        byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(
            System.Windows.Media.Color.FromRgb(red, green, blue));

        brush.Freeze();
        return brush;
    }

    private static byte InterpolateBatteryColour(
        byte start, byte end, double progress)
    {
        return (byte)Math.Clamp(
            Math.Round(start + ((end - start) * progress)),
            0, 255);
    }

    private static SolidColorBrush[] CreateBatteryPalette()
    {
        var palette = new SolidColorBrush[101];

        for (int value = 0; value <= 100; value++)
        {
            byte red;
            byte green;
            byte blue;

            if (value <= 10)
            {
                red = 255;
                green = 91;
                blue = 99;
            }
            else if (value <= 50)
            {
                double progress = (value - 10) / 40.0;

                red = InterpolateBatteryColour(255, 255, progress);
                green = InterpolateBatteryColour(91, 190, progress);
                blue = InterpolateBatteryColour(99, 75, progress);
            }
            else
            {
                double progress = (value - 50) / 50.0;

                red = InterpolateBatteryColour(255, 112, progress);
                green = InterpolateBatteryColour(190, 221, progress);
                blue = InterpolateBatteryColour(75, 165, progress);
            }

            palette[value] = CreateBatteryBrush(red, green, blue);
        }

        return palette;
    }

    private static WpfBrush GetBatteryBrush(int? percentage)
    {
        if (!percentage.HasValue)
            return BatteryUnknownBrush;

        return BatteryPalette[Math.Clamp(percentage.Value, 0, 100)];
    }

    private void SetBatteryDisplay(
        string text,
        int? percentage,
        string? toolTip = null)
    {
        BatteryStatus.Text = text;
        BatteryStatus.Foreground = GetBatteryBrush(percentage);

        if (toolTip is not null)
            BatteryStatus.ToolTip = toolTip;

        UpdateControlCenter();
    }

    // AUDIO ROUTING

    private const string HeadsetPlaybackDeviceName =
        "Speakers (Wireless Stereo Headset)";

    private const string PlaybackReminder =
        "The headset is still connected. Not default.";

    private const string FallbackSelectionReminder =
        "Choose an active fallback/restore playback device so GoldControl can switch Windows audio back when the headset powers off.";

    private bool _audioRoutingActive;
    private string? _headsetPlaybackDeviceId;

    private bool _playbackWarningActive;
    private string _playbackWarningDetail = string.Empty;

    private static readonly Role[] AudioRoles =
    {
        Role.Console,
        Role.Multimedia,
        Role.Communications
    };

    private enum HeadsetLinkState
    {
        Disconnected,
        PoweredOnWaitingForLink,
        Connected,
        OutOfRange,
        Unknown
    }

    private sealed class CachedHeadsetStatus
    {
        public int FormatVersion { get; set; } = 1;
        public DateTimeOffset ReceivedAt { get; set; }
        public byte[] RawReport { get; set; } = Array.Empty<byte>();
        public int? LastKnownBatteryPercent { get; set; }
    }

    public MainWindow()
    {
        InitializeComponent();
        ThemeManager.ThemeChanged += MainWindow_ThemeChanged;
        Loaded += (_, _) => ThemeManager.ApplyToWindow(this);

        RestoreWindowSettings();
        LoadSettingsIntoUi();

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;

        _audioRefreshTimer.Tick += (_, _) =>
        {
            if (_previousHeadsetLinkState != HeadsetLinkState.Connected)
                return;

            RefreshWindowsVolumeDisplay();
            UpdateControlCenter();
        };
    }

    private void MainWindow_ThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ThemeManager.ApplyToWindow(this);
            UpdateColorPreviews();
        }));
    }

    // CUSTOM WINDOW CHROME

    private void MinimizeWindowButton_Click(
        object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeWindowButton_Click(
        object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

        UpdateMaximizeButtonGlyph();
    }

    private void CloseWindowButton_Click(
        object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void UpdateMaximizeButtonGlyph()
    {
        if (MaximizeWindowButton is not null)
        {
            MaximizeWindowButton.Content =
                WindowState == WindowState.Maximized ? "" : "";
        }
    }

    // WINDOW SIZE AND POSITION

    private void RestoreWindowSettings()
    {
        try
        {
            if (!File.Exists(_windowSettingsPath))
                return;

            var settings =
                JsonSerializer.Deserialize<WindowSettings>(
                    File.ReadAllText(_windowSettingsPath));

            if (settings is null ||
                settings.Width <= 0 ||
                settings.Height <= 0 ||
                double.IsNaN(settings.Width) ||
                double.IsNaN(settings.Height) ||
                double.IsInfinity(settings.Width) ||
                double.IsInfinity(settings.Height))
            {
                return;
            }

            Width = Math.Max(MinWidth, settings.Width);
            Height = Math.Max(MinHeight, settings.Height);

            if (!double.IsNaN(settings.Left) &&
                !double.IsInfinity(settings.Left) &&
                !double.IsNaN(settings.Top) &&
                !double.IsInfinity(settings.Top))
            {
                Left = settings.Left;
                Top = settings.Top;
            }

            _restoredWindowState =
                settings.WindowState == WindowState.Maximized
                    ? WindowState.Maximized
                    : WindowState.Normal;

            _windowSettingsRestored = true;
        }
        catch (Exception ex)
        {
            LogWindowSettings(
                $"Could not restore window settings: {ex.Message}");
        }
    }

    private void ApplyRestoredWindowState()
    {
        if (_windowSettingsRestored)
            WindowState = _restoredWindowState;
    }

    private void SaveWindowSettings()
    {
        try
        {
            Rect bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            if (bounds.Width <= 0 || bounds.Height <= 0 ||
                double.IsNaN(bounds.Width) ||
                double.IsNaN(bounds.Height) ||
                double.IsInfinity(bounds.Width) ||
                double.IsInfinity(bounds.Height))
            {
                return;
            }

            var settings = new WindowSettings
            {
                Width = bounds.Width,
                Height = bounds.Height,
                Left = bounds.Left,
                Top = bounds.Top,
                WindowState = WindowState == WindowState.Maximized
                    ? WindowState.Maximized
                    : WindowState.Normal
            };

            Directory.CreateDirectory(
                Path.GetDirectoryName(_windowSettingsPath)!);

            string tempPath = _windowSettingsPath + ".tmp";

            File.WriteAllText(
                tempPath,
                JsonSerializer.Serialize(
                    settings,
                    new JsonSerializerOptions { WriteIndented = true }));

            File.Move(tempPath, _windowSettingsPath, true);
        }
        catch (Exception ex)
        {
            LogWindowSettings(
                $"Could not save window settings: {ex.Message}");
        }
    }

    private void LogWindowSettings(string message)
    {
        System.Diagnostics.Debug.WriteLine(
            $"[GoldControl] {message}");
    }

    // SETTINGS

    private void LoadSettingsIntoUi()
    {
        _loadingSettings = true;
        _settings = UserSettings.Load();
        ThemeManager.SetCustomColors(
            _settings.CustomBackgroundColorHex,
            _settings.CustomButtonColorHex,
            _settings.CustomTileHeadingColorHex);
        UpdateColorPreviews();

        VolumeOverlayCheck.IsChecked = _settings.VolumeOverlayEnabled;
        ConnectionOverlayCheck.IsChecked = _settings.ConnectionOverlayEnabled;
        BatteryOverlayCheck.IsChecked = _settings.BatteryOverlayEnabled;
        Battery50Check.IsChecked = _settings.Battery50Enabled;
        Battery20Check.IsChecked = _settings.Battery20Enabled;
        Battery10Check.IsChecked = _settings.Battery10Enabled;
        ChargingAlertCheck.IsChecked = _settings.ChargingAlertEnabled;
        ChargingDisconnectedAlertCheck.IsChecked =
            _settings.ChargingDisconnectedAlertEnabled;
        KeepInTrayCheck.IsChecked = _settings.KeepInSystemTray;
        FullChargeAlertCheck.IsChecked = _settings.FullChargeAlertEnabled;
        RefreshPlaybackDeviceList(selectSavedDevice: true);

        SetLogExpanded(_settings.LogExpanded, save: false);

        _loadingSettings = false;
    }

    private void UpdateColorPreviews()
    {
        BackgroundColorPreview.Background = new System.Windows.Media.SolidColorBrush(
            ThemeManager.WindowBackgroundColor);
        ButtonColorPreview.Background = new System.Windows.Media.SolidColorBrush(
            ThemeManager.ButtonColor);
        TileHeadingColorPreview.Background = new System.Windows.Media.SolidColorBrush(
            ThemeManager.TileHeadingColor);
    }

    private static Drawing.Color ToDrawingColor(System.Windows.Media.Color color) =>
        Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);

    private void ChooseBackgroundColorButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog
        {
            FullOpen = true,
            SolidColorOnly = true,
            Color = ToDrawingColor(ThemeManager.WindowBackgroundColor)
        };

        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;

        _settings.CustomBackgroundColorHex =
            $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        _settings.Save();
        ThemeManager.SetCustomColors(
            _settings.CustomBackgroundColorHex,
            _settings.CustomButtonColorHex,
            _settings.CustomTileHeadingColorHex);
        UpdateColorPreviews();
        Log($"Custom window background colour set to {_settings.CustomBackgroundColorHex}.");
    }

    private void ChooseButtonColorButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog
        {
            FullOpen = true,
            SolidColorOnly = true,
            Color = ToDrawingColor(ThemeManager.ButtonColor)
        };

        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;

        _settings.CustomButtonColorHex =
            $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        _settings.Save();
        ThemeManager.SetCustomColors(
            _settings.CustomBackgroundColorHex,
            _settings.CustomButtonColorHex,
            _settings.CustomTileHeadingColorHex);
        UpdateColorPreviews();
        Log($"Custom button colour set to {_settings.CustomButtonColorHex}.");
    }

    private void ChooseTileHeadingColorButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog
        {
            FullOpen = true,
            SolidColorOnly = true,
            Color = ToDrawingColor(ThemeManager.TileHeadingColor)
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        _settings.CustomTileHeadingColorHex =
            $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        _settings.Save();
        ThemeManager.SetCustomColors(_settings.CustomBackgroundColorHex,
            _settings.CustomButtonColorHex, _settings.CustomTileHeadingColorHex);
        UpdateColorPreviews();
        Log($"Custom tile heading colour set to {_settings.CustomTileHeadingColorHex}.");
    }

    private void ResetColorsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.CustomBackgroundColorHex = null;
        _settings.CustomButtonColorHex = null;
        _settings.CustomTileHeadingColorHex = null;
        _settings.Save();
        ThemeManager.SetCustomColors(null, null, null);
        UpdateColorPreviews();
        Log("Custom colours reset to Windows personalisation colours.");
    }

    private void RefreshPlaybackDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshPlaybackDeviceList(selectSavedDevice: true);
    }

    private void FallbackPlaybackDeviceCombo_DropDownOpened(object sender, EventArgs e)
    {
        RefreshPlaybackDeviceList(selectSavedDevice: false);
    }

    private void FallbackPlaybackDeviceCombo_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loadingSettings)
            return;

        if (FallbackPlaybackDeviceCombo.SelectedItem is PlaybackDeviceOption selected)
        {
            _settings.FallbackPlaybackDeviceId = selected.DeviceId;
            _settings.Save();
            Log($"Fallback/restore playback device set to: {selected.FriendlyName}");
            UpdateControlCenter();
            if (_previousHeadsetLinkState == HeadsetLinkState.Connected)
                RefreshAudioRoutingWarning();
        }
        else
        {
            _settings.FallbackPlaybackDeviceId = null;
            _settings.Save();
            UpdateControlCenter();
            // Changing or clearing the saved fallback never changes the active
            // Windows output. A later headset HID state report owns routing.
        }
    }

    private void RefreshPlaybackDeviceList(bool selectSavedDevice)
    {
        string? selectedId = selectSavedDevice
            ? _settings.FallbackPlaybackDeviceId
            : (FallbackPlaybackDeviceCombo.SelectedItem as PlaybackDeviceOption)?.DeviceId
                ?? _settings.FallbackPlaybackDeviceId;

        _loadingSettings = true;
        _availablePlaybackDevices.Clear();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var endpoints = enumerator.EnumerateAudioEndPoints(
                DataFlow.Render, DeviceState.Active);

            foreach (MMDevice endpoint in endpoints)
            {
                using (endpoint)
                {
                    _availablePlaybackDevices.Add(new PlaybackDeviceOption
                    {
                        DeviceId = endpoint.ID,
                        FriendlyName = endpoint.FriendlyName
                    });
                }
            }

            var sorted = _availablePlaybackDevices
                .OrderBy(device => device.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            _availablePlaybackDevices.Clear();
            foreach (PlaybackDeviceOption device in sorted)
                _availablePlaybackDevices.Add(device);

            FallbackPlaybackDeviceCombo.ItemsSource = _availablePlaybackDevices;
            FallbackPlaybackDeviceCombo.SelectedItem = _availablePlaybackDevices.FirstOrDefault(
                device => string.Equals(
                    device.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(selectedId) &&
                FallbackPlaybackDeviceCombo.SelectedItem is null)
            {
                Log("The saved fallback playback device is not currently available. Choose another output or reconnect the saved device.");
            }

            if (_availablePlaybackDevices.Count == 0)
                Log("No active Windows playback outputs were found for the fallback list.");
            else
                Log($"Found {_availablePlaybackDevices.Count} active Windows playback output(s) for fallback selection.");
        }
        catch (Exception ex)
        {
            Log($"Could not enumerate Windows playback outputs: {ex.Message}");
        }
        finally
        {
            _loadingSettings = false;
            UpdateControlCenter();
        }
    }

    private void SettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
            return;

        _settings.VolumeOverlayEnabled =
            VolumeOverlayCheck.IsChecked == true;

        _settings.ConnectionOverlayEnabled =
            ConnectionOverlayCheck.IsChecked == true;

        _settings.BatteryOverlayEnabled =
            BatteryOverlayCheck.IsChecked == true;

        _settings.Battery50Enabled =
            Battery50Check.IsChecked == true;

        _settings.Battery20Enabled =
            Battery20Check.IsChecked == true;

        _settings.Battery10Enabled =
            Battery10Check.IsChecked == true;

        _settings.ChargingAlertEnabled =
            ChargingAlertCheck.IsChecked == true;

        _settings.ChargingDisconnectedAlertEnabled =
            ChargingDisconnectedAlertCheck.IsChecked == true;

        _settings.KeepInSystemTray =
            KeepInTrayCheck.IsChecked == true;

        _settings.FullChargeAlertEnabled =
            FullChargeAlertCheck.IsChecked == true;

        _settings.Save();
        UpdatePersistentWarnings();

        if (_settings.KeepInSystemTray)
            EnsureTrayIcon();
        else if (_trayIcon is not null)
            _trayIcon.Visible = false;
    }

    // LOG DISPLAY

    private void LogToggleButton_Click(
        object sender, RoutedEventArgs e)
    {
        SetLogExpanded(
            DiagnosticLog.Visibility != Visibility.Visible,
            save: true);
    }

    private void SetLogExpanded(bool expanded, bool save)
    {
        DiagnosticLog.Visibility =
            expanded ? Visibility.Visible : Visibility.Collapsed;

        LogPlaceholder.Visibility =
            expanded ? Visibility.Collapsed : Visibility.Visible;

        LogToggleButton.Content =
            expanded ? "Hide log" : "Show log";

        _settings.LogExpanded = expanded;

        if (save && !_loadingSettings)
            _settings.Save();
    }

    // STARTUP

    private async void MainWindow_Loaded(
        object sender, RoutedEventArgs e)
    {
        ApplyRestoredWindowState();

        _activeLogging = false;
        _receiverAvailable = false;
        _standbyDashboardShown = false;
        _hasReceivedLiveReport = false;

        SetUnknownDashboard();

        if (_settings.KeepInSystemTray)
            EnsureTrayIcon();

        _audioRefreshTimer.Stop();

        _monitorCancellation = new CancellationTokenSource();

        _monitorTask = _sony.MonitorAsync(
            onReceiverFound: device =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // Quiet standby: no discovery diagnostics.
                })),

            onDiagnostic: message =>
                Dispatcher.BeginInvoke(new Action(() =>
                    Log(message))),

            onConnectionChanged: (connected, message) =>
                Dispatcher.BeginInvoke(new Action(() =>
                    SetConnectionState(connected, message))),

            onReport: report =>
                Dispatcher.BeginInvoke(new Action(() =>
                    ProcessLiveReport(report))),

            cancellationToken: _monitorCancellation.Token);

        try
        {
            await _monitorTask;
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _activeLogging = true;
            Log($"FATAL MONITOR ERROR: {ex.Message}");

            SetConnectionState(false, "Monitoring error");
        }
    }

    // SHUTDOWN

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        // Application shutdown must not change the Windows playback device.
        // Only headset HID state transitions control headset/fallback routing.
        ThemeManager.ThemeChanged -= MainWindow_ThemeChanged;
        SaveWindowSettings();
        _audioRefreshTimer.Stop();

        _activeLogging = false;

        _overlay?.Close();
        _controlCenter?.Close();
        _controlCenter = null;

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            Forms.ContextMenuStrip? trayMenu = _trayIcon.ContextMenuStrip;
            _trayIcon.ContextMenuStrip = null;
            _trayIcon.Dispose();
            trayMenu?.Dispose();
            _trayIcon = null;
        }

        _currentTrayIcon?.Dispose();
        _currentTrayIcon = null;

        _monitorCancellation?.Cancel();
        _monitorCancellation?.Dispose();
    }

    // TRAY AND CONTROL CENTER

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = true;
            UpdateTrayIcon();
            return;
        }

        var menu = new Forms.ContextMenuStrip
        {
            RenderMode = Forms.ToolStripRenderMode.System,
            Renderer = new Forms.ToolStripSystemRenderer(),
            BackColor = Drawing.SystemColors.Menu,
            ForeColor = Drawing.SystemColors.MenuText,
            Font = new Drawing.Font("Segoe UI", 9f)
        };

        var controlCenterItem =
            new Forms.ToolStripMenuItem("Control Center");

        controlCenterItem.Click +=
            (_, _) => ShowControlCenter();

        var openItem =
            new Forms.ToolStripMenuItem("Open GoldControl");

        openItem.Click +=
            (_, _) => RestoreFromTray();

        var exitItem =
            new Forms.ToolStripMenuItem("Exit");

        exitItem.Click += (_, _) =>
        {
            _allowClose = true;
            Close();
        };

        menu.Items.Add(controlCenterItem);
        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "Sony Gold Headset · waiting for headset",
            ContextMenuStrip = menu,
            Visible = false
        };

        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                ToggleControlCenter();
        };

        UpdateTrayIcon();
        _trayIcon.Visible = true;
    }

    private void UpdateControlCenter()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(
                new Action(UpdateControlCenter));

            return;
        }

        _controlCenter?.UpdateStatus(
            ConnectionStatus?.Text ?? "Disconnected",
            BatteryStatus?.Text ?? "Unknown",
            VolumeStatus?.Text ?? "Unknown",
            MicStatus?.Text ?? "Unknown",
            VssStatus?.Text ?? "Unknown",
            GetBatteryBrush(_lastKnownBatteryPercent),
            ConnectionStatus?.Text == "Connected" ? System.Windows.Media.Brushes.LimeGreen :
                ConnectionStatus?.Text == "Disconnected" ? System.Windows.Media.Brushes.Red : System.Windows.Media.Brushes.Orange,
            StatusIndicator?.Fill ?? System.Windows.Media.Brushes.Orange);
        _controlCenter?.SetFallbackDevices(
            _availablePlaybackDevices,
            _settings.FallbackPlaybackDeviceId);

        UpdateTrayIcon();
    }

    private void ToggleControlCenter()
    {
        if (_controlCenter?.IsVisible == true)
        {
            _controlCenter.Hide();
            return;
        }

        ShowControlCenter();
    }

    private void ShowControlCenter()
    {
        if (_controlCenter is null)
        {
            _controlCenter = new ControlCenterWindow();

            _controlCenter.OpenGoldControlRequested +=
                RestoreFromTray;
            _controlCenter.FallbackDeviceSelectionChanged += id =>
            {
                _settings.FallbackPlaybackDeviceId = id;
                _settings.Save();
                _loadingSettings = true;
                FallbackPlaybackDeviceCombo.SelectedItem = _availablePlaybackDevices.FirstOrDefault(
                    device => string.Equals(device.DeviceId, id, StringComparison.OrdinalIgnoreCase));
                _loadingSettings = false;
                Log("Fallback/restore playback device updated from Control Center.");
                if (_previousHeadsetLinkState == HeadsetLinkState.Connected)
                    RefreshAudioRoutingWarning();
                UpdateControlCenter();
            };
            _controlCenter.RefreshPlaybackDevicesRequested += () =>
                RefreshPlaybackDeviceList(selectSavedDevice: false);

            _controlCenter.Closed +=
                (_, _) => _controlCenter = null;
        }

        UpdateControlCenter();
        _controlCenter.ShowFlyout();
    }

    private void UpdateTrayIcon()
    {
        if (_trayIcon is null)
            return;

        bool connected =
            _previousHeadsetLinkState == HeadsetLinkState.Connected;

        bool liveData = _liveDataActive &&
            _previousHeadsetLinkState != HeadsetLinkState.Disconnected;

        string label = liveData && _lastKnownBatteryPercent.HasValue
            ? _lastKnownBatteryPercent.Value.ToString()
            : liveData ? "--" : "OFF";

        string tooltip = connected
            ? _lastKnownBatteryPercent.HasValue
                ? $"Sony Gold Headset · Connected · {_lastKnownBatteryPercent.Value}%"
                : "Sony Gold Headset · Connected"
            : liveData
                ? _lastKnownBatteryPercent.HasValue
                    ? $"Sony Gold Headset · {_lastKnownBatteryPercent.Value}%"
                    : "Sony Gold Headset · Headset detected"
                : "Sony Gold Headset · Disconnected";

        if (tooltip.Length > 63)
            tooltip = tooltip[..63];

        if (label == _lastTrayIconLabel &&
            tooltip == _lastTrayIconTooltip)
        {
            return;
        }

        using var bitmap = new Drawing.Bitmap(
            32, 32,
            Drawing.Imaging.PixelFormat.Format32bppArgb);

        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        using (var font = new Drawing.Font(
            "Segoe UI",
            label.Length >= 3 ? 16.5f : 23f,
            Drawing.FontStyle.Bold,
            Drawing.GraphicsUnit.Pixel))
        using (var brush = new Drawing.SolidBrush(Drawing.Color.Black))
        using (var format = new Drawing.StringFormat
        {
            Alignment = Drawing.StringAlignment.Center,
            LineAlignment = Drawing.StringAlignment.Center,
            Trimming = Drawing.StringTrimming.None,
            FormatFlags = Drawing.StringFormatFlags.NoWrap
        })
        {
            graphics.Clear(Drawing.Color.FromArgb(255, 255, 0));

            graphics.TextRenderingHint =
                Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            graphics.DrawString(
                label,
                font,
                brush,
                new Drawing.RectangleF(0, 0, 32, 32),
                format);
        }

        IntPtr iconHandle = bitmap.GetHicon();

        try
        {
            using var temporary =
                Drawing.Icon.FromHandle(iconHandle);

            var replacement =
                (Drawing.Icon)temporary.Clone();

            var previous = _currentTrayIcon;

            _currentTrayIcon = replacement;
            _trayIcon.Icon = replacement;

            previous?.Dispose();

            _lastTrayIconLabel = label;
            _lastTrayIconTooltip = tooltip;
        }
        finally
        {
            DestroyIcon(iconHandle);
        }

        _trayIcon.Text = tooltip;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void RestoreFromExternalLaunch()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RestoreFromExternalLaunch));
            return;
        }
        RestoreFromTray();
    }

    private void RestoreFromTray()
    {
        _controlCenter?.Hide();

        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Closing(
        object? sender, CancelEventArgs e)
    {
        if (_settings.KeepInSystemTray && !_allowClose)
        {
            e.Cancel = true;

            EnsureTrayIcon();
            Hide();
        }
    }

    private void MainWindow_StateChanged(
        object? sender, EventArgs e)
    {
        UpdateMaximizeButtonGlyph();

        if (_settings.KeepInSystemTray &&
            WindowState == WindowState.Minimized)
        {
            EnsureTrayIcon();
            Hide();
        }
    }

    // DASHBOARD DEFAULT

    private void SetUnknownDashboard()
    {
        _liveDataActive = false;
        SetBatteryDisplay("Unknown", null);

        _lastKnownBatteryPercent = null;

        VolumeStatus.Text = "Unknown";
        VolumeProgress.Value = 0;
        _currentHeadsetVolumeStep = null;

        WindowsVolumeStatus.Text = "Unavailable";

        VolumeSyncStatus.Text =
            "Waiting for live headset connection";

        MicStatus.Text = "Unknown";
        VssStatus.Text = "Unknown";

        MicIndicator.Fill = WpfBrushes.Gray;
        VssIndicator.Fill = WpfBrushes.Gray;

        MicStatus.Foreground = WpfBrushes.Gray;
        VssStatus.Foreground = WpfBrushes.Gray;

        ConnectionStatus.Text = "Disconnected";
        StatusIndicator.Fill = WpfBrushes.Red;

        LastReportStatus.Text =
            "Waiting for receiver and headset";

        LastReportStatus.Foreground =
            WpfBrushes.Goldenrod;

        _currentMicMuted = null;

        UpdateControlCenter();
    }

    private void ClearHeadsetReadingsForStandby()
    {
        SetBatteryDisplay(
            "Unknown",
            null,
            "Waiting for a connected headset.");

        _lastKnownBatteryPercent = null;

        VolumeStatus.Text = "Unknown";
        VolumeProgress.Value = 0;
        _currentHeadsetVolumeStep = null;

        VolumeSyncStatus.Text =
            "Waiting for headset connection";

        MicStatus.Text = "Unknown";
        VssStatus.Text = "Unknown";

        MicStatus.Foreground = WpfBrushes.Gray;
        VssStatus.Foreground = WpfBrushes.Gray;

        MicIndicator.Fill = WpfBrushes.Gray;
        VssIndicator.Fill = WpfBrushes.Gray;

        _currentMicMuted = null;

        _previousVolume = null;
        _previousMuted = null;
        _previousBattery = null;
        _previousCharging = null;
        _previousBatteryForFullCharge = null;

        _batteryThresholdsNotified.Clear();

        UpdatePersistentWarnings();
        UpdateControlCenter();
    }

    private void SetHeadsetPoweredOffDashboard(bool restoreAudioDevice = true)
    {
        _liveDataActive = false;
        SetBatteryDisplay(
            "0% · Off",
            0,
            "Headset is powered off.");

        _lastKnownBatteryPercent = null;

        VolumeStatus.Text = "0 / 10";
        VolumeProgress.Value = 0;
        _currentHeadsetVolumeStep = 0;

        VolumeSyncStatus.Text =
            "Headset powered off · waiting for headset data";

        MicStatus.Text = "Off";
        MicStatus.Foreground = WpfBrushes.Red;
        MicIndicator.Fill = WpfBrushes.Red;

        VssStatus.Text = "Off";
        VssStatus.Foreground = WpfBrushes.Red;
        VssIndicator.Fill = WpfBrushes.Red;

        ConnectionStatus.Text = "Disconnected";
        StatusIndicator.Fill = WpfBrushes.Red;

        _currentMicMuted = null;

        _previousVolume = null;
        _previousMuted = null;
        _previousBattery = null;
        _previousCharging = null;
        _previousBatteryForFullCharge = null;

        _batteryThresholdsNotified.Clear();

        if (restoreAudioDevice)
            RestorePreviousAudioDevices("headset powered off");
        UpdatePersistentWarnings();
        UpdateControlCenter();
    }

    // RECEIVER STATUS

    private void SetConnectionState(
        bool receiverAvailable,
        string message)
    {
        if (!receiverAvailable)
        {
            bool changed = _receiverAvailable;

            _receiverAvailable = false;

            // A receiver reconnect must begin a fresh live-report session.
            _hasReceivedLiveReport = false;
            _liveDataActive = false;

            _activeLogging = false;

            _audioRefreshTimer.Stop();

            _previousHeadsetLinkState =
                HeadsetLinkState.Disconnected;

            // Receiver removal is not a headset power-off signal; do not
            // change the Windows playback endpoint on this event.
            SetHeadsetPoweredOffDashboard(restoreAudioDevice: false);

            LastReportStatus.Text = "Receiver unavailable";
            UpdateTrayIcon();

            if (changed)
            {
                Log(
                    $"Receiver unavailable: {message}",
                    force: true);
            }

            return;
        }

        bool receiverJustAppeared = !_receiverAvailable;

        _receiverAvailable = true;

        if (receiverJustAppeared)
        {
            _activeLogging = false;
            _audioRefreshTimer.Stop();
            _hasReceivedLiveReport = false;
            _liveDataActive = false;
            _previousHeadsetLinkState = null;
            _standbyDashboardShown = false;

            SetUnknownDashboard();

            ConnectionStatus.Text = "Connecting";
            StatusIndicator.Fill = WpfBrushes.Goldenrod;

            LastReportStatus.Text =
                "Receiver detected · waiting for headset";

            UpdateTrayIcon();
            UpdateControlCenter();
        }
    }

    // LINK STATE DECODING

    private static HeadsetLinkState DecodeHeadsetLinkState(
        byte[] report)
    {
        if (report.Length < 6)
            return HeadsetLinkState.Unknown;

        byte stateA = report[4];
        byte stateB = report[5];

        byte linkStateA = (byte)(stateA & ~0x02);

        // This pair is the observed wireless-range-loss signature. It is
        // deliberately distinct from the power-off/disconnect signatures.
        if (stateA == 0x65 && stateB == 0x5B)
            return HeadsetLinkState.OutOfRange;

        if ((linkStateA == 0x69 && stateB == 0x59) ||
            (stateA == 0x61 && stateB == 0x5B))
        {
            return HeadsetLinkState.Disconnected;
        }

        if (stateA == 0x6D && stateB == 0x59)
            return HeadsetLinkState.PoweredOnWaitingForLink;

        if (stateA == 0x6D && stateB == 0x5A)
            return HeadsetLinkState.Connected;

        return HeadsetLinkState.Unknown;
    }

    // LINK STATE UPDATE

    private void UpdateHeadsetLinkState(
        byte[] report,
        bool showOverlay,
        bool isFirstLiveReport = false)
    {
        HeadsetLinkState decodedState =
            DecodeHeadsetLinkState(report);

        HeadsetLinkState previousState =
            _previousHeadsetLinkState ?? HeadsetLinkState.Unknown;

        // Range loss is silent and non-destructive: retain all readings and
        // the current audio routing. In particular, do not restore fallback.
        if (decodedState == HeadsetLinkState.OutOfRange)
        {
            _previousHeadsetLinkState = HeadsetLinkState.OutOfRange;
            ConnectionStatus.Text = "Headset detected";
            StatusIndicator.Fill = WpfBrushes.LimeGreen;
            UpdateTrayIcon();
            UpdateControlCenter();
            return;
        }

        HeadsetLinkState state;

        if (decodedState == HeadsetLinkState.Disconnected)
        {
            state = HeadsetLinkState.Disconnected;
        }
        else if (decodedState == HeadsetLinkState.Connected)
        {
            state = HeadsetLinkState.Connected;
        }
        else if (decodedState ==
                 HeadsetLinkState.PoweredOnWaitingForLink)
        {
            state = HeadsetLinkState.PoweredOnWaitingForLink;
        }
        else if (_previousHeadsetLinkState ==
                 HeadsetLinkState.Connected)
        {
            state = HeadsetLinkState.Connected;
        }
        else
        {
            state = HeadsetLinkState.PoweredOnWaitingForLink;
        }

        bool changed =
            !_previousHeadsetLinkState.HasValue ||
            _previousHeadsetLinkState.Value != state;

        if (state == HeadsetLinkState.Disconnected &&
            (changed || !_standbyDashboardShown))
        {
            Log(
                $"HEADSET DISCONNECTED/POWERED OFF. " +
                $"Previous state: {previousState}. " +
                $"HID report: {BitConverter.ToString(report)}",
                force: true);
        }

        _previousHeadsetLinkState = state;

        switch (state)
        {
            case HeadsetLinkState.Disconnected:

                _liveDataActive = false;
                _activeLogging = false;
                _audioRefreshTimer.Stop();

                ConnectionStatus.Text = "Disconnected";
                StatusIndicator.Fill = WpfBrushes.Red;

                _currentMicMuted = null;

                RestorePreviousAudioDevices(
                    "headset disconnected");

                UpdatePersistentWarnings();

                if (changed || !_standbyDashboardShown)
                    SetHeadsetPoweredOffDashboard(restoreAudioDevice: false);

                _standbyDashboardShown = true;

                break;

            case HeadsetLinkState.PoweredOnWaitingForLink:

                _activeLogging = false;
                _audioRefreshTimer.Stop();

                ConnectionStatus.Text = "Connecting";
                StatusIndicator.Fill = WpfBrushes.Goldenrod;

                RestorePreviousAudioDevices(
                    "headset waiting for wireless link");

                // Only clear readings when entering standby.
                // Repeated reports must not erase the dashboard.
                if (changed || !_standbyDashboardShown)
                    ClearHeadsetReadingsForStandby();

                _standbyDashboardShown = true;

                break;

            case HeadsetLinkState.Connected:

                _activeLogging = true;
                _standbyDashboardShown = false;

                ConnectionStatus.Text = "Connected";
                StatusIndicator.Fill = WpfBrushes.LimeGreen;

                if (changed || !_audioRoutingActive)
                    ActivateHeadsetAudioRouting();

                if (!_audioRefreshTimer.IsEnabled)
                {
                    RefreshWindowsVolumeDisplay();
                    _audioRefreshTimer.Start();
                }

                break;
        }

        if (showOverlay &&
            (changed || isFirstLiveReport) &&
            _settings.ConnectionOverlayEnabled)
        {
            string heading = state switch
            {
                HeadsetLinkState.Disconnected =>
                    "Headset disconnected",

                HeadsetLinkState.PoweredOnWaitingForLink =>
                    "Headset connecting",

                HeadsetLinkState.Connected =>
                    "Headset connected",

                _ => "Headset status"
            };

            string detail = state switch
            {
                HeadsetLinkState.Disconnected =>
                    "Headset is powered off or unavailable",

                HeadsetLinkState.PoweredOnWaitingForLink =>
                    "Waiting for wireless connection",

                HeadsetLinkState.Connected =>
                    BuildConnectedStats(),

                _ => string.Empty
            };

            WpfBrush dot =
                state == HeadsetLinkState.Disconnected
                    ? WpfBrushes.Red
                    : state == HeadsetLinkState.PoweredOnWaitingForLink
                        ? WpfBrushes.Goldenrod
                        : WpfBrushes.LimeGreen;

            int duration =
                state == HeadsetLinkState.Connected
                    ? 6
                    : _settings.OverlayDurationSeconds;

            Overlay.ShowNotification(
                heading,
                detail,
                duration,
                dot);
        }

        if (state == HeadsetLinkState.Connected && changed)
            Log("Headset connection confirmed: active monitoring started.");

        UpdateTrayIcon();
        UpdateControlCenter();
    }

    private string BuildConnectedStats()
    {
        string battery = _lastKnownBatteryPercent.HasValue
            ? $"Battery {_lastKnownBatteryPercent.Value}%"
            : (BatteryStatus.Text.StartsWith(
                    "Charging",
                    StringComparison.OrdinalIgnoreCase)
                ? BatteryStatus.Text
                : "Battery unknown");

        return $"Connected · {battery}";
    }

    // AUDIO ROUTING

    private void ActivateHeadsetAudioRouting()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? headsetId = FindHeadsetPlaybackDeviceId(enumerator);

            if (string.IsNullOrWhiteSpace(headsetId))
            {
                Log($"Audio routing skipped: active playback endpoint \"{HeadsetPlaybackDeviceName}\" was not found.");
                SetPlaybackWarning(true, PlaybackReminder);
                return;
            }

            _headsetPlaybackDeviceId = headsetId;
            _audioRoutingActive = true;
            Log($"Found headset playback endpoint. Device ID: {headsetId}");

            foreach (Role role in AudioRoles)
            {
                try
                {
                    using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                    if (string.Equals(current.ID, headsetId, StringComparison.OrdinalIgnoreCase))
                    {
                        Log($"Windows {role} already uses {HeadsetPlaybackDeviceName}.");
                        continue;
                    }

                    SetWindowsDefaultAudioEndpoint(headsetId, role);
                    Log($"Changed Windows {role} playback device to {HeadsetPlaybackDeviceName}.");
                }
                catch (Exception ex)
                {
                    Log($"Could not route Windows {role} playback device: {ex.Message}");
                }
            }

            _lastAppliedHeadsetVolume = null;
            _lastAudioDeviceId = null;
            RefreshWindowsVolumeDisplay();
            RefreshAudioRoutingWarning();
        }
        catch (Exception ex)
        {
            Log($"Audio routing error: {ex.Message}");
            SetPlaybackWarning(true, PlaybackReminder);
        }
    }

    private string? GetSelectedFallbackDeviceId(MMDeviceEnumerator enumerator)
    {
        string? selectedId = _settings.FallbackPlaybackDeviceId;
        if (string.IsNullOrWhiteSpace(selectedId))
            return null;

        try
        {
            using MMDevice selected = enumerator.GetDevice(selectedId);
            return selected.State == DeviceState.Active ? selected.ID : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindHeadsetPlaybackDeviceId(
        MMDeviceEnumerator enumerator)
    {
        var devices = enumerator.EnumerateAudioEndPoints(
            DataFlow.Render, DeviceState.Active);

        foreach (MMDevice device in devices)
        {
            using (device)
            {
                if (string.Equals(
                    device.FriendlyName,
                    HeadsetPlaybackDeviceName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return device.ID;
                }
            }
        }

        return null;
    }

    private void RefreshAudioRoutingWarning()
    {
        if (!_audioRoutingActive)
        {
            SetPlaybackWarning(
                ConnectionStatus?.Text == "Connected",
                ConnectionStatus?.Text == "Connected"
                    ? PlaybackReminder
                    : string.Empty);

            return;
        }

        if (string.IsNullOrWhiteSpace(_headsetPlaybackDeviceId))
        {
            SetPlaybackWarning(true, PlaybackReminder);
            return;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            foreach (Role role in AudioRoles)
            {
                try
                {
                    using var current =
                        enumerator.GetDefaultAudioEndpoint(
                            DataFlow.Render, role);

                    if (!string.Equals(
                        current.ID,
                        _headsetPlaybackDeviceId,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        SetPlaybackWarning(true, PlaybackReminder);
                        return;
                    }
                }
                catch
                {
                    SetPlaybackWarning(true, PlaybackReminder);
                    return;
                }
            }

            string? fallbackId = GetSelectedFallbackDeviceId(enumerator);
            if (string.IsNullOrWhiteSpace(fallbackId) ||
                string.Equals(fallbackId, _headsetPlaybackDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                SetPlaybackWarning(true, FallbackSelectionReminder);
            }
            else
            {
                SetPlaybackWarning(false, string.Empty);
            }
        }
        catch (Exception ex)
        {
            Log(
                $"Could not check Windows playback defaults: {ex.Message}");

            SetPlaybackWarning(true, PlaybackReminder);
        }
    }

    private void SetPlaybackWarning(bool active, string detail)
    {
        bool changed =
            _playbackWarningActive != active ||
            !string.Equals(
                _playbackWarningDetail,
                detail,
                StringComparison.Ordinal);

        _playbackWarningActive = active;
        _playbackWarningDetail = detail;

        UpdatePersistentWarnings();

        if (active && changed)
            Log($"Playback reminder: {detail}");
    }

    private void RestorePreviousAudioDevices(string reason)
    {
        if (!_audioRoutingActive || string.IsNullOrWhiteSpace(_headsetPlaybackDeviceId))
        {
            SetPlaybackWarning(false, string.Empty);
            return;
        }

        Log($"Restoring Windows playback defaults using the selected fallback device ({reason}).");
        bool restorePending = false;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? fallbackId = GetSelectedFallbackDeviceId(enumerator);
            string? fallbackName = null;

            if (!string.IsNullOrWhiteSpace(fallbackId))
            {
                using MMDevice fallback = enumerator.GetDevice(fallbackId);
                fallbackName = fallback.FriendlyName;
            }

            foreach (Role role in AudioRoles)
            {
                try
                {
                    using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                    if (!string.Equals(current.ID, _headsetPlaybackDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        // The user changed this role manually; do not override it.
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(fallbackId))
                    {
                        restorePending = true;
                        Log($"No active fallback/restore output is selected for Windows {role}. Choose one in GoldControl or Control Center.");
                        continue;
                    }

                    if (string.Equals(fallbackId, _headsetPlaybackDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        restorePending = true;
                        Log($"The selected fallback is the headset itself; cannot restore Windows {role} to it.");
                        continue;
                    }

                    SetWindowsDefaultAudioEndpoint(fallbackId, role);
                    Log($"Restored Windows {role} playback device to selected output: {fallbackName}.");
                }
                catch (Exception ex)
                {
                    restorePending = true;
                    Log($"Could not restore Windows {role} playback device: {ex.Message}. Will retry when the fallback selection changes or another headset-off report arrives.");
                }
            }
        }
        catch (Exception ex)
        {
            restorePending = true;
            Log($"Could not restore Windows playback devices: {ex.Message}");
        }

        if (!restorePending)
        {
            _audioRoutingActive = false;
            _headsetPlaybackDeviceId = null;
            _lastAppliedHeadsetVolume = null;
            _lastAudioDeviceId = null;
            RefreshWindowsVolumeDisplay();
        }
        else
        {
            Log("Playback restoration is pending. Select an active fallback output to complete restoration.");
        }

        SetPlaybackWarning(
            restorePending,
            restorePending
                ? "Select an active fallback/restore playback device to complete audio restoration."
                : string.Empty);
    }

    // WINDOWS DEFAULT ENDPOINT SETTER

    private static void SetWindowsDefaultAudioEndpoint(
        string deviceId, Role role)
    {
        ERole windowsRole = role switch
        {
            Role.Console => ERole.Console,
            Role.Multimedia => ERole.Multimedia,
            Role.Communications => ERole.Communications,
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };

        Type policyType = Type.GetTypeFromCLSID(
            new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"),
            throwOnError: true)!;

        object? policyObject = null;

        try
        {
            policyObject = Activator.CreateInstance(policyType);

            if (policyObject is not IPolicyConfig policy)
            {
                throw new InvalidOperationException(
                    "Could not create the Windows audio policy interface.");
            }

            int result =
                policy.SetDefaultEndpoint(deviceId, windowsRole);

            Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            if (policyObject is not null &&
                Marshal.IsComObject(policyObject))
            {
                Marshal.FinalReleaseComObject(policyObject);
            }
        }
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();

        [PreserveSig]
        int SetDefaultEndpoint(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
            ERole role);
    }

    // HEADSET VOLUME -> WINDOWS

    private void ApplyHeadsetVolumeToWindows(int headsetStep)
    {
        if (headsetStep is < 0 or > 10)
            return;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            using var device =
                enumerator.GetDefaultAudioEndpoint(
                    DataFlow.Render, Role.Multimedia);

            if (!_audioRoutingActive ||
                string.IsNullOrWhiteSpace(_headsetPlaybackDeviceId) ||
                !string.Equals(
                    device.ID,
                    _headsetPlaybackDeviceId,
                    StringComparison.OrdinalIgnoreCase))
            {
                VolumeSyncStatus.Text =
                    "Headset volume not synced: headset playback device is not the Windows default.";

                RefreshAudioRoutingWarning();
                return;
            }

            if (_lastAppliedHeadsetVolume == headsetStep)
                return;

            float target = headsetStep / 10f;

            device.AudioEndpointVolume.MasterVolumeLevelScalar = target;

            _lastAppliedHeadsetVolume = headsetStep;
            _lastAudioDeviceId = device.ID;

            WindowsVolumeStatus.Text =
                $"{Math.Round(target * 100)}% · {device.FriendlyName}";

            VolumeSyncStatus.Text =
                $"Headset → Windows synced (step {headsetStep}/10). " +
                "Windows-to-headset control unavailable.";

            Log(
                $"Applied headset volume {headsetStep}/10 " +
                $"to {HeadsetPlaybackDeviceName} ({target:P0}).");

            _audioApiWarningLogged = false;
        }
        catch (Exception ex)
        {
            WindowsVolumeStatus.Text = "Unavailable";

            VolumeSyncStatus.Text =
                "Could not control the Windows playback endpoint.";

            if (!_audioApiWarningLogged)
            {
                Log(
                    $"Windows audio endpoint error: {ex.Message}");

                _audioApiWarningLogged = true;
            }
        }
    }

    // PHYSICAL VOLUME BUTTONS -> WINDOWS

    private void AdjustVolumeFromButton(int adjustment, int rawVolume)
    {
        if (adjustment is not (-1 or 1))
            return;

        int oldStep;

        if (_currentHeadsetVolumeStep.HasValue)
        {
            oldStep = _currentHeadsetVolumeStep.Value;
        }
        else
        {
            int coarseStep =
                ConvertRawVolumeToTenSteps(rawVolume);

            if (coarseStep < 0)
            {
                Log(
                    "Volume button ignored: no usable volume baseline is available.");

                return;
            }

            int estimatedNewStep = adjustment > 0
                ? Math.Clamp(coarseStep - 1, 0, 10)
                : Math.Clamp(coarseStep + 1, 0, 10);

            oldStep = Math.Clamp(
                estimatedNewStep - adjustment, 0, 10);

            Log(
                $"No previous live volume baseline. " +
                $"Using coarse report value {rawVolume} to estimate the starting step.");
        }

        int newStep = Math.Clamp(oldStep + adjustment, 0, 10);

        if (newStep == oldStep)
        {
            Log(
                adjustment > 0
                    ? "Volume Up ignored: headset volume is already at 10/10."
                    : "Volume Down ignored: headset volume is already at 0/10.");

            return;
        }

        _currentHeadsetVolumeStep = newStep;

        VolumeStatus.Text = $"{newStep} / 10";
        VolumeProgress.Value = newStep;

        ApplyHeadsetVolumeToWindows(newStep);

        _previousVolume = newStep;

        if (_settings.VolumeOverlayEnabled)
        {
            string heading =
                adjustment > 0
                    ? "Headset volume up"
                    : "Headset volume down";

            string detail = $"Volume {newStep}/10";

            if (_lastKnownBatteryPercent.HasValue)
                detail += $" · {_lastKnownBatteryPercent.Value}%";

            Overlay.ShowNotification(
                heading,
                detail,
                _settings.OverlayDurationSeconds,
                WpfBrushes.DodgerBlue);

            Log($"Overlay notification: {heading}.");
        }

        UpdateControlCenter();

        Log(
            $"Physical volume {(adjustment > 0 ? "UP" : "DOWN")}: " +
            $"{oldStep}/10 → {newStep}/10.");
    }

    // WINDOWS VOLUME DISPLAY

    private void RefreshWindowsVolumeDisplay()
    {
        if (_previousHeadsetLinkState != HeadsetLinkState.Connected)
            return;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            using var device =
                enumerator.GetDefaultAudioEndpoint(
                    DataFlow.Render, Role.Multimedia);

            float scalar =
                device.AudioEndpointVolume.MasterVolumeLevelScalar;

            WindowsVolumeStatus.Text =
                $"{Math.Round(scalar * 100)}% · {device.FriendlyName}";

            if (_lastAudioDeviceId is not null &&
                !string.Equals(
                    _lastAudioDeviceId,
                    device.ID,
                    StringComparison.OrdinalIgnoreCase))
            {
                _lastAppliedHeadsetVolume = null;

                VolumeSyncStatus.Text =
                    "Default playback device changed; waiting for the next headset volume report.";

                Log("Windows default playback device changed.");
            }

            _lastAudioDeviceId = device.ID;
            _audioApiWarningLogged = false;

            RefreshAudioRoutingWarning();
        }
        catch (Exception ex)
        {
            WindowsVolumeStatus.Text =
                "No default playback endpoint";

            if (!_audioApiWarningLogged)
            {
                Log(
                    $"Windows audio endpoint unavailable: {ex.Message}");

                _audioApiWarningLogged = true;
            }

            if (_audioRoutingActive ||
                ConnectionStatus?.Text == "Connected")
            {
                SetPlaybackWarning(true, PlaybackReminder);
            }
        }
    }

    // PERSISTENT WARNINGS

    private void UpdatePersistentWarnings()
    {
        bool connected =
            _previousHeadsetLinkState == HeadsetLinkState.Connected;

        bool showMuteWarning =
            connected &&
            _settings.VolumeOverlayEnabled &&
            _currentMicMuted == true;

        bool showPlaybackWarning =
            connected && _playbackWarningActive;

        if (!showMuteWarning && !showPlaybackWarning)
        {
            _overlay?.ClosePersistentMuteNotification();
            return;
        }

        string heading;
        string detail;

        if (showMuteWarning)
        {
            heading = "Microphone muted";

            detail = _lastKnownBatteryPercent.HasValue
                ? $"Battery {_lastKnownBatteryPercent.Value}%"
                : "Battery unknown";

            if (showPlaybackWarning &&
                !string.IsNullOrWhiteSpace(_playbackWarningDetail))
            {
                detail += $" · {_playbackWarningDetail}";
            }
        }
        else
        {
            heading = "Headset still connected";
            detail = _playbackWarningDetail;
        }

        Overlay.ShowPersistentMuteNotification(
            heading,
            detail,
            showMuteWarning
                ? WpfBrushes.Red
                : WpfBrushes.Goldenrod);
    }

    private void UpdatePersistentMuteNotification(
        bool muted, byte[] report)
    {
        if (_previousHeadsetLinkState != HeadsetLinkState.Connected)
            _currentMicMuted = null;
        else
            _currentMicMuted = muted;

        UpdatePersistentWarnings();
    }

    // LIVE REPORT PROCESSING

    private void ProcessLiveReport(byte[] report)
    {
        if (!SonyHidService.IsStatusReport(report))
        {
            Log(
                $"Ignoring invalid HID report: {BitConverter.ToString(report)}",
                force: true);

            return;
        }

        Log(
            $"HID REPORT RECEIVED: {BitConverter.ToString(report)}",
            force: true);

        bool firstLiveReport = !_hasReceivedLiveReport;
        _hasReceivedLiveReport = true;
        _liveDataActive = true;
        _standbyDashboardShown = false;

        StatusIndicator.Fill = WpfBrushes.LimeGreen;

        LastReportStatus.Text =
            $"Live report: {DateTime.Now:HH:mm:ss}";

        LastReportStatus.Foreground = WpfBrushes.LightGreen;

        HeadsetLinkState decodedState =
            DecodeHeadsetLinkState(report);

        // A confirmed disconnect always takes priority.
        if (decodedState == HeadsetLinkState.Disconnected)
        {
            UpdateHeadsetLinkState(
                report,
                showOverlay: true,
                isFirstLiveReport: firstLiveReport);

            return;
        }

        // Process recognised link-state reports.
        if (decodedState == HeadsetLinkState.Connected ||
            decodedState == HeadsetLinkState.PoweredOnWaitingForLink ||
            decodedState == HeadsetLinkState.OutOfRange)
        {
            UpdateHeadsetLinkState(
                report,
                showOverlay: true,
                isFirstLiveReport: firstLiveReport);

            // The 65-5B report is a link-state signal, not a fresh headset
            // telemetry sample. Do not decode its bytes as battery/volume/
            // microphone/surround values; keep the last valid readings.
            if (decodedState == HeadsetLinkState.OutOfRange)
            {
                UpdateTrayIcon();
                return;
            }
        }
        else if (_previousHeadsetLinkState is null or
                 HeadsetLinkState.Disconnected)
        {
            // A valid B0 report is useful headset data even when its
            // state bytes do not identify a confirmed wireless link.
            // Do not label it OFF or discard its battery/volume/mute data.
            _previousHeadsetLinkState = HeadsetLinkState.Unknown;
            ConnectionStatus.Text = "Headset detected";
            StatusIndicator.Fill = WpfBrushes.LimeGreen;

            if (firstLiveReport)
            {
                Log(
                    "Initial live B0 report received. Displaying available headset readings.",
                    force: true);
            }
        }

        // Physical volume-button reports are handled separately.
        if (_previousHeadsetLinkState == HeadsetLinkState.Connected &&
            TryHandleHeadsetButtonReport(
                report,
                out string buttonAction))
        {
            Log(
                $"HID BUTTON REPORT: {BitConverter.ToString(report)} · " +
                buttonAction,
                force: true);

            return;
        }

        // A 0x64 status report can confirm the connection even if
        // the original 6D-5A report was missed.
        if (report[2] == 0x64 &&
            _previousHeadsetLinkState != HeadsetLinkState.Connected)
        {
            _previousHeadsetLinkState =
                HeadsetLinkState.Connected;

            _activeLogging = true;
            _standbyDashboardShown = false;

            ConnectionStatus.Text = "Connected";
            StatusIndicator.Fill = WpfBrushes.LimeGreen;

            ActivateHeadsetAudioRouting();

            if (!_audioRefreshTimer.IsEnabled)
            {
                RefreshWindowsVolumeDisplay();
                _audioRefreshTimer.Start();
            }

            if (_settings.ConnectionOverlayEnabled)
            {
                Overlay.ShowNotification(
                    "Headset connected",
                    BuildConnectedStats(),
                    6,
                    WpfBrushes.LimeGreen);
            }

            Log(
                "Valid headset data received; connection confirmed " +
                "through live status data.",
                force: true);
        }

        // Do not discard valid readings merely because the wireless
        // connection has not yet been positively identified.
        if (!_liveDataActive ||
            _previousHeadsetLinkState == HeadsetLinkState.Disconnected)
        {
            return;
        }

        _activeLogging = true;

        RenderReport(
            report,
            isLive: true);

        PersistStatusIfChanged(
            report,
            force: firstLiveReport);

        UpdateTrayIcon();
    }

    // RECOGNISED HEADSET BUTTONS

    private bool TryHandleHeadsetButtonReport(
        byte[] report,
        out string buttonAction)
    {
        buttonAction = string.Empty;

        if (report is not { Length: 8 } ||
            report[0] != 0xB0 ||
            report[2] != 0x46 ||
            report[4] != 0x6D ||
            report[6] != 0x11 ||
            report[7] != 0x00)
        {
            return false;
        }

        switch (report[5])
        {
            case 0x11:

                AdjustVolumeFromButton(+1, report[1]);

                buttonAction =
                    "Volume Up: one ten-step increment processed";

                return true;

            case 0x12:

                AdjustVolumeFromButton(-1, report[1]);

                buttonAction =
                    "Volume Down: one ten-step decrement processed";

                return true;

            default:
                return false;
        }
    }

    // VOLUME CONVERSION

    private static int ConvertRawVolumeToTenSteps(int rawVolume)
    {
        if (rawVolume < 0 || rawVolume > 5)
            return -1;

        return rawVolume * 2;
    }

    // REPORT RENDERING

    private void RenderReport(
        byte[] report,
        bool isLive,
        bool updateVolume = true,
        bool updateBattery = true)
    {
        if (!SonyHidService.IsStatusReport(report))
            return;

        if (!_liveDataActive ||
            _previousHeadsetLinkState == HeadsetLinkState.Disconnected)
        {
            return;
        }

        if (DecodeHeadsetLinkState(report) ==
            HeadsetLinkState.Disconnected)
        {
            SetHeadsetPoweredOffDashboard();
            return;
        }

        int rawVolume = report[1];
        int volume = ConvertRawVolumeToTenSteps(rawVolume);

        int battery = report[3];
        byte flags = report[4];

        int? batteryPercent = null;

        // BATTERY

        if (updateBattery)
        {
            Log(
                $"Battery diagnostic: raw byte=0x{battery:X2}, " +
                $"last known percentage={_lastKnownBatteryPercent?.ToString() ?? "NULL"}.");

            if (battery == 0x80)
            {
                if (_lastKnownBatteryPercent.HasValue)
                {
                    int lastPercent = _lastKnownBatteryPercent.Value;

                    SetBatteryDisplay(
                        $"Charging · {lastPercent}%",
                        lastPercent,
                        $"Charging detected. {lastPercent}%");

                    Log(
                        $"Charging display set to: Charging · {lastPercent}%.");
                }
                else
                {
                    SetBatteryDisplay(
                        "Charging",
                        null,
                        "Charging detected. No battery percentage has been reported yet.");

                    Log(
                        "Charging display set to Charging only: no previous percentage is available.");
                }
            }
            else if (battery <= 100)
            {
                batteryPercent = battery;
                _lastKnownBatteryPercent = battery;

                SetBatteryDisplay(
                    $"{battery}%",
                    battery,
                    "Provisional interpretation of report byte 3.");

                Log(
                    $"Numeric battery percentage received and stored: {battery}%.");
            }
            else
            {
                SetBatteryDisplay("Unknown", null);

                Log(
                    $"Unrecognised battery byte: 0x{battery:X2}.");
            }
        }

        // HEADSET VOLUME

        if (updateVolume)
        {
            VolumeStatus.Text =
                volume >= 0 ? $"{volume} / 10" : "Unknown";

            VolumeProgress.Value =
                volume >= 0 ? Math.Clamp(volume, 0, 10) : 0;

            if (volume >= 0)
            {
                _currentHeadsetVolumeStep = volume;

                // Do not route audio until wireless connection
                // has been positively confirmed.
                if (isLive &&
                    _previousHeadsetLinkState == HeadsetLinkState.Connected)
                {
                    ApplyHeadsetVolumeToWindows(volume);
                }
            }
        }

        // MICROPHONE MUTE

        bool muted = (flags & 0x02) != 0;

        MicStatus.Text = muted ? "Muted" : "Unmuted";
        MicStatus.Foreground =
            muted ? WpfBrushes.Red : WpfBrushes.LimeGreen;
        MicIndicator.Fill =
            muted ? WpfBrushes.Red : WpfBrushes.LimeGreen;

        // VIRTUAL SURROUND

        bool vssEnabled = (flags & 0x01) != 0;

        VssStatus.Text = vssEnabled ? "On" : "Off";
        VssStatus.Foreground =
            vssEnabled ? WpfBrushes.LimeGreen : WpfBrushes.Red;
        VssIndicator.Fill =
            vssEnabled ? WpfBrushes.LimeGreen : WpfBrushes.Red;

        if (isLive)
        {
            _currentMicMuted = muted;

            UpdatePersistentMuteNotification(muted, report);

            if (updateBattery)
            {
                ProcessChargeNotifications(battery, batteryPercent);

                if (batteryPercent.HasValue)
                    ProcessBatteryThresholds(batteryPercent.Value);
            }

            ProcessOverlayState(
                updateVolume ? volume : -1,
                muted,
                batteryPercent);
        }

        UpdateControlCenter();
    }

    // VOLUME AND MUTE NOTIFICATIONS

    private void ProcessOverlayState(
        int volume, bool muted, int? battery)
    {
        bool volumeChanged =
            volume >= 0 &&
            _previousVolume.HasValue &&
            volume != _previousVolume.Value;

        bool muteChanged =
            _previousMuted.HasValue &&
            muted != _previousMuted.Value;

        if (_settings.VolumeOverlayEnabled &&
            (volumeChanged || muteChanged))
        {
            string heading;
            string detail;
            WpfBrush indicator;

            if (muteChanged)
            {
                heading = muted
                    ? "Microphone muted"
                    : "Microphone unmuted";

                detail = muted
                    ? (_lastKnownBatteryPercent.HasValue
                        ? $"Battery {_lastKnownBatteryPercent.Value}%"
                        : "Battery unknown")
                    : string.Empty;

                indicator = muted
                    ? WpfBrushes.Red
                    : WpfBrushes.LimeGreen;
            }
            else
            {
                heading = "Headset volume";
                detail = $"Volume {volume}/10";

                int? displayedBattery =
                    battery ?? _lastKnownBatteryPercent;

                if (displayedBattery.HasValue)
                    detail += $" · {displayedBattery.Value}%";

                indicator = WpfBrushes.DodgerBlue;
            }

            Overlay.ShowNotification(
                heading,
                detail,
                _settings.OverlayDurationSeconds,
                indicator);

            Log($"Overlay notification: {heading}.");
        }

        if (volume >= 0)
            _previousVolume = volume;

        _previousMuted = muted;
    }

    // BATTERY THRESHOLDS

    private void ProcessBatteryThresholds(int current)
    {
        int[] thresholds = { 50, 20, 10 };
        var crossed = new List<int>();

        foreach (int threshold in thresholds)
        {
            if (current > threshold)
            {
                _batteryThresholdsNotified.Remove(threshold);
            }
            else if (_previousBattery.HasValue &&
                     _previousBattery.Value > threshold &&
                     current <= threshold &&
                     !_batteryThresholdsNotified.Contains(threshold))
            {
                _batteryThresholdsNotified.Add(threshold);

                bool enabled = threshold switch
                {
                    50 => _settings.Battery50Enabled,
                    20 => _settings.Battery20Enabled,
                    10 => _settings.Battery10Enabled,
                    _ => false
                };

                if (enabled)
                    crossed.Add(threshold);
            }
        }

        if (crossed.Count > 0 &&
            _settings.BatteryOverlayEnabled)
        {
            string thresholdText =
                string.Join(", ", crossed.Select(x => $"{x}%"));

            Overlay.ShowNotification(
                current <= 10
                    ? "Headset battery critically low"
                    : "Headset battery",
                $"{current}% remaining · crossed {thresholdText}",
                _settings.OverlayDurationSeconds,
                current <= 10
                    ? WpfBrushes.Red
                    : WpfBrushes.Goldenrod);

            Log($"Battery threshold notification: {current}%.");
        }

        _previousBattery = current;
    }

    // CHARGING ALERTS

    private void ProcessChargeNotifications(
        int rawBatteryByte, int? batteryPercent)
    {
        bool charging = rawBatteryByte == 0x80;

        if (_previousCharging.HasValue &&
            charging != _previousCharging.Value)
        {
            if (charging &&
                _settings.BatteryOverlayEnabled &&
                _settings.ChargingAlertEnabled)
            {
                Overlay.ShowNotification(
                    "Headset is charging",
                    _lastKnownBatteryPercent.HasValue
                        ? $"Charging · {_lastKnownBatteryPercent.Value}%"
                        : "Charging · battery percentage unavailable",
                    _settings.OverlayDurationSeconds,
                    WpfBrushes.LimeGreen);
            }
            else if (!charging &&
                     _settings.BatteryOverlayEnabled &&
                     _settings.ChargingDisconnectedAlertEnabled)
            {
                Overlay.ShowNotification(
                    "Charging disconnected",
                    _lastKnownBatteryPercent.HasValue
                        ? $"Battery {_lastKnownBatteryPercent.Value}%"
                        : "Battery percentage unavailable",
                    _settings.OverlayDurationSeconds,
                    WpfBrushes.Red);
            }
        }

        _previousCharging = charging;

        if (batteryPercent.HasValue)
        {
            if (_previousBatteryForFullCharge.HasValue &&
                _previousBatteryForFullCharge.Value < 100 &&
                batteryPercent.Value >= 100 &&
                _settings.BatteryOverlayEnabled &&
                _settings.FullChargeAlertEnabled)
            {
                Overlay.ShowNotification(
                    "Headset fully charged?",
                    "Reported battery reached 100% · provisional",
                    _settings.OverlayDurationSeconds,
                    WpfBrushes.LimeGreen);
            }

            _previousBatteryForFullCharge = batteryPercent.Value;
        }
        else if (charging)
        {
            _previousBatteryForFullCharge = null;
        }
    }

    // PERSIST STATUS

    private void PersistStatusIfChanged(
        byte[] report, bool force = false)
    {
        if (!force &&
            _lastPersistedReport is not null &&
            _lastPersistedReport.SequenceEqual(report))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(_cachePath)!);

            var cached = new CachedHeadsetStatus
            {
                FormatVersion = 1,
                ReceivedAt = DateTimeOffset.Now,
                RawReport = report.ToArray(),
                LastKnownBatteryPercent = _lastKnownBatteryPercent
            };

            string temp = _cachePath + ".tmp";

            File.WriteAllText(
                temp,
                JsonSerializer.Serialize(
                    cached,
                    new JsonSerializerOptions
                    {
                        WriteIndented = true
                    }));

            File.Move(temp, _cachePath, true);

            _lastPersistedReport = report.ToArray();

            Log(
                $"Battery cache saved. Last known percentage: " +
                $"{_lastKnownBatteryPercent?.ToString() ?? "NULL"}.");
        }
        catch (Exception ex)
        {
            Log(
                $"Could not save last-known headset status: {ex.Message}");
        }
    }

    // LOGGING

    private void Log(string message, bool force = false)
    {
        if (!_activeLogging && !force)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(
                new Action(() => Log(message, force)));

            return;
        }

        if (!_activeLogging && !force)
            return;

        DiagnosticLog.AppendText(
            $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");

        const int maxLogCharacters = 60000;
        const int retainedLogCharacters = 45000;

        if (DiagnosticLog.Text.Length > maxLogCharacters)
        {
            string currentLog = DiagnosticLog.Text;

            DiagnosticLog.Text =
                currentLog[^retainedLogCharacters..];
        }

        if (DiagnosticLog.Visibility == Visibility.Visible)
            DiagnosticLog.ScrollToEnd();
    }
}
