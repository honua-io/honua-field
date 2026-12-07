// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>Recognized USB-serial bridge / native CDC-ACM chipsets used by external GNSS receivers.</summary>
public enum UsbSerialChipset
{
    /// <summary>Unrecognized USB device (not a supported USB-serial GNSS interface).</summary>
    Unknown = 0,

    /// <summary>Standard USB Communications Device Class Abstract Control Model (e.g. Emlid Reach, u-blox ZED-F9P, STM32 VCP).</summary>
    CdcAcm = 1,

    /// <summary>FTDI USB-UART bridges (FT232R / FT2232 / FT4232 / FT232H / FT-X).</summary>
    Ftdi = 2,

    /// <summary>Silicon Labs CP210x USB-UART bridges (CP2102 / CP2104 / CP2105 / CP2108).</summary>
    Cp210x = 3,

    /// <summary>WCH CH34x / CH9102 USB-UART bridges.</summary>
    Ch34x = 4,
}

/// <summary>
/// Platform-neutral USB device descriptor fields inspected when discovering Android USB-serial
/// GNSS receivers. Separating this descriptor from Android's <c>UsbDevice</c> keeps VID/PID
/// and class matching fully unit-testable in Core.
/// </summary>
/// <param name="VendorId">USB 16-bit Vendor ID (VID).</param>
/// <param name="ProductId">USB 16-bit Product ID (PID).</param>
/// <param name="DeviceClass">USB device class code (e.g. 2 = Communications / CDC).</param>
/// <param name="InterfaceClass">USB interface class code (e.g. 2 = CDC Control, 10 = CDC Data, 255 = Vendor-specific).</param>
/// <param name="ProductName">Optional USB product string descriptor.</param>
/// <param name="ManufacturerName">Optional USB manufacturer string descriptor.</param>
/// <param name="SerialNumber">Optional USB serial string.</param>
public sealed record UsbSerialDeviceDescriptor(
    int VendorId,
    int ProductId,
    int DeviceClass,
    int InterfaceClass,
    string? ProductName = null,
    string? ManufacturerName = null,
    string? SerialNumber = null);

/// <summary>
/// Result of matching a <see cref="UsbSerialDeviceDescriptor"/> against supported GNSS USB-serial chipsets.
/// </summary>
/// <param name="Chipset">Matched USB-serial chipset family.</param>
/// <param name="ChipsetName">Human-readable chipset label.</param>
/// <param name="RecommendedBaudRate">Recommended serial baud rate.</param>
/// <param name="SuggestedProfile">Best-matching built-in receiver profile.</param>
public sealed record UsbSerialMatch(
    UsbSerialChipset Chipset,
    string ChipsetName,
    int RecommendedBaudRate,
    GnssReceiverProfile SuggestedProfile);

/// <summary>
/// Single USB control transfer command emitted to initialize a USB-serial GNSS bridge
/// (line coding, baud rate, and DTR/RTS modem control lines).
/// </summary>
/// <param name="RequestType">USB bmRequestType byte.</param>
/// <param name="Request">USB bRequest byte.</param>
/// <param name="Value">USB wValue 16-bit value.</param>
/// <param name="Index">USB wIndex 16-bit value (often interface number).</param>
/// <param name="Payload">Optional control transfer OUT payload bytes.</param>
public sealed record UsbSerialControlTransfer(
    int RequestType,
    int Request,
    int Value,
    int Index,
    byte[]? Payload = null);

/// <summary>
/// Registry of supported USB-serial GNSS bridge descriptors (USB CDC-ACM, FTDI, CP210x, CH34x)
/// and pure chipset-specific serial initialization control transfers.
/// </summary>
public static class UsbSerialDeviceCatalog
{
    /// <summary>USB class code for Communications Device Class (CDC).</summary>
    public const int UsbClassComm = 0x02;

    /// <summary>USB class code for CDC Data interfaces.</summary>
    public const int UsbClassCdcData = 0x0A;

    private const int VendorFtdi = 0x0403;
    private const int VendorSiliconLabs = 0x10C4;
    private const int VendorWch = 0x1A86;
    private const int VendorUblox = 0x1546;
    private const int VendorStMicro = 0x0483;

    private static readonly HashSet<int> FtdiProductIds = [0x6001, 0x6010, 0x6011, 0x6014, 0x6015];
    private static readonly HashSet<int> Cp210xProductIds = [0xEA60, 0xEA70, 0xEA71, 0xEA80];
    private static readonly HashSet<int> Ch34xProductIds = [0x5523, 0x55D4, 0x7523];
    private static readonly HashSet<int> UbloxCdcProductIds = [0x01A7, 0x01A8, 0x01A9];

