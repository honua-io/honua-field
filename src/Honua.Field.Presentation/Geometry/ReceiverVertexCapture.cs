// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;

namespace Honua.Field.Presentation.Geometry;

/// <summary>Reads one fresh, qualifying GNSS vertex from a connected receiver for the capture screen.</summary>
public static class ReceiverVertexCapture
{
    /// <summary>Default maximum horizontal accuracy (metres) for RTK fixed vertex capture.</summary>
    public const double MaximumAccuracyMeters = 0.10;

    /// <summary>Reads one fresh, fixed RTK vertex synchronously from a stream (Bluetooth SPP or replay).</summary>
    /// <param name="stream">Connected NMEA byte stream.</param>
    /// <param name="clock">Time source used to enforce the 5-second fix freshness window.</param>
    /// <param name="report">Callback invoked for each assembled fix update.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>The first qualifying RTK fixed <see cref="NmeaFix"/>.</returns>
    // The transport must interrupt a blocking Read when capture is canceled.
    public static NmeaFix Read(Stream stream, TimeProvider clock, Action<NmeaFix> report, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(report);

        var assembler = new NmeaFixAssembler();
        var lineBuffer = new NmeaLineBuffer();
        var chunk = new byte[512];
        NmeaFix? qualified = null;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = stream.Read(chunk);
            if (count == 0)
            {
                throw new EndOfStreamException("Receiver disconnected before a qualifying fix.");
            }

            lineBuffer.Append(chunk.AsSpan(0, count), sentence =>
            {
                if (qualified is not null)
                {
                    return;
                }

                if (assembler.Process(sentence))
                {
                    var fix = assembler.Current;
                    token.ThrowIfCancellationRequested();
                    report(fix);
                    if (Qualifies(fix, clock.GetUtcNow(), MaximumAccuracyMeters, requireRtkFixed: true, requireGstAccuracy: true))
                    {
                        qualified = fix;
                    }
                }
            });

            if (qualified is not null)
            {
                return qualified;
            }
        }
    }

    /// <summary>
    /// Reads one fresh, qualifying GNSS vertex asynchronously from any
    /// <see cref="IGnssReceiverSession"/> (Bluetooth SPP, Android USB-serial, or replay)
    /// using profile-aware accuracy and RTK gating and bounded line framing.
    /// </summary>
    /// <param name="session">Open receiver byte stream session.</param>
    /// <param name="profile">Receiver profile supplying default accuracy and RTK requirements.</param>
    /// <param name="clock">Time source used to enforce the 5-second fix freshness window.</param>
    /// <param name="report">Callback invoked for each assembled fix update.</param>
    /// <param name="token">Cancellation token.</param>
    /// <param name="maxAccuracyMeters">Optional horizontal accuracy override in metres.</param>
    /// <param name="requireRtkFixed">Optional override for requiring RTK Fixed quality.</param>
    /// <returns>The first qualifying <see cref="NmeaFix"/>.</returns>
    public static async Task<NmeaFix> ReadAsync(
        IGnssReceiverSession session,
        GnssReceiverProfile profile,
        TimeProvider clock,
        Action<NmeaFix> report,
        CancellationToken token = default,
        double? maxAccuracyMeters = null,
        bool? requireRtkFixed = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(report);

        var accuracyLimit = maxAccuracyMeters ?? profile.DefaultMaxHorizontalAccuracyMeters;
        if (!double.IsFinite(accuracyLimit) || accuracyLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAccuracyMeters), accuracyLimit, "Accuracy limit must be positive.");
        }

        var mustBeRtkFixed = requireRtkFixed ?? profile.SupportsRtk;
        var mustHaveGst = mustBeRtkFixed && profile.RequiresGstForRtk;

        var assembler = new NmeaFixAssembler();
        var lineBuffer = new NmeaLineBuffer();
        var chunk = new byte[512];
        NmeaFix? qualified = null;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await session.ReadAsync(chunk, token).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException("Receiver disconnected before a qualifying fix.");
            }

            lineBuffer.Append(chunk.AsSpan(0, count), sentence =>
            {
                if (qualified is not null)
                {
                    return;
                }

                if (assembler.Process(sentence))
                {
                    var fix = assembler.Current;
                    token.ThrowIfCancellationRequested();
                    report(fix);
                    if (Qualifies(fix, clock.GetUtcNow(), accuracyLimit, mustBeRtkFixed, mustHaveGst))
                    {
                        qualified = fix;
                    }
                }
            });

            if (qualified is not null)
            {
                return qualified;
            }
        }
    }

    private static bool Qualifies(
        NmeaFix fix,
        DateTimeOffset now,
        double maxAccuracyMeters,
        bool requireRtkFixed,
        bool requireGstAccuracy)
    {
        if (!fix.HasPosition || fix.UtcTime is not { } utc)
        {
            return false;
        }

        if (requireRtkFixed && !fix.IsRtkFixed)
        {
            return false;
        }

        if (requireGstAccuracy && !fix.HasGstHorizontalAccuracy)
        {
            return false;
        }

        if (fix.HorizontalAccuracyMeters is { } reported && reported <= 0)
        {
            return false;
        }

        if (requireGstAccuracy && fix.HorizontalAccuracyMeters is null)
        {
            return false;
        }

        // GGA/GST often have no date. Use the nearest UTC day across midnight.
        double age = fix.Timestamp is { } timestamp ? Math.Abs((now - timestamp).TotalSeconds)
            : Math.Abs(Math.IEEERemainder((now.TimeOfDay - utc).TotalSeconds, TimeSpan.FromDays(1).TotalSeconds));
        if (age > 5)
        {
            return false;
        }

        var gate = new VertexQualityGate
        {
            MaxAccuracyMeters = maxAccuracyMeters,
            RequireFixAccuracy = requireGstAccuracy,
        };

        var averager = new GpsAverager();
        averager.Add(fix.ToFieldGeoPoint());
        return gate.Evaluate(averager, fix).Accepted;
    }
}
