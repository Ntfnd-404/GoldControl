using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HidSharp;

namespace GoldControl.App.Services;

/// <summary>
/// Read-only monitor for the Sony Gold wireless receiver.
///
/// The HID input stream remains open in quiet standby so that headset
/// power-on and connection reports can still be detected. No output
/// reports or undocumented commands are sent.
/// </summary>
public sealed class SonyHidService
{
    private const int VendorId = 0x12BA;
    private const int ProductId = 0x0035;
    private const int StatusReportLength = 8;
    private const byte StatusReportId = 0xB0;

    public List<HidDevice> FindReceivers() =>
        DeviceList.Local.GetHidDevices(VendorId, ProductId).ToList();

    public HidDevice? FindStatusInterface() =>
        FindStatusInterface(FindReceivers());

    public HidDevice? FindStatusInterface(
        IEnumerable<HidDevice> devices) =>
        devices.FirstOrDefault(device =>
            device.GetMaxInputReportLength() == StatusReportLength &&
            device.DevicePath.Contains(
                "&col04#",
                StringComparison.OrdinalIgnoreCase));

    public string GetDeviceInfo(HidDevice device) =>
        "Sony Wireless Receiver\n" +
        $"VID: {device.VendorID:X4} | PID: {device.ProductID:X4}\n" +
        "Interface: COL04\n" +
        $"Input: {device.GetMaxInputReportLength()} bytes";

    /// <summary>
    /// Descriptor-only diagnostics. No other HID interface is opened.
    /// </summary>
    public IReadOnlyList<string> GetInterfaceDiagnostics()
    {
        var lines = new List<string>();

        foreach (var device in FindReceivers())
        {
            string path = device.DevicePath;

            int collectionIndex =
                path.IndexOf(
                    "&col",
                    StringComparison.OrdinalIgnoreCase);

            string interfaceName = collectionIndex >= 0
                ? path.Substring(
                    collectionIndex,
                    Math.Min(8, path.Length - collectionIndex))
                : "collection unknown";

            lines.Add(
                $"Sony HID {interfaceName}: IN " +
                $"{device.GetMaxInputReportLength()} bytes / OUT " +
                $"{device.GetMaxOutputReportLength()} bytes; " +
                "descriptor only, not opened.");
        }

        return lines;
    }

    public static bool IsStatusReport(byte[]? report) =>
        report is { Length: StatusReportLength } &&
        report[0] == StatusReportId;

    /// <summary>
    /// Finds the receiver, opens COL04 read-only and waits for input.
    ///
    /// The reader remains available in standby. MainWindow decides
    /// whether a report should activate normal monitoring and logging.
    /// </summary>
    public async Task MonitorAsync(
        Action<HidDevice> onReceiverFound,
        Action<string> onDiagnostic,
        Action<bool, string> onConnectionChanged,
        Action<byte[]> onReport,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onReceiverFound);
        ArgumentNullException.ThrowIfNull(onDiagnostic);
        ArgumentNullException.ThrowIfNull(onConnectionChanged);
        ArgumentNullException.ThrowIfNull(onReport);

        bool receiverWasAvailable = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var devices = FindReceivers();
                var device = FindStatusInterface(devices);

                if (device is null)
                {
                    if (receiverWasAvailable)
                    {
                        receiverWasAvailable = false;

                        onConnectionChanged(
                            false,
                            "Sony receiver unavailable");
                    }

                    await Task.Delay(
                        TimeSpan.FromSeconds(2),
                        cancellationToken);

                    continue;
                }

                receiverWasAvailable = true;

                onReceiverFound(device);

                onConnectionChanged(
                    true,
                    "Receiver detected · waiting for headset");

                await ReadReportsAsync(
                    device,
                    onReport,
                    cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (receiverWasAvailable)
                {
                    receiverWasAvailable = false;

                    onConnectionChanged(
                        false,
                        "Receiver unavailable · reconnecting");
                }

                onDiagnostic(
                    $"HID reader stopped: {ex.Message}");
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    cancellationToken);
            }
        }
    }

    private static async Task ReadReportsAsync(
        HidDevice device,
        Action<byte[]> onReport,
        CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            if (!device.TryOpen(out HidStream? stream) ||
                stream is null)
            {
                throw new IOException(
                    "Could not open Sony COL04 HID interface.");
            }

            using (stream)
            {
                stream.ReadTimeout = 1000;

                var buffer =
                    new byte[device.GetMaxInputReportLength()];

                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        int count = stream.Read(
                            buffer,
                            0,
                            buffer.Length);

                        if (count <= 0)
                        {
                            throw new IOException(
                                "HID stream closed by the receiver.");
                        }

                        // COL04 is the status interface. Ignore non-status frames
                        // before allocating a copy or posting work to the UI thread.
                        if (count == StatusReportLength && buffer[0] == StatusReportId)
                            onReport(buffer[..count]);
                    }
                    catch (TimeoutException)
                    {
                        // Normal standby behaviour.
                        // No heartbeat or diagnostic message is emitted.
                    }
                }
            }
        }, cancellationToken);
    }
}