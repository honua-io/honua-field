// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Text;
using Honua.Field.Core.Field.Geometry.Nmea;

namespace Honua.Field.Core.Tests.Field.Geometry;

public sealed class UsbSerialGnssTransportTests
{
    // ---- USB descriptor catalog --------------------------------------------

    [Theory]
    [InlineData(0x0403, 0x6001, 0, 255, "FT232R USB UART", "FTDI", UsbSerialChipset.Ftdi, "generic-nmea", 9600)]
    [InlineData(0x0403, 0x6015, 0, 255, "Bad Elf Flex USB", "Bad Elf", UsbSerialChipset.Ftdi, "bad-elf", 115200)]
    [InlineData(0x10C4, 0xEA60, 0, 255, "CP2102 Bridge", "Silicon Labs", UsbSerialChipset.Cp210x, "generic-nmea", 9600)]
    [InlineData(0x1A86, 0x7523, 0, 255, "CH340 Serial", "WCH", UsbSerialChipset.Ch34x, "generic-nmea", 9600)]
    [InlineData(0x1546, 0x01A9, 2, 2, "u-blox ZED-F9P", "u-blox", UsbSerialChipset.CdcAcm, "generic-nmea", 38400)]
    [InlineData(0x0483, 0x5740, 2, 2, "Reach RS3", "Emlid", UsbSerialChipset.CdcAcm, "emlid-reach", 115200)]
    [InlineData(0x1234, 0x5678, 0, 10, "Leica Zeno FLX100", "Leica", UsbSerialChipset.CdcAcm, "leica", 115200)]
    public void Catalog_matches_supported_usb_serial_chipsets_and_profiles(
        int vid,
        int pid,
        int devClass,
        int ifaceClass,
        string product,
        string manufacturer,
        UsbSerialChipset expectedChipset,
        string expectedProfileId,
        int expectedBaud)
    {
        var descriptor = new UsbSerialDeviceDescriptor(vid, pid, devClass, ifaceClass, product, manufacturer);

        Assert.True(UsbSerialDeviceCatalog.IsSupported(descriptor));
        Assert.True(UsbSerialDeviceCatalog.TryMatch(descriptor, out var match));
        Assert.NotNull(match);
        Assert.Equal(expectedChipset, match.Chipset);
        Assert.Equal(expectedProfileId, match.SuggestedProfile.Id);
        Assert.Equal(expectedBaud, match.RecommendedBaudRate);
        Assert.False(string.IsNullOrWhiteSpace(match.ChipsetName));
    }

    [Theory]
    [InlineData(0x046D, 0xC52B, 0, 3, "Logitech Unifying Receiver")] // HID
    [InlineData(0x0781, 0x5583, 0, 8, "Ultra Fit USB Drive")]        // Mass storage
    [InlineData(0x05E3, 0x0610, 9, 9, "USB 3.0 Hub")]                // Hub
    public void Catalog_rejects_non_serial_usb_devices(
        int vid,
        int pid,
        int devClass,
        int ifaceClass,
        string product)
    {
        var descriptor = new UsbSerialDeviceDescriptor(vid, pid, devClass, ifaceClass, product);
        Assert.False(UsbSerialDeviceCatalog.IsSupported(descriptor));
        Assert.False(UsbSerialDeviceCatalog.TryMatch(descriptor, out var match));
        Assert.Null(match);
    }

    [Theory]
    [InlineData(UsbSerialChipset.CdcAcm, 115200, 2)]
    [InlineData(UsbSerialChipset.Ftdi, 38400, 4)]
    [InlineData(UsbSerialChipset.Cp210x, 115200, 4)]
    [InlineData(UsbSerialChipset.Ch34x, 9600, 4)]
    public void BuildInitTransfers_emits_chipset_specific_baud_and_line_coding_commands(
        UsbSerialChipset chipset,
        int baudRate,
        int expectedTransferCount)
    {
        var transfers = UsbSerialDeviceCatalog.BuildInitTransfers(chipset, baudRate, interfaceIndex: 0);
        Assert.Equal(expectedTransferCount, transfers.Count);

        if (chipset == UsbSerialChipset.CdcAcm)
        {
            Assert.NotNull(transfers[0].Payload);
            Assert.Equal(7, transfers[0].Payload!.Length);
            Assert.Equal(baudRate, BinaryPrimitives.ReadInt32LittleEndian(transfers[0].Payload.AsSpan(0, 4)));
            Assert.Equal(8, transfers[0].Payload![6]);
        }

        if (chipset == UsbSerialChipset.Cp210x)
        {
            Assert.NotNull(transfers[1].Payload);
            Assert.Equal(baudRate, BinaryPrimitives.ReadInt32LittleEndian(transfers[1].Payload));
        }
    }

