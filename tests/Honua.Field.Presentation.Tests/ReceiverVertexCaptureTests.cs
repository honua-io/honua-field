// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Presentation.Geometry;

namespace Honua.Field.Presentation.Tests;

public sealed class ReceiverVertexCaptureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 35, 19, TimeSpan.Zero);

    [Fact]
    public void Adds_one_undoable_receiver_vertex_after_float_recovers_to_fixed()
    {
        var reported = new List<NmeaFix>();
        using var stream = StreamFor(Gga("123518", 5), Gst("123518"), Gst("123519"), Gga("123519"));
        var fix = ReceiverVertexCapture.Read(stream, new Clock(Now), reported.Add, default);

        Assert.Contains(reported, sample => sample.Quality == NmeaFixQuality.RtkFloat);
        Assert.True(fix.IsRtkFixed);
        Assert.Equal(0.03, fix.HorizontalAccuracyMeters!.Value, 3);
        var capture = new MapCaptureViewModel(CapturedGeometryType.Line);
        capture.AddAveragedVertex([fix.ToFieldGeoPoint()]);
        var point = Assert.Single(capture.Vertices);
        Assert.Equal(48.1173, point.Latitude, 6);
        Assert.Equal(11.516667, point.Longitude, 6);
        capture.UndoCommand.Execute(null);
        Assert.Empty(capture.Vertices);
    }

    [Theory]
    [InlineData("123519", 5, "123519", "0.02")] // float
    [InlineData("123519", 4, "123519", "0.20")] // outside the threshold
    [InlineData("123519", 4, "123519", "0")]    // zero reported uncertainty
    [InlineData("123519", 4, "123518", "0.02")] // accuracy from a different epoch
    [InlineData("123500", 4, "123500", "0.02")] // stale
    public void Disconnect_without_qualifying_sample_does_not_supply_a_vertex(string time, int quality,
        string accuracyTime, string uncertainty)
    {
        using var stream = StreamFor(Gga(time, quality), Gst(accuracyTime, uncertainty, uncertainty));
        Assert.Throws<EndOfStreamException>(() =>
            ReceiverVertexCapture.Read(stream, new Clock(Now), _ => { }, default));
    }

    [Fact]
    public void Ignores_corrupt_accuracy_even_when_hdop_estimate_is_under_threshold()
    {
        var corrupt = Gst("123519")[..^4] + "ZZ\r\n";
        using var stream = StreamFor(Gga("123519"), corrupt);
        Assert.Throws<EndOfStreamException>(() =>
            ReceiverVertexCapture.Read(stream, new Clock(Now), _ => { }, default));
    }

    [Fact]
    public void Honors_explicit_old_rmc_date_and_accepts_undated_fix_across_midnight()
    {
        using var old = StreamFor(Sentence("GNRMC,123519,A,4807.038,N,01131.000,E,0,0,301126,,,A"),
            Gga("123519"), Gst("123519"));
        Assert.Throws<EndOfStreamException>(() =>
            ReceiverVertexCapture.Read(old, new Clock(Now), _ => { }, default));

        using var midnight = StreamFor(Gga("235959"), Gst("235959"));
        var fix = ReceiverVertexCapture.Read(midnight, new Clock(new DateTimeOffset(2026, 12, 1, 0, 0, 1, TimeSpan.Zero)),
            _ => { }, default);
        Assert.True(fix.IsRtkFixed);
    }

    [Fact]
    public void Canceled_read_does_not_consume_buffered_receiver_fix()
    {
        using var stream = StreamFor(Gga("123519"), Gst("123519"));
        Assert.Throws<OperationCanceledException>(() =>
            ReceiverVertexCapture.Read(stream, new Clock(Now), _ => { }, new CancellationToken(true)));
        Assert.Equal(0, stream.Position);
    }

    private static string Gga(string time, int quality = 4)
        => Sentence($"GNGGA,{time},4807.038,N,01131.000,E,{quality},12,0.001,545.4,M,46.9,M,,");

    private static string Gst(string time, string latitude = "0.023", string longitude = "0.020")
        => Sentence($"GNGST,{time},0.006,0.023,0.020,273.6,{latitude},{longitude},0.031");

    private static string Sentence(string body) => $"${body}*{body.Aggregate(0, (checksum, c) => checksum ^ c):X2}\r\n";

    private static Stream StreamFor(params string[] sentences) =>
        new FragmentedStream(Encoding.ASCII.GetBytes(string.Concat(sentences)));

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(7, buffer.Length)]);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
