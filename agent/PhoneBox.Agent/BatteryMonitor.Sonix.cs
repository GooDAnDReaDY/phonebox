using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PhoneBox.Agent;

/// <summary>
/// Wireless keyboards on a SONiX 2.4 GHz dongle (Windows): the AULA F108 Pro and the AJAZZ AK820 MAX.
/// <para>
/// The dongle answers on a vendor HID collection (usage page 0xFF60, usage 0x0061) with 33-byte reports: a
/// request asks for the battery level, the answer carries it as a percentage. The protocol is read-only, and
/// the keyboard answers only while it is switched to 2.4 GHz mode.
/// </para>
/// </summary>
public sealed partial class BatteryMonitor
{
    internal const int SonixVendorId = 0x05AC;
    internal const int SonixProductId = 0x024F;
    internal const int SonixVendorIdAjazz = 0x0C45;
    internal const int SonixProductIdAjazz = 0xFEFE;
    internal const ushort SonixUsagePage = 0xFF60;
    internal const ushort SonixUsage = 0x0061;
    internal const int SonixReportLength = 33;
    internal const byte SonixCommand = 0x20;
    internal const byte SonixSubCommand = 0x01;
    // A dongle that has just been plugged in may need a moment before it answers.
    internal const int SonixReplyTimeoutMs = 500;
    // Overall budget for one scan of the SONiX dongles.
    internal const long SonixTotalBudgetMs = 3000;
    // How often a keyboard that did not answer is asked again, with a pause in between.
    internal const int SonixAttempts = 3;
    internal const int SonixRetryPauseMs = 250;

    /// <summary>Builds the request for the battery level. It is the only kind of frame ever sent.</summary>
    internal static byte[] BuildSonixRequest()
    {
        var frame = new byte[SonixReportLength];
        frame[1] = SonixCommand;
        frame[2] = SonixSubCommand;
        frame[SonixReportLength - 1] = SonixChecksum(frame, 1, SonixReportLength - 2);
        return frame;
    }

    /// <summary>The checksum of a frame: the sum of its bytes, from one to the other.</summary>
    internal static byte SonixChecksum(ReadOnlySpan<byte> frame, int from, int count)
    {
        uint sum = 0;
        for (var i = from; i < from + count; i++) sum += frame[i];
        return (byte)(sum & 0xFF);
    }

    /// <summary>
    /// The battery level in an answer, or null for anything else. The first byte is the report id, the last one the
    /// checksum, and the level is the fourth byte of the payload.
    /// </summary>
    internal static int? ParseSonixReply(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < SonixReportLength) return null;
        if (frame[1] != SonixCommand || frame[2] != SonixSubCommand) return null;
        if (frame[SonixReportLength - 1] != SonixChecksum(frame, 1, SonixReportLength - 2)) return null;
        var level = frame[4];
        return level > 100 ? null : level;
    }

    /// <summary>
    /// The battery level of a keyboard that is on, or null when it is off, out of range or in another mode: the
    /// dongle answers 0 then.
    /// </summary>
    internal static int? SonixBatteryLevel(ReadOnlySpan<byte> frame)
    {
        var level = ParseSonixReply(frame);
        return level is > 0 ? level : null;
    }

    /// <summary>
    /// The name of a keyboard, from the name of its dongle ("F108Pro Dongle" is "F108Pro"). The dongle is not a
    /// keyboard, and the name of the keyboard is not in the protocol.
    /// </summary>
    internal static string? SonixDeviceName(string? product)
    {
        if (string.IsNullOrWhiteSpace(product)) return null;
        var name = product.Trim();
        foreach (var suffix in new[] { " Dongle", " 2.4G", " Receiver" })
        {
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            name = name[..^suffix.Length].Trim();
            break;
        }
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// Tells two devices of the same model apart: the same Sonix device on two receivers has the same name, and
    /// the merge that follows would keep only one of them.
    /// </summary>
    internal static void DisambiguateSonixNames(List<DeviceBattery> readings)
    {
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < readings.Count; i++)
        {
            var name = readings[i].Name;
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!seen.TryGetValue(name, out var count))
            {
                seen[name] = 1;
                continue;
            }
            count++;
            seen[name] = count;
            readings[i] = readings[i] with { Name = $"{name} ({count})" };
        }
    }

    /// <summary>
    /// Whether a scan must stop, because the setting was turned off while it ran: reading the keyboards sends requests
    /// over USB, and a setting that is off asks for none.
    /// </summary>
    internal static bool SonixStopped(Func<bool>? stillEnabled) => stillEnabled?.Invoke() == false;

    /// <summary>
    /// The battery level of a keyboard, read with the given ask (one request and the answer it gets). A keyboard that
    /// is asleep answers nothing: it is asked a few times, with a pause in between. The setting can be turned off
    /// while the keyboard is read: then no request is made, not before the first try and not after a pause either.
    /// </summary>
    internal static int? ReadSonixLevel(Func<bool>? stillEnabled, long deadline, Func<int?> ask, Func<bool>? stop = null,
        int attempts = SonixAttempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            // the setting can be turned off while the keyboards are read: no more requests then
            if (SonixStopped(stillEnabled)) return null;
            // the keyboard cannot be asked any more (the dongle is gone, the read failed): no further try
            if (stop?.Invoke() == true) return null;
            if (attempt > 0)
            {
                if (Environment.TickCount64 >= deadline) return null;
                Thread.Sleep(SonixRetryPauseMs);
                // the setting can be turned off during the pause: the request is not sent then
                if (SonixStopped(stillEnabled)) return null;
            }
            if (ask() is { } level) return level;
        }
        return null;
    }

