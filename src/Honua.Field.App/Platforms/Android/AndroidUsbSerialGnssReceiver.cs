// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.App;
using Android.Content;
using Android.Hardware.Usb;
using Honua.Field.Core.Field.Geometry.Nmea;

namespace Honua.Field.App.Platforms.Android;

/// <summary>
/// Android USB-serial GNSS receiver transport supporting USB CDC-ACM, FTDI, CP210x,
/// and CH34x external receivers over Android USB Host mode. Uses <see cref="UsbSerialDeviceCatalog"/>
/// for descriptor classification and chipset initialization, bounded bulk-IN reads, and
/// leak-free interface release + connection closure on disconnect, cancellation, or dispose.
/// </summary>
internal sealed class AndroidUsbSerialGnssReceiver : IGnssReceiverTransport
{
    private const string UsbPermissionAction = "io.honua.collect.USB_GNSS_PERMISSION";
    private const int ControlTransferTimeoutMs = 1000;
    private const int BulkReadTimeoutMs = 250;
    private const int MaxBulkChunkBytes = 512;

    public GnssTransportCapabilities TransportKind => GnssTransportCapabilities.AndroidUsbSerial;

    public Task<IReadOnlyList<GnssReceiverEndpoint>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manager = TryGetUsbManager();
        if (manager?.DeviceList is not { Count: > 0 } devices)
        {
            return Task.FromResult<IReadOnlyList<GnssReceiverEndpoint>>([]);
        }