    /// <summary>
    /// Attempts to classify a USB device descriptor as a supported USB-serial GNSS chipset.
    /// </summary>
    /// <param name="descriptor">USB device descriptor metadata.</param>
    /// <param name="match">Matched chipset and suggested profile, or <see langword="null"/> when unsupported.</param>
    /// <returns><see langword="true"/> when the device is a supported USB-serial interface.</returns>
    public static bool TryMatch(UsbSerialDeviceDescriptor descriptor, out UsbSerialMatch? match)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var chipset = IdentifyChipset(descriptor);
        if (chipset == UsbSerialChipset.Unknown)
        {
            match = null;
            return false;
        }

        var combinedName = string.Join(
            " ",
            new[] { descriptor.ManufacturerName, descriptor.ProductName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var profile = GnssReceiverProfiles.MatchDeviceName(combinedName);
        var baudRate = profile.Id == GnssReceiverProfiles.GenericNmea.Id && chipset == UsbSerialChipset.CdcAcm
            && descriptor.VendorId == VendorUblox
            ? 38400
            : profile.DefaultBaudRate;

        match = new UsbSerialMatch(
            chipset,
            DescribeChipset(chipset),
            baudRate,
            profile);
        return true;
    }

    /// <summary>Returns whether a USB device descriptor matches a supported USB-serial chipset.</summary>
    /// <param name="descriptor">USB device descriptor metadata.</param>
    /// <returns><see langword="true"/> when supported.</returns>
    public static bool IsSupported(UsbSerialDeviceDescriptor descriptor) => TryMatch(descriptor, out _);

    /// <summary>
    /// Builds the chipset-specific USB control transfers required to configure 8N1 serial framing,
    /// baud rate, and DTR/RTS flow lines before reading NMEA sentences.
    /// </summary>
    /// <param name="chipset">Matched USB-serial chipset.</param>
    /// <param name="baudRate">Target serial baud rate (300..921600).</param>
    /// <param name="interfaceIndex">USB control interface index (usually 0).</param>
    /// <returns>Ordered list of control transfers to apply.</returns>
    public static IReadOnlyList<UsbSerialControlTransfer> BuildInitTransfers(
        UsbSerialChipset chipset,
        int baudRate,
        int interfaceIndex = 0)
    {
        if (baudRate is < 300 or > 921600)
        {
            throw new ArgumentOutOfRangeException(nameof(baudRate), baudRate, "Baud rate must be between 300 and 921600.");
        }

        if (interfaceIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(interfaceIndex), interfaceIndex, "Interface index cannot be negative.");
        }

        return chipset switch
        {
            UsbSerialChipset.CdcAcm => BuildCdcAcmTransfers(baudRate, interfaceIndex),
            UsbSerialChipset.Ftdi => BuildFtdiTransfers(baudRate, interfaceIndex),
            UsbSerialChipset.Cp210x => BuildCp210xTransfers(baudRate, interfaceIndex),
            UsbSerialChipset.Ch34x => BuildCh34xTransfers(baudRate),
            _ => throw new ArgumentOutOfRangeException(nameof(chipset), chipset, "Unsupported USB-serial chipset."),
        };
    }

    private static UsbSerialChipset IdentifyChipset(UsbSerialDeviceDescriptor d)
    {
        if (d.VendorId == VendorFtdi && FtdiProductIds.Contains(d.ProductId))
        {
            return UsbSerialChipset.Ftdi;
        }

        if (d.VendorId == VendorSiliconLabs && Cp210xProductIds.Contains(d.ProductId))
        {
            return UsbSerialChipset.Cp210x;
        }

        if (d.VendorId == VendorWch && Ch34xProductIds.Contains(d.ProductId))
        {
            return UsbSerialChipset.Ch34x;
        }

        if ((d.VendorId == VendorUblox && UbloxCdcProductIds.Contains(d.ProductId))
            || (d.VendorId == VendorStMicro && d.ProductId == 0x5740)
            || d.DeviceClass == UsbClassComm
            || d.InterfaceClass == UsbClassComm
            || d.InterfaceClass == UsbClassCdcData)
        {
            return UsbSerialChipset.CdcAcm;
        }

        return UsbSerialChipset.Unknown;
    }

