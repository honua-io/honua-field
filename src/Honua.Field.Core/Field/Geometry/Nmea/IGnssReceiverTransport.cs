// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>
/// A discovered external GNSS receiver endpoint (Bluetooth SPP or Android USB-serial)
/// ready to be opened as an NMEA byte stream session.
/// </summary>
/// <param name="Id">Transport-unique endpoint identifier (Bluetooth MAC address or USB device path/ID).</param>
/// <param name="DisplayName">Human-readable label for device selection menus.</param>
/// <param name="Transport">Transport mechanism for this endpoint.</param>
/// <param name="Profile">Suggested or configured receiver profile.</param>
/// <param name="BaudRate">Serial baud rate to configure when applicable.</param>
/// <param name="UsbChipset">Matched USB-serial chipset when <see cref="Transport"/> is <see cref="GnssTransportCapabilities.AndroidUsbSerial"/>.</param>
public sealed record GnssReceiverEndpoint(
    string Id,
    string DisplayName,
    GnssTransportCapabilities Transport,
    GnssReceiverProfile Profile,
    int BaudRate,
    UsbSerialChipset? UsbChipset = null);

/// <summary>
/// An active external GNSS receiver byte stream session (Bluetooth RFCOMM, USB-serial,
/// or in-memory test stream). Implementations must support prompt cancellation and
/// idempotent disposal without leaking sockets or USB handles.
/// </summary>
public interface IGnssReceiverSession : IAsyncDisposable, IDisposable
{
    /// <summary>The endpoint backing this session.</summary>
    GnssReceiverEndpoint Endpoint { get; }

    /// <summary>
    /// Reads the next chunk of NMEA bytes into <paramref name="buffer"/>. Returns <c>0</c>
    /// when the receiver disconnects cleanly.
    /// </summary>
    /// <param name="buffer">Destination byte buffer.</param>
    /// <param name="cancellationToken">Cancellation token interrupting the read.</param>
    /// <returns>Number of bytes read, or <c>0</c> on end-of-stream / disconnect.</returns>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport provider capable of discovering and opening external GNSS receiver sessions
/// over a physical transport such as Bluetooth Classic SPP or Android USB-serial.
/// </summary>
public interface IGnssReceiverTransport
{
    /// <summary>The physical transport this provider implements.</summary>
    GnssTransportCapabilities TransportKind { get; }

    /// <summary>Enumerates currently attached or paired receiver endpoints.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Discovered receiver endpoints.</returns>
    Task<IReadOnlyList<GnssReceiverEndpoint>> DiscoverAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens a streaming NMEA session for <paramref name="endpoint"/>.</summary>
    /// <param name="endpoint">Endpoint returned by <see cref="DiscoverAsync"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An open receiver session that the caller must dispose.</returns>
    Task<IGnssReceiverSession> OpenAsync(GnssReceiverEndpoint endpoint, CancellationToken cancellationToken = default);
}

/// <summary>
/// Decoupled <see cref="Stream"/>-backed <see cref="IGnssReceiverSession"/> used by Bluetooth SPP,
/// replay fixtures, and unit tests. Guarantees idempotent close/dispose and optional disconnect
/// callback invocation when canceled or disposed.
/// </summary>
public sealed class StreamGnssReceiverSession : IGnssReceiverSession
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly Action? _onClose;
    private int _disposed;

    /// <summary>Creates a stream-backed GNSS receiver session.</summary>
    /// <param name="endpoint">Endpoint metadata.</param>
    /// <param name="stream">Underlying readable byte stream.</param>
    /// <param name="leaveOpen">Whether disposing the session leaves <paramref name="stream"/> open.</param>
    /// <param name="onClose">Optional idempotent close hook (e.g. closing an underlying Bluetooth socket).</param>
    public StreamGnssReceiverSession(
        GnssReceiverEndpoint endpoint,
        Stream stream,
        bool leaveOpen = false,
        Action? onClose = null)
    {
        Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _leaveOpen = leaveOpen;
        _onClose = onClose;
    }

    /// <inheritdoc />
    public GnssReceiverEndpoint Endpoint { get; }

    /// <summary>Whether this session has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return _stream.ReadAsync(buffer, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }
        finally
        {
            _onClose?.Invoke();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!_leaveOpen)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _onClose?.Invoke();
        }
    }
}
