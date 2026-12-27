namespace GoldControl.App;

public sealed class PlaybackDeviceOption
{
    public string DeviceId { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public override string ToString() => FriendlyName;
}
