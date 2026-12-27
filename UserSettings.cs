using System;
using System.IO;
using System.Text.Json;

namespace GoldControl.App;

public sealed class UserSettings
{
    public bool VolumeOverlayEnabled { get; set; } = true;
    public bool ConnectionOverlayEnabled { get; set; } = true;
    public bool BatteryOverlayEnabled { get; set; } = true;
    public bool Battery50Enabled { get; set; } = true;
    public bool Battery20Enabled { get; set; } = true;
    public bool Battery10Enabled { get; set; } = true;
    public bool ChargingAlertEnabled { get; set; } = true;
    public bool ChargingDisconnectedAlertEnabled { get; set; } = true;
    public bool FullChargeAlertEnabled { get; set; } = false;
    public bool LogExpanded { get; set; } = false;
    public bool KeepInSystemTray { get; set; } = false;
    public string? FallbackPlaybackDeviceId { get; set; }
    public string? CustomBackgroundColorHex { get; set; }
    public string? CustomButtonColorHex { get; set; }
    public string? CustomTileHeadingColorHex { get; set; }
    public int OverlayDurationSeconds { get; set; } = 3;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GoldControl", "settings.json");

    public static UserSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath)) ?? new UserSettings();
        }
        catch { /* Corrupt settings safely fall back to defaults. */ }
        return new UserSettings();
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, FilePath, true);
        }
        catch { /* Settings failure must never interrupt HID monitoring. */ }
    }
}
