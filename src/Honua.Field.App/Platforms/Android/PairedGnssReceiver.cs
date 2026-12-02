// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.Bluetooth;
using Android.Content;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Presentation.Geometry;

namespace Honua.Field.App.Platforms.Android;

public sealed class PairedReceiverPermission : Permissions.BasePlatformPermission
{
    public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
        OperatingSystem.IsAndroidVersionAtLeast(31) ? [(global::Android.Manifest.Permission.BluetoothConnect, true)] : [];
}

internal sealed record PairedGnssReceiver(string Address, string Label)
{
    private static BluetoothAdapter GetAdapter()
    {
        var manager = (BluetoothManager?)global::Android.App.Application.Context.GetSystemService(Context.BluetoothService);
        if (manager?.Adapter is not { IsEnabled: true } adapter)
        {
            throw new InvalidOperationException("Turn on Bluetooth to use a paired GNSS receiver.");
        }

        return adapter;
    }

    internal static PairedGnssReceiver[] List()
        => (GetAdapter().BondedDevices ?? []).Where(device => device.Address is not null)
            .Select(device => new PairedGnssReceiver(device.Address!, $"{device.Name ?? "Receiver"} ({device.Address})"))
            .OrderBy(receiver => receiver.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();

    internal Task<NmeaFix> ReadAsync(Action<NmeaFix> report, CancellationToken token) => Task.Run(() =>
    {
        var device = GetAdapter().GetRemoteDevice(Address);
        using var service = Java.Util.UUID.FromString("00001101-0000-1000-8000-00805f9b34fb");
        using var socket = device?.CreateRfcommSocketToServiceRecord(service)
            ?? throw new IOException("Cannot open the receiver serial port.");
        void CloseSocket()
        {
            try { socket.Close(); }
            catch (Exception ex) when (ex is Java.IO.IOException or IOException) { }
        }

        using var cancel = token.Register(CloseSocket);
        token.ThrowIfCancellationRequested();
        try
        {
            socket.Connect();
            using var stream = socket.InputStream ?? throw new IOException("Receiver has no input stream.");
            return ReceiverVertexCapture.Read(stream, TimeProvider.System, report, token);
        }
        finally
        {
            // Close the underlying Bluetooth connection even when the peer stops sending.
            CloseSocket();
        }
    }, token);
}