        var endpoints = new List<GnssReceiverEndpoint>();
        foreach (var device in devices.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDescribeAndMatch(device, out var match) && match is not null)
            {
                var productLabel = !string.IsNullOrWhiteSpace(device.ProductName)
                    ? device.ProductName.Trim()
                    : match.SuggestedProfile.DisplayName;
                var displayName = $"{productLabel} (USB · {match.ChipsetName})";
                endpoints.Add(new GnssReceiverEndpoint(
                    Id: device.DeviceName,
                    DisplayName: displayName,
                    Transport: GnssTransportCapabilities.AndroidUsbSerial,
                    Profile: match.SuggestedProfile,
                    BaudRate: match.RecommendedBaudRate,
                    UsbChipset: match.Chipset));
            }
        }

        endpoints.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return Task.FromResult<IReadOnlyList<GnssReceiverEndpoint>>(endpoints);
    }

    public async Task<IGnssReceiverSession> OpenAsync(
        GnssReceiverEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        cancellationToken.ThrowIfCancellationRequested();

        var manager = TryGetUsbManager()
            ?? throw new InvalidOperationException("USB Host service is unavailable on this Android device.");

        if (manager.DeviceList is null || !manager.DeviceList.TryGetValue(endpoint.Id, out var device) || device is null)
        {
            throw new IOException("The selected USB GNSS receiver is no longer attached.");
        }

        if (!TryDescribeAndMatch(device, out var match) || match is null)
        {
            throw new IOException("The selected USB device is not a supported USB-serial GNSS receiver.");
        }

        if (!manager.HasPermission(device))
        {
            var granted = await RequestPermissionAsync(manager, device, cancellationToken).ConfigureAwait(false);
            if (!granted)
            {
                throw new InvalidOperationException("USB permission is required to read from the attached GNSS receiver.");
            }
        }

        var (controlInterface, dataInterface, bulkIn) = FindSerialInterfaces(device);
        if (dataInterface is null || bulkIn is null)
        {
            throw new IOException("The USB GNSS receiver does not expose a readable serial bulk endpoint.");
        }

        var connection = manager.OpenDevice(device)
            ?? throw new IOException("Cannot open the USB GNSS receiver connection.");

        var claimedControl = false;
        var claimedData = false;
        try
        {
            if (controlInterface is not null && !ReferenceEquals(controlInterface, dataInterface))
            {
                claimedControl = connection.ClaimInterface(controlInterface, true);
                if (!claimedControl)
                {
                    throw new IOException("Cannot claim the USB GNSS control interface.");
                }
            }

            claimedData = connection.ClaimInterface(dataInterface, true);
            if (!claimedData)
            {
                throw new IOException("Cannot claim the USB GNSS serial data interface.");
            }

            var controlIndex = controlInterface?.Id ?? dataInterface.Id;
            var chipset = endpoint.UsbChipset ?? match.Chipset;
            var baudRate = endpoint.BaudRate > 0 ? endpoint.BaudRate : match.RecommendedBaudRate;
            foreach (var transfer in UsbSerialDeviceCatalog.BuildInitTransfers(chipset, baudRate, controlIndex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var payload = transfer.Payload;
                _ = connection.ControlTransfer(
                    (UsbAddressing)transfer.RequestType,
                    transfer.Request,
                    transfer.Value,
                    transfer.Index,
                    payload,
                    payload?.Length ?? 0,
                    ControlTransferTimeoutMs);
            }

            return new AndroidUsbSerialSession(
                endpoint,
                manager,
                device.DeviceName,
                connection,
                controlInterface,
                dataInterface,
                bulkIn);
        }
        catch
        {
            if (claimedData)
            {
                try { connection.ReleaseInterface(dataInterface); } catch { }
            }

            if (claimedControl && controlInterface is not null)
            {
                try { connection.ReleaseInterface(controlInterface); } catch { }
            }

            try { connection.Close(); } catch { }
            throw;
        }
    }

    private static UsbManager? TryGetUsbManager()
        => global::Android.App.Application.Context.GetSystemService(Context.UsbService) as UsbManager;

    private static bool TryDescribeAndMatch(UsbDevice device, out UsbSerialMatch? match)
    {
        for (var i = 0; i < device.InterfaceCount; i++)
        {
            var iface = device.GetInterface(i);
            var descriptor = new UsbSerialDeviceDescriptor(
                VendorId: device.VendorId,
                ProductId: device.ProductId,
                DeviceClass: (int)device.DeviceClass,
                InterfaceClass: (int)iface.InterfaceClass,
                ProductName: device.ProductName,
                ManufacturerName: device.ManufacturerName);
            if (UsbSerialDeviceCatalog.TryMatch(descriptor, out match) && match is not null)
            {
                return true;
            }
        }

        var fallbackDescriptor = new UsbSerialDeviceDescriptor(
            VendorId: device.VendorId,
            ProductId: device.ProductId,
            DeviceClass: (int)device.DeviceClass,
            InterfaceClass: 0,
            ProductName: device.ProductName,
            ManufacturerName: device.ManufacturerName);
        return UsbSerialDeviceCatalog.TryMatch(fallbackDescriptor, out match);
    }

    private static (UsbInterface? ControlInterface, UsbInterface? DataInterface, UsbEndpoint? BulkIn)
        FindSerialInterfaces(UsbDevice device)
    {
        UsbInterface? controlInterface = null;
        UsbInterface? dataInterface = null;
        UsbEndpoint? bulkIn = null;

        for (var i = 0; i < device.InterfaceCount; i++)
        {
            var iface = device.GetInterface(i);
            if (controlInterface is null && (int)iface.InterfaceClass == UsbSerialDeviceCatalog.UsbClassComm)
            {
                controlInterface = iface;
            }

            for (var j = 0; j < iface.EndpointCount; j++)
            {
                var ep = iface.GetEndpoint(j);
                if (ep is not null && ep.Type == UsbAddressing.XferBulk && ep.Direction == UsbAddressing.In)
                {
                    dataInterface = iface;
                    bulkIn = ep;
                    break;
                }
            }

            if (bulkIn is not null)
            {
                break;
            }
        }

        return (controlInterface, dataInterface, bulkIn);
    }

    private static async Task<bool> RequestPermissionAsync(
        UsbManager manager,
        UsbDevice device,
        CancellationToken cancellationToken)
    {
        var context = global::Android.App.Application.Context;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new UsbPermissionBroadcastReceiver(device.DeviceName, tcs);
        var filter = new IntentFilter(UsbPermissionAction);

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        }
        else
        {
            context.RegisterReceiver(receiver, filter);
        }

        try
        {
            var intent = new Intent(UsbPermissionAction);
            intent.SetPackage(context.PackageName);
            var flags = PendingIntentFlags.UpdateCurrent;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                flags |= PendingIntentFlags.Mutable;
            }

            var pending = PendingIntent.GetBroadcast(context, 0, intent, flags);
            if (pending is null)
            {
                return false;
            }

            manager.RequestPermission(device, pending);
            using var cancel = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            try { context.UnregisterReceiver(receiver); } catch { }
            receiver.Dispose();
        }
    }

    private sealed class UsbPermissionBroadcastReceiver(string expectedDeviceName, TaskCompletionSource<bool> tcs)
        : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent is null || !string.Equals(intent.Action, UsbPermissionAction, StringComparison.Ordinal))
            {
                return;
            }

            var granted = intent.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false);
            var extraDevice = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent.GetParcelableExtra(UsbManager.ExtraDevice, Java.Lang.Class.FromType(typeof(UsbDevice))) as UsbDevice
                : intent.GetParcelableExtra(UsbManager.ExtraDevice) as UsbDevice;

            if (extraDevice is null || string.Equals(extraDevice.DeviceName, expectedDeviceName, StringComparison.Ordinal))
            {
                tcs.TrySetResult(granted);
            }
        }
    }

    private sealed class AndroidUsbSerialSession(
        GnssReceiverEndpoint endpoint,
        UsbManager manager,
        string deviceName,
        UsbDeviceConnection connection,
        UsbInterface? controlInterface,
        UsbInterface dataInterface,
        UsbEndpoint bulkIn) : IGnssReceiverSession
    {
        private readonly byte[] _transferBuffer = new byte[MaxBulkChunkBytes];
        private int _disposed;

        public GnssReceiverEndpoint Endpoint => endpoint;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return ValueTask.FromResult(0);
            }

            return new ValueTask<int>(Task.Run(() => ReadChunkBlocking(buffer, cancellationToken), cancellationToken));
        }

        private int ReadChunkBlocking(Memory<byte> destination, CancellationToken cancellationToken)
        {
            var maxRead = Math.Min(destination.Length, _transferBuffer.Length);
            while (true)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var count = connection.BulkTransfer(bulkIn, _transferBuffer, maxRead, BulkReadTimeoutMs);
                if (count > 0)
                {
                    _transferBuffer.AsSpan(0, count).CopyTo(destination.Span);
                    return count;
                }

                // A negative result on Android BulkTransfer means either a read timeout or a detached device.
                if (Volatile.Read(ref _disposed) != 0 || manager.DeviceList is null || !manager.DeviceList.ContainsKey(deviceName))
                {
                    return 0;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { connection.ReleaseInterface(dataInterface); } catch { }
            if (controlInterface is not null && !ReferenceEquals(controlInterface, dataInterface))
            {
                try { connection.ReleaseInterface(controlInterface); } catch { }
            }

            try { connection.Close(); } catch { }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
