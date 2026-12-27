
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace GoldControl.App.Services;

public sealed class AudioDeviceSwitcher
{
    public const string HeadsetFriendlyName = "Wireless Stereo Headset";

    private static readonly AudioRole[] Roles =
    {
        AudioRole.Console,
        AudioRole.Multimedia,
        AudioRole.Communications
    };

    private readonly Dictionary<AudioRole, string> _previousDeviceIds = new();

    private string? _headsetDeviceId;
    private bool _routingActive;

    public bool IsRoutingActive => _routingActive;

    public string? HeadsetDeviceId => _headsetDeviceId;

    /// <summary>
    /// Captures the current default endpoint independently for each role,
    /// then switches all captured roles to Wireless Stereo Headset.
    /// </summary>
    public bool TryActivate(out string message)
    {
        if (_routingActive)
        {
            message = "Headset audio routing is already active.";
            return true;
        }

        try
        {
            string? headsetId =
                FindActiveRenderDeviceId(HeadsetFriendlyName);

            if (string.IsNullOrWhiteSpace(headsetId))
            {
                message =
                    $"Playback device \"{HeadsetFriendlyName}\" was not found or is not active.";

                return false;
            }

            _headsetDeviceId = headsetId;
            _previousDeviceIds.Clear();

            using var enumerator = new MMDeviceEnumerator();

            // Capture all original defaults before changing any role.
            foreach (AudioRole role in Roles)
            {
                try
                {
                    using MMDevice current =
                        enumerator.GetDefaultAudioEndpoint(
                            DataFlow.Render,
                            ToNAudioRole(role));

                    _previousDeviceIds[role] = current.ID;
                }
                catch (Exception ex)
                {
                    // A role without a readable default is not captured.
                    Debug.WriteLine(
                        $"Could not capture {role} default: {ex.Message}");
                }
            }

            if (_previousDeviceIds.Count == 0)
            {
                _headsetDeviceId = null;

                message =
                    "Could not read any existing Windows playback defaults. No routing changes were made.";

                return false;
            }

            var changedRoles = new List<AudioRole>();

            try
            {
                foreach (AudioRole role in Roles)
                {
                    if (!_previousDeviceIds.ContainsKey(role))
                        continue;

                    SetDefaultEndpoint(headsetId, role);
                    changedRoles.Add(role);
                }

                _routingActive = true;

                message =
                    $"Windows playback defaults set to \"{HeadsetFriendlyName}\".";

                return true;
            }
            catch
            {
                // Roll back roles changed before the failure.
                foreach (AudioRole role in changedRoles)
                    TryRestoreRole(role, onlyIfStillHeadset: true);

                _previousDeviceIds.Clear();
                _headsetDeviceId = null;

                throw;
            }
        }
        catch (Exception ex)
        {
            _routingActive = false;

            message =
                $"Could not switch Windows playback defaults: {ex.Message}";

            return false;
        }
    }

    /// <summary>
    /// Returns true if the requested role currently uses the selected
    /// headset endpoint.
    /// </summary>
    public bool IsHeadsetDefault(AudioRole role)
    {
        if (string.IsNullOrWhiteSpace(_headsetDeviceId))
            return false;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            using MMDevice current =
                enumerator.GetDefaultAudioEndpoint(
                    DataFlow.Render,
                    ToNAudioRole(role));

            return string.Equals(
                current.ID,
                _headsetDeviceId,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Restores captured defaults only when the corresponding role
    /// still points to the headset selected by this class.
    ///
    /// This avoids overwriting a device manually selected by the user
    /// while the headset was connected.
    /// </summary>
    public string Restore()
    {
        if (!_routingActive && _previousDeviceIds.Count == 0)
            return "No saved Windows playback defaults to restore.";

        var restored = new List<string>();
        var skipped = new List<string>();
        var errors = new List<string>();

        foreach (AudioRole role in Roles)
        {
            if (!_previousDeviceIds.TryGetValue(
                    role, out string? previousId))
            {
                continue;
            }

            try
            {
                if (!IsHeadsetDefault(role))
                {
                    skipped.Add(role.ToString());
                    continue;
                }

                // Verify that the original endpoint still exists.
                using var enumerator = new MMDeviceEnumerator();
                using MMDevice previous =
                    enumerator.GetDevice(previousId);

                SetDefaultEndpoint(previousId, role);
                restored.Add(role.ToString());
            }
            catch (Exception ex)
            {
                errors.Add($"{role}: {ex.Message}");
            }
        }

        _previousDeviceIds.Clear();
        _headsetDeviceId = null;
        _routingActive = false;

        var messages = new List<string>();

        if (restored.Count > 0)
        {
            messages.Add(
                "Restored: " + string.Join(", ", restored) + ".");
        }

        if (skipped.Count > 0)
        {
            messages.Add(
                "Left user-changed defaults untouched: " +
                string.Join(", ", skipped) + ".");
        }

        if (errors.Count > 0)
        {
            messages.Add(
                "Restore errors: " + string.Join(" | ", errors));
        }

        return messages.Count == 0
            ? "No previous defaults were available to restore."
            : string.Join(" ", messages);
    }

    private static string? FindActiveRenderDeviceId(
        string friendlyName)
    {
        using var enumerator = new MMDeviceEnumerator();

        var devices = enumerator.EnumerateAudioEndPoints(
            DataFlow.Render,
            DeviceState.Active);

        foreach (MMDevice device in devices)
        {
            using (device)
            {
                if (string.Equals(
                    device.FriendlyName?.Trim(),
                    friendlyName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return device.ID;
                }
            }
        }

        return null;
    }

    private void TryRestoreRole(
        AudioRole role,
        bool onlyIfStillHeadset)
    {
        if (!_previousDeviceIds.TryGetValue(
                role, out string? previousId))
        {
            return;
        }

        try
        {
            if (onlyIfStillHeadset && !IsHeadsetDefault(role))
                return;

            using var enumerator = new MMDeviceEnumerator();
            using MMDevice previous =
                enumerator.GetDevice(previousId);

            SetDefaultEndpoint(previousId, role);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Rollback failed for {role}: {ex.Message}");
        }
    }

    private static void SetDefaultEndpoint(
        string deviceId,
        AudioRole role)
    {
        IPolicyConfig? policy = null;

        try
        {
            policy = (IPolicyConfig?)new PolicyConfigClient();

            if (policy is null)
            {
                throw new InvalidOperationException(
                    "Windows did not provide the audio policy configuration interface.");
            }

            int result =
                policy.SetDefaultEndpoint(deviceId, role);

            Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            if (policy is not null && Marshal.IsComObject(policy))
                Marshal.FinalReleaseComObject(policy);
        }
    }

    private static Role ToNAudioRole(AudioRole role)
    {
        return role switch
        {
            AudioRole.Console => Role.Console,
            AudioRole.Multimedia => Role.Multimedia,
            AudioRole.Communications => Role.Communications,
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient
    {
    }

    // The order of these methods is significant. SetDefaultEndpoint
    // must occupy the eleventh IPolicyConfig method slot.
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
            [In, MarshalAs(UnmanagedType.LPWStr)] string deviceId,
            [In, MarshalAs(UnmanagedType.U4)] AudioRole role);

        [PreserveSig] int SetEndpointVisibility();
    }
}

public enum AudioRole : uint
{
    Console = 0,
    Multimedia = 1,
    Communications = 2
}