#if WINDOWS
    private static (List<DeviceBattery> Devices, string? Error) WindowsSonix(Func<bool>? stillEnabled = null)
    {
        var readings = new List<DeviceBattery>();
        var handledDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deadline = Environment.TickCount64 + SonixTotalBudgetMs;
        string? lastError = null;

        try
        {
            var guid = HidInterfaceGuid;
            var set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x02 | 0x10); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return ([], null);

            try
            {
                var dongles = new List<string>();
                var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; Environment.TickCount64 < deadline; i++)
                {
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref ifData))
                    {
                        if (Marshal.GetLastWin32Error() != 259) lastError ??= "the HID devices could not be listed";
                        break;
                    }
                    SetupDiGetDeviceInterfaceDetailW(set, ref ifData, IntPtr.Zero, 0, out var req, IntPtr.Zero);
                    if (req == 0) continue;

                    var mem = Marshal.AllocHGlobal((int)req);
                    try
                    {
                        Marshal.WriteInt32(mem, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetailW(set, ref ifData, mem, req, out _, ref devData)) continue;
                        var path = Marshal.PtrToStringUni(IntPtr.Add(mem, 4));
                        if (string.IsNullOrEmpty(path)) continue;

                        using var infoHandle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                        if (infoHandle.IsInvalid) continue;
                        var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (!HidD_GetAttributes(infoHandle, ref attrs)) continue;
                        var isDongle = attrs.VendorID == SonixVendorId && attrs.ProductID == SonixProductId
                            || attrs.VendorID == SonixVendorIdAjazz && attrs.ProductID == SonixProductIdAjazz;
                        if (!isDongle) continue;
                        if (!TryGetHidCaps(infoHandle, out var caps)) continue;
                        // Only the vendor collection of the dongle, with its 33-byte reports.
                        if (caps.UsagePage != SonixUsagePage || caps.Usage != SonixUsage) continue;
                        if (caps.OutputReportByteLength != SonixReportLength) continue;
                        if (caps.InputReportByteLength != SonixReportLength) continue;

                        // One dongle exposes the collection once: it is asked once.
                        var physicalId = GetPhysicalDeviceId(path, devData.DevInst);
                        if (!handledDevices.Add(physicalId)) continue;
                        dongles.Add(path);
                    }
                    catch (Exception ex) { lastError ??= ex.Message; }
                    finally { Marshal.FreeHGlobal(mem); }
                }

                // Every dongle is asked once first: a dongle that does not answer must not take the whole budget
                // before the next one is read. A reading keeps its dongle's place in the list, so that the retry pass
                // does not change which keyboard of the same model gets the " (2)" name.
                var readingsByDongle = new DeviceBattery?[dongles.Count];
                var pending = new List<int>();
                for (var i = 0; i < dongles.Count; i++)
                {
                    if (Environment.TickCount64 >= deadline) break;
                    // the setting can be turned off while the scan runs: no more requests then
                    if (SonixStopped(stillEnabled)) break;
                    if (ReadSonixDevice(dongles[i], deadline, stillEnabled, 1) is { } device) readingsByDongle[i] = device;
                    else pending.Add(i);
                }
                // The dongles that did not answer are asked again, with a pause in between.
                foreach (var i in pending)
                {
                    if (Environment.TickCount64 >= deadline) break;
                    if (SonixStopped(stillEnabled)) break;
                    if (ReadSonixDevice(dongles[i], deadline, stillEnabled, SonixAttempts - 1) is { } device) readingsByDongle[i] = device;
                }
                readings.AddRange(readingsByDongle.OfType<DeviceBattery>());
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception ex) { lastError ??= ex.Message; }

        // Two keyboards of the same model have the same name: they are told apart, so that the merge below keeps
        // both of them.
        DisambiguateSonixNames(readings);
        return (MergeRazerIntoBluetooth([], readings), lastError);
    }

    /// <summary>The battery of the keyboard on one dongle, or null when it does not answer.</summary>
    private static DeviceBattery? ReadSonixDevice(string path, long deadline, Func<bool>? stillEnabled, int attempts)
    {
        // the name of the keyboard is in the dongle, and the dongle is asked in the second pass as well
        using var infoHandle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (infoHandle.IsInvalid) return null;
        // GENERIC_READ | GENERIC_WRITE, shared so that the keyboard's own software keeps its handle, overlapped so
        // every call can time out.
        using var handle = CreateFileW(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
        if (handle.IsInvalid) return null;

        var request = BuildSonixRequest();
        var stop = false;
        // A keyboard that is asleep answers nothing: the first request can go unanswered while the 2.4 GHz link wakes
        // up, so it is asked a few times, with a pause in between.
        var level = ReadSonixLevel(stillEnabled, deadline, () =>
        {
            HidD_FlushQueue(handle);
            if (!WritePaOverlapped(handle, request, 200)) { stop = true; return null; }

            var replyDeadline = Environment.TickCount64 + SonixReplyTimeoutMs;
            while (Environment.TickCount64 < replyDeadline)
            {
                var (report, fatal) = ReadPaOverlapped(handle, SonixReportLength, 100);
                if (fatal) { stop = true; return null; }
                if (report is null) continue;
                // 0 means the keyboard is off, out of range or in another mode: nothing to show.
                if (SonixBatteryLevel(report) is not { } value) continue;
                return value;
            }
            return null;
        }, () => stop, attempts);
        if (level is null) return null;

        var sb = new StringBuilder(256);
        var product = HidD_GetProductString(infoHandle, sb, (uint)(sb.Capacity * 2)) ? sb.ToString() : "";
        var name = SonixDeviceName(product) ?? "Wireless keyboard";
        return new DeviceBattery(name, level.Value, "keyboard", null);
    }
#endif
}
