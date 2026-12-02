// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;

namespace Honua.Field.Presentation.Geometry;

/// <summary>Reads one fresh, fixed RTK vertex from a connected receiver for the capture screen.</summary>
public static class ReceiverVertexCapture
{
    public const double MaximumAccuracyMeters = 0.10;

    private static readonly VertexQualityGate Gate = new()
    {
        MaxAccuracyMeters = MaximumAccuracyMeters,
        RequireFixAccuracy = true,
    };

    // The transport must interrupt a blocking Read when capture is canceled.
    public static NmeaFix Read(Stream stream, TimeProvider clock, Action<NmeaFix> report, CancellationToken token)
    {
        var assembler = new NmeaFixAssembler();
        var chunk = new byte[512];
        var sentence = new char[256];
        int length = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = stream.Read(chunk);
            if (count == 0)
            {
                throw new EndOfStreamException("Receiver disconnected before a qualifying fix.");
            }

            for (int i = 0; i < count; i++)
            {
                char c = (char)chunk[i];
                if (c is '\n' or '\r')
                {
                    if (length > 0 && assembler.Process(new string(sentence, 0, length)))
                    {
                        var fix = assembler.Current;
                        token.ThrowIfCancellationRequested();
                        report(fix);
                        if (Qualifies(fix, clock.GetUtcNow()))
                        {
                            return fix;
                        }
                    }

                    length = 0;
                }
                else if (c == '$')
                {
                    sentence[0] = c;
                    length = 1;
                }
                else if (length > 0)
                {
                    if (length == sentence.Length || c is < ' ' or > '~')
                    {
                        length = 0;
                    }
                    else
                    {
                        sentence[length++] = c;
                    }
                }
            }
        }
    }

    private static bool Qualifies(NmeaFix fix, DateTimeOffset now)
    {
        if (!fix.IsRtkFixed || !fix.HasPosition || !fix.HasGstHorizontalAccuracy || fix.HorizontalAccuracyMeters is not > 0 ||
            fix.UtcTime is not { } utc)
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

        var averager = new GpsAverager();
        averager.Add(fix.ToFieldGeoPoint());
        return Gate.Evaluate(averager, fix).Accepted;
    }
}