    private static string DescribeChipset(UsbSerialChipset chipset) => chipset switch
    {
        UsbSerialChipset.CdcAcm => "USB CDC-ACM",
        UsbSerialChipset.Ftdi => "FTDI USB-Serial",
        UsbSerialChipset.Cp210x => "CP210x USB-Serial",
        UsbSerialChipset.Ch34x => "CH34x USB-Serial",
        _ => "Unknown",
    };

    private static IReadOnlyList<UsbSerialControlTransfer> BuildCdcAcmTransfers(int baudRate, int interfaceIndex)
    {
        // USB CDC PSTN 1.2 SET_LINE_CODING (0x20): 4-byte LE baud + 1 stop (0) + no parity (0) + 8 data bits.
        var lineCoding = new byte[7];
        BinaryPrimitives.WriteInt32LittleEndian(lineCoding.AsSpan(0, 4), baudRate);
        lineCoding[4] = 0; // 1 stop bit
        lineCoding[5] = 0; // no parity
        lineCoding[6] = 8; // 8 data bits

        return
        [
            new UsbSerialControlTransfer(RequestType: 0x21, Request: 0x20, Value: 0, Index: interfaceIndex, Payload: lineCoding),
            // SET_CONTROL_LINE_STATE (0x22): DTR (0x01) | RTS (0x02)
            new UsbSerialControlTransfer(RequestType: 0x21, Request: 0x22, Value: 0x03, Index: interfaceIndex),
        ];
    }

    private static IReadOnlyList<UsbSerialControlTransfer> BuildFtdiTransfers(int baudRate, int interfaceIndex)
    {
        // FTDI 3 MHz base clock divisor encoding (FT232R/FT-X compatible).
        var divisor = Math.Max(1, (int)Math.Round(3_000_000.0 / baudRate));
        var value = divisor & 0x3FFF;
        var portIndex = interfaceIndex + 1;

        return
        [
            // Reset SIO
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x00, Value: 0x0000, Index: portIndex),
            // Set baud rate
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x03, Value: value, Index: portIndex),
            // Set 8N1 data characteristics
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x04, Value: 0x0008, Index: portIndex),
            // Assert DTR + RTS
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x01, Value: 0x0303, Index: portIndex),
        ];
    }

    private static IReadOnlyList<UsbSerialControlTransfer> BuildCp210xTransfers(int baudRate, int interfaceIndex)
    {
        var baudBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(baudBytes, baudRate);

        return
        [
            // IFC_ENABLE (0x00): enable UART
            new UsbSerialControlTransfer(RequestType: 0x41, Request: 0x00, Value: 0x0001, Index: interfaceIndex),
            // SET_BAUDRATE (0x1E)
            new UsbSerialControlTransfer(RequestType: 0x41, Request: 0x1E, Value: 0x0000, Index: interfaceIndex, Payload: baudBytes),
            // SET_LINE_CTL (0x03): 8N1 (0x0800)
            new UsbSerialControlTransfer(RequestType: 0x41, Request: 0x03, Value: 0x0800, Index: interfaceIndex),
            // SET_MHS (0x07): DTR + RTS active
            new UsbSerialControlTransfer(RequestType: 0x41, Request: 0x07, Value: 0x0303, Index: interfaceIndex),
        ];
    }

    private static IReadOnlyList<UsbSerialControlTransfer> BuildCh34xTransfers(int baudRate)
    {
        // CH340/CH341 prescaler factor from 48 MHz clock.
        var factor = 1532620800 / baudRate;
        var divisor = 3;
        while (factor > 0xFFF0 && divisor > 0)
        {
            factor >>= 3;
            divisor--;
        }

        factor = Math.Clamp(0x10000 - factor, 0, 0xFFFF);
        var reg1312 = ((factor & 0xFF00) | 0x0080 | divisor) & 0xFFFF;

        return
        [
            // Serial init (0xA1)
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0xA1, Value: 0x0000, Index: 0x0000),
            // Write baud registers 0x1312
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x9A, Value: 0x1312, Index: reg1312),
            // Configure 8N1 line control (0x2518 -> 0x00C3)
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0x9A, Value: 0x2518, Index: 0x00C3),
            // Assert DTR + RTS (active low on CH34x: ~(0x20 | 0x40))
            new UsbSerialControlTransfer(RequestType: 0x40, Request: 0xA4, Value: 0x009F, Index: 0x0000),
        ];
    }
}