    [Fact]
    public void BuildInitTransfers_validates_baud_rate_interface_and_chipset()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UsbSerialDeviceCatalog.BuildInitTransfers(UsbSerialChipset.CdcAcm, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsbSerialDeviceCatalog.BuildInitTransfers(UsbSerialChipset.CdcAcm, 2_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsbSerialDeviceCatalog.BuildInitTransfers(UsbSerialChipset.Ftdi, 9600, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsbSerialDeviceCatalog.BuildInitTransfers(UsbSerialChipset.Unknown, 9600));
    }

    // ---- Bounded NMEA line framing -----------------------------------------

    [Fact]
    public void NmeaLineBuffer_frames_arbitrarily_fragmented_chunks_and_resyncs_on_dollar()
    {
        var buffer = new NmeaLineBuffer();
        var raw = Encoding.ASCII.GetBytes("junk-prefix$GNGGA,123519,4807.038,N$GPGGA,123520,4807.038,N,01131.000,E,4,12,0.5,545.4,M,46.9,M,,*4E\r\n");
        var lines = new List<string>();

        for (var i = 0; i < raw.Length; i += 3)
        {
            var len = Math.Min(3, raw.Length - i);
            lines.AddRange(buffer.Append(raw.AsSpan(i, len)));
        }

        var single = Assert.Single(lines);
        Assert.StartsWith("$GPGGA,123520", single);
        Assert.Equal(0, buffer.DroppedOverlongLines);
        Assert.Equal(0, buffer.DroppedInvalidLines);
    }

    [Fact]
    public void NmeaLineBuffer_drops_overlong_and_binary_corrupted_lines_without_unbounded_growth()
    {
        var buffer = new NmeaLineBuffer(maxLineLength: 32);
        var overlong = Encoding.ASCII.GetBytes("$" + new string('A', 200) + "\r\n$GPGGA,123519*00\r\n");
        var emitted = buffer.Append(overlong);

        Assert.Equal(["$GPGGA,123519*00"], emitted);
        Assert.Equal(1, buffer.DroppedOverlongLines);

        var binary = new byte[] { (byte)'$', (byte)'G', 0x01, (byte)'P', (byte)'\n', (byte)'$', (byte)'O', (byte)'K', (byte)'\n' };
        var emittedAfterBinary = buffer.Append(binary);

        Assert.Equal(["$OK"], emittedAfterBinary);
        Assert.Equal(1, buffer.DroppedInvalidLines);

        buffer.Reset();
        Assert.Throws<ArgumentOutOfRangeException>(() => new NmeaLineBuffer(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NmeaLineBuffer(2048));
    }

    // ---- StreamGnssReceiverSession lifecycle -------------------------------

    [Fact]
    public async Task StreamGnssReceiverSession_reads_disposes_idempotently_and_honors_cancellation()
    {
        var endpoint = new GnssReceiverEndpoint(
            "usb-1",
            "Reach RS3 (USB)",
            GnssTransportCapabilities.AndroidUsbSerial,
            GnssReceiverProfiles.EmlidReach,
            115200,
            UsbSerialChipset.CdcAcm);

        var closeCount = 0;
        var stream = new MemoryStream(Encoding.ASCII.GetBytes("$GPGGA,1\r\n"));
        var session = new StreamGnssReceiverSession(endpoint, stream, leaveOpen: false, onClose: () => closeCount++);

        var buf = new byte[32];
        var read = await session.ReadAsync(buf);
        Assert.Equal(10, read);
        Assert.Equal(0, await session.ReadAsync(buf));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            session.ReadAsync(buf, new CancellationToken(canceled: true)).AsTask());

        await session.DisposeAsync();
        session.Dispose(); // idempotent

        Assert.True(session.IsDisposed);
        Assert.Equal(1, closeCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadAsync(buf).AsTask());
    }
}
