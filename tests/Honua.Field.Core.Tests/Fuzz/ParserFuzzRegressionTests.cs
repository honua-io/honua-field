// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Field.Core.Ai.OnDevice;
using Honua.Field.Core.Automation;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Forms.Validation;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Core.Field.Sensors.Nfc;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Imaging;
using Honua.Field.Core.Maps;
using Honua.Field.Core.Reports;
using Honua.Field.Core.Sync;
using Honua.Mobile.Sdk.Sensors.Nfc;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Fuzz;

/// <summary>
/// Deterministic seeded fuzz and regression suite covering Core parsers, validators,
/// serializers, and geometry/projection helpers (wave 19). Runs in ~1s in CI.
/// </summary>
public sealed class ParserFuzzRegressionTests
{
    private const int BaseSeed = 20261226;

    private static readonly double[] EdgeDoubles =
    [
        0.0, -0.0, 1.0, -1.0, 0.5, -0.5, 85.05112877980659, -85.05112877980659,
        89.99999999, -89.99999999, 90.0, -90.0, 90.1, -90.1,
        179.99999999, -179.99999999, 180.0, -180.0, 180.1, -180.1,
        360.0, -360.0, 1e10, -1e10, 1e100, -1e100, 1e308, -1e308,
        double.Epsilon, -double.Epsilon, 1e-16, -1e-16,
        double.MaxValue, double.MinValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
    ];

    private static string RandomAscii(Random rng, int maxLen, string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 .,;:=+-*/()[]{}'\"$*!@#%^&?_\\/<>\r\n\t\0")
    {
        var len = rng.Next(0, maxLen + 1);
        var chars = new char[len];
        for (var i = 0; i < len; i++)
        {
            chars[i] = alphabet[rng.Next(alphabet.Length)];
        }

        return new string(chars);
    }

    private static double NextEdgeOrRandomDouble(Random rng, double min = -1000, double max = 1000)
        => rng.Next(5) == 0
            ? EdgeDoubles[rng.Next(EdgeDoubles.Length)]
            : min + rng.NextDouble() * (max - min);

    private static string SignNmea(string body)
    {
        byte xor = 0;
        for (var i = 0; i < body.Length; i++)
        {
            xor ^= (byte)body[i];
        }

        return $"${body}*{xor:X2}";
    }

    // ---- Targeted regression tests for fixed bugs ----

    [Theory]
    [InlineData(-100)]
    [InlineData(-1)]
    [InlineData(31)]
    [InlineData(63)]
    [InlineData(64)]
    public void WebMercator_rejects_out_of_range_zoom_without_shift_overflow(int zoom)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.MapSize(zoom));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.ToWorldPixel(0, 0, zoom));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.FromWorldPixel(0, 0, zoom));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.ToTile(new FieldGeoPoint(0, 0), zoom));
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(0, double.NegativeInfinity)]
    [InlineData(0, 1e308)]
    public void WebMercator_ToWorldPixel_rejects_non_finite_or_overflowing_coordinates(double lat, double lon)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.ToWorldPixel(lat, lon, 12));
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void WebMercator_FromWorldPixel_rejects_non_finite_coordinates(double x, double y)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.FromWorldPixel(x, y, 12));
    }

    [Fact]
    public void NmeaFixAssembler_rejects_negative_satellites_and_non_finite_accuracy()
    {
        var assembler = new NmeaFixAssembler();
        Assert.True(assembler.Process(SignNmea("GNGGA,050622.50,1429.7310,S,04759.9522,E,4,-6,1e308,10.0,M,1.0,M,,")));
        Assert.Null(assembler.Current.SatellitesUsed);
        Assert.Null(assembler.Current.HorizontalAccuracyMeters);

        Assert.True(assembler.Process(SignNmea("GNGST,050622.50,0,0,0,0,1.5e308,1.5e308,1.0")));
        Assert.Null(assembler.Current.HorizontalAccuracyMeters);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e9999")]
    public void NfcFieldBinding_rejects_non_finite_numeric_values(string raw)
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "S",
                    Fields = [new FormField { FieldId = "num", Label = "Num", Type = FormFieldType.Numeric }],
                },
            ],
        };
        var session = FormSession.CreateForNewRecord(form, "r1");
        var binding = new NfcFieldBinding("num", NfcTagSource.Text);

        Assert.False(binding.Apply(NfcTagPayload.FromText(raw), session));
        Assert.Null(session.GetValue("num"));
    }

    [Fact]
    public void RuleBasedTextFieldExtractor_drops_non_finite_numbers_and_avoids_quadratic_blowup()
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "S",
                    Fields =
                    [
                        new FormField { FieldId = "count", Label = "Count", Type = FormFieldType.Numeric },
                        new FormField { FieldId = "ok", Label = "Ok", Type = FormFieldType.YesNo },
                    ],
                },
            ],
        };

        var overflow = RuleBasedTextFieldExtractor.Extract("count: " + new string('9', 400), form);
        Assert.Empty(overflow.Suggestions);

        // Warm up regex compilation / JIT before measuring wall-clock latency.
        _ = RuleBasedTextFieldExtractor.Extract("count: 1. ok yes", form);

        var repeated = "ok " + string.Concat(Enumerable.Repeat("ok ", 2000)) + "z";
        var sw = Stopwatch.StartNew();
        _ = RuleBasedTextFieldExtractor.Extract(repeated, form);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected linear-time match, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void RuleBasedTextFieldExtractor_handles_regex_timeout_without_throwing()
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "S",
                    Fields =
                    [
                        new FormField { FieldId = "notes", Label = "Notes", Type = FormFieldType.Text },
                        new FormField { FieldId = "count", Label = "Count", Type = FormFieldType.Numeric },
                        new FormField { FieldId = "ok", Label = "Ok", Type = FormFieldType.YesNo },
                        new FormField
                        {
                            FieldId = "health",
                            Label = "Health",
                            Type = FormFieldType.SingleChoice,
                            Choices = [new FieldChoice { Value = "good", Label = "Good" }],
                        },
                    ],
                },
            ],
        };

        var longText = new string('a', 200_000) + " notes: x count: 5 ok yes health good";
        var result = RuleBasedTextFieldExtractor.Extract(longText, form, TimeSpan.FromTicks(1));
        Assert.NotNull(result);
    }

    [Theory]
    [InlineData("1e9999")]
    [InlineData("-1e9999")]
    [InlineData("1e309")]
    public void JsonValueConverter_preserves_non_finite_json_numbers_as_raw_text(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var value = JsonValueConverter.ToClrValue(doc.RootElement);
        Assert.Equal(json, value);
    }

    [Fact]
    public void AutomationValue_and_RuleCondition_do_not_collapse_non_finite_numbers()
    {
        Assert.False(AutomationValue.AreEqual("1e9999", "1e500"));
        Assert.False(AutomationValue.AreEqual("1e9999", double.PositiveInfinity));

        var values = new Dictionary<string, object?> { ["x"] = "1e9999" };
        Assert.False(new RuleCondition("x", ConditionOperator.GreaterThan, 10).Matches(values));
        Assert.False(new RuleCondition("x", ConditionOperator.Equals, double.PositiveInfinity).Matches(values));
        Assert.False(new RuleCondition("x", ConditionOperator.Equals, "1e500").Matches(values));
    }

    [Theory]
    [InlineData("12.5")]
    [InlineData("99999999999999999999999")]
    public void PublishedFormSubmission_GetAttachments_ignores_non_int64_size_bytes(string sizeJson)
    {
        var json = $"{{\"attachments\":[{{\"clientAttachmentId\":\"c1\",\"fieldId\":\"f1\",\"partName\":\"file0\",\"sizeBytes\":{sizeJson}}}]}}";
        var sub = new Honua.Field.Core.Forms.PublishedFormSubmission(
            "form1",
            json,
            [new SubmissionFile("file0", "/tmp/a", "image/png", "a.png")]);

        var attachments = sub.GetAttachments();
        Assert.Single(attachments);
        Assert.Null(attachments[0].SizeBytes);
    }

    [Fact]
    public void CrdtRecordMerge_is_strictly_commutative_for_distinct_missing_representations()
    {
        var ts = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var empty = new Dictionary<string, CrdtFieldVersion> { ["k"] = new("", ts, "a") };
        var nil = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(null, ts, "a") };
        var blank = new Dictionary<string, CrdtFieldVersion> { ["k"] = new("   ", ts, "a") };

        Assert.Equal(CrdtRecordMerge.Merge(empty, nil)["k"].Value, CrdtRecordMerge.Merge(nil, empty)["k"].Value);
        Assert.Equal(CrdtRecordMerge.Merge(empty, blank)["k"].Value, CrdtRecordMerge.Merge(blank, empty)["k"].Value);
    }

    [Fact]
    public void CrdtRecordMerge_preserves_updates_across_case_differing_keys_and_breaks_ties_deterministically()
    {
        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        // Case-sensitive input dictionaries with case-differing keys must merge instead of dropping newer edits.
        var leftCaseSensitive = new Dictionary<string, CrdtFieldVersion>(StringComparer.Ordinal)
        {
            ["Status"] = new("draft", t1, "a"),
        };
        var rightCaseSensitive = new Dictionary<string, CrdtFieldVersion>(StringComparer.Ordinal)
        {
            ["status"] = new("submitted", t2, "b"),
        };

        var lr = CrdtRecordMerge.Merge(leftCaseSensitive, rightCaseSensitive);
        var rl = CrdtRecordMerge.Merge(rightCaseSensitive, leftCaseSensitive);
        Assert.Single(lr);
        Assert.Single(rl);
        Assert.Equal("submitted", lr["status"].Value);
        Assert.Equal("submitted", lr["Status"].Value);
        Assert.Equal("submitted", rl["status"].Value);

        // Single case-sensitive input with two case-colliding keys must not throw and must keep the winner.
        var colliding = new Dictionary<string, CrdtFieldVersion>(StringComparer.Ordinal)
        {
            ["Status"] = new("older", t1, "a"),
            ["status"] = new("newer", t2, "a"),
        };
        var normalized = CrdtRecordMerge.Merge(colliding, new Dictionary<string, CrdtFieldVersion>());
        Assert.Single(normalized);
        Assert.Equal("newer", normalized["status"].Value);

        // Exact (TimestampUtc, ActorId) ties across distinct JsonElement shapes and non-missing values
        // must be strictly commutative and associative.
        var jsonEmptyStr = JsonDocument.Parse("\"\"").RootElement.Clone();
        var jsonBlankStr = JsonDocument.Parse("\"   \"").RootElement.Clone();
        var jsonEmptyArr = JsonDocument.Parse("[]").RootElement.Clone();
        var jsonNull = JsonDocument.Parse("null").RootElement.Clone();
        var jsonUndefined = default(JsonElement);
        var jsonNum1 = JsonDocument.Parse("1").RootElement.Clone();
        var jsonNum2 = JsonDocument.Parse("2").RootElement.Clone();

        object?[] tiedValues =
        [
            jsonEmptyStr,
            jsonBlankStr,
            jsonEmptyArr,
            jsonNull,
            jsonUndefined,
            jsonNum1,
            jsonNum2,
            "alpha",
            "beta",
            1,
            2,
            true,
            false,
            new[] { "a" },
            new[] { "b" },
        ];

        for (var i = 0; i < tiedValues.Length; i++)
        {
            for (var j = i + 1; j < tiedValues.Length; j++)
            {
                var a = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(tiedValues[i], t1, "a") };
                var b = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(tiedValues[j], t1, "a") };
                var ab = CrdtRecordMerge.Merge(a, b)["k"].Value;
                var ba = CrdtRecordMerge.Merge(b, a)["k"].Value;
                Assert.Equal(DescribeCrdtValue(ab), DescribeCrdtValue(ba));
            }
        }
    }

    private static string DescribeCrdtValue(object? value) => value switch
    {
        null => "<null>",
        JsonElement { ValueKind: JsonValueKind.Undefined } => "JsonElement:Undefined",
        JsonElement el => $"JsonElement:{el.ValueKind}:{el.GetRawText()}",
        string[] arr => "string[]:" + string.Join(",", arr),
        _ => $"{value.GetType().FullName}:{value}",
    };

    // ---- Deterministic seeded fuzz/property invariants ----

    [Fact]
    public void WebMercator_seeded_fuzz_invariants()
    {
        var rng = new Random(BaseSeed + 1);
        for (var i = 0; i < 10_000; i++)
        {
            var zoom = rng.Next(0, 31);
            var lat = NextEdgeOrRandomDouble(rng, -95, 95);
            var lon = NextEdgeOrRandomDouble(rng, -200, 200);
            var ms = WebMercator.MapSize(zoom);
            Assert.True(double.IsFinite(ms) && ms > 0);

            if (!double.IsFinite(lat) || !double.IsFinite(lon))
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.ToWorldPixel(lat, lon, zoom));
                continue;
            }

            if (!double.IsFinite((lon + 180.0) / 360.0 * ms))
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => WebMercator.ToWorldPixel(lat, lon, zoom));
                continue;
            }

            var (px, py) = WebMercator.ToWorldPixel(lat, lon, zoom);
            Assert.True(double.IsFinite(px) && double.IsFinite(py));

            var back = WebMercator.FromWorldPixel(px, py, zoom);
            Assert.True(double.IsFinite(back.Latitude) && double.IsFinite(back.Longitude));

            if (zoom <= 24 && Math.Abs(lat) <= 85.0 && lon is > -180.0 and < 180.0)
            {
                Assert.InRange(Math.Abs(back.Latitude - lat), 0, 1e-6);
                Assert.InRange(Math.Abs(back.Longitude - lon), 0, 1e-6);
            }

            var (tx, ty) = WebMercator.ToTile(new FieldGeoPoint(lat, lon), zoom);
            var maxTile = (1L << zoom) - 1;
            Assert.InRange(tx, 0, maxTile);
            Assert.InRange(ty, 0, maxTile);
        }
    }

    [Fact]
    public void NmeaLineBuffer_and_FixAssembler_and_Elevation_seeded_fuzz_invariants()
    {
        var rng = new Random(BaseSeed + 2);
        var buf = new NmeaLineBuffer(256);
        for (var i = 0; i < 10_000; i++)
        {
            var len = i % 200 == 0 ? 1024 : rng.Next(0, 128);
            var bytes = new byte[len];
            rng.NextBytes(bytes);
            if (rng.Next(2) == 0 && len > 2)
            {
                bytes[0] = (byte)'$';
                bytes[^1] = (byte)'\n';
            }

            foreach (var line in buf.Append(bytes))
            {
                Assert.InRange(line.Length, 1, buf.MaxLineLength);
                Assert.Equal('$', line[0]);
                Assert.DoesNotContain(line, c => c is < ' ' or > '~');
            }
        }

        var assembler = new NmeaFixAssembler();
        string[] talks = ["GP", "GN", "GL", "GA", "XX"];
        for (var i = 0; i < 10_000; i++)
        {
            if (i % 50 == 0) assembler.Reset();
            var talk = talks[rng.Next(talks.Length)];
            var sentence = (i % 3) switch
            {
                0 => SignNmea($"{talk}GGA,{rng.Next(-1, 25):D2}{rng.Next(0, 61):D2}{rng.Next(0, 61):D2}.50,{rng.Next(0, 92):D2}{rng.Next(0, 62):D2}.10,N,{rng.Next(0, 185):D3}{rng.Next(0, 62):D2}.10,W,{rng.Next(-1, 10)},{rng.Next(-5, 30)},{(rng.Next(5) == 0 ? "1e308" : "1.5")},{rng.Next(-200, 10000)},M,1.0,M,,"),
                1 => SignNmea($"{talk}GST,120000.00,0,0,0,0,{(rng.Next(4) == 0 ? "1e308" : "0.5")},{(rng.Next(4) == 0 ? "1e308" : "0.5")},1.0"),
                _ => SignNmea($"{talk}RMC,120000.00,A,2118.414,N,15751.498,W,{(rng.Next(4) == 0 ? "1e308" : "5.2")},180.0,{rng.Next(1, 32):D2}{rng.Next(1, 13):D2}{rng.Next(0, 99):D2},,,A"),
            };

            assembler.Process(sentence);
            var cur = assembler.Current;
            if (cur.HorizontalAccuracyMeters is { } h) Assert.True(double.IsFinite(h));
            if (cur.SpeedMetersPerSecond is { } sp) Assert.True(double.IsFinite(sp));
            if (cur.SatellitesUsed is { } sat) Assert.True(sat >= 0);

            var ok = GnssElevationCalculator.TryCalculateFromFix(
                new NmeaFix
                {
                    Quality = NmeaFixQuality.Autonomous,
                    AltitudeMeters = NextEdgeOrRandomDouble(rng, -2000, 20000),
                    GeoidSeparationMeters = NextEdgeOrRandomDouble(rng, -300, 300),
                },
                null,
                out var elev);
            if (ok) Assert.True(elev is not null && double.IsFinite(elev.OrthometricElevationMeters));
        }
    }

    [Fact]
    public void Nfc_and_RoleClaim_and_Report_and_Crdt_and_Validation_seeded_fuzz_invariants()
    {
        var rng = new Random(BaseSeed + 3);

        // NfcTagDecoder + NfcAssetTagBinder
        for (var i = 0; i < 10_000; i++)
        {
            var bytes = new byte[rng.Next(0, 48)];
            rng.NextBytes(bytes);
            if (i % 3 == 0 && bytes.Length >= 5)
            {
                bytes[0] = (byte)(0x80 | 0x40 | 0x10 | rng.Next(0, 8));
                bytes[1] = 1;
                bytes[2] = (byte)(bytes.Length - 4);
                bytes[3] = rng.Next(2) == 0 ? (byte)'T' : (byte)'U';
            }

            var decoded = NfcTagDecoder.Decode(bytes, rng.Next(3) == 0 ? null : RandomAscii(rng, 16));
            Assert.True(!decoded.Succeeded || decoded.Payload is not null);

            var text = RandomAscii(rng, 80);
            var resolved = NfcAssetTagBinder.TryResolve(NfcTagPayload.FromText(text), out var res, out var err);
            Assert.True(resolved ? res is not null : !string.IsNullOrEmpty(err));
        }

        // RoleClaimParser
        using var emptyObj = JsonDocument.Parse("{}");
        for (var i = 0; i < 10_000; i++)
        {
            var token = $"h.{RandomAscii(rng, 40, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_+/= .")}.s";
            var roles = RoleClaimParser.ExtractRoles(emptyObj.RootElement, token);
            Assert.DoesNotContain(roles, string.IsNullOrWhiteSpace);
        }

        // MarkdownReportParser + PdfReportWriter
        for (var i = 0; i < 5_000; i++)
        {
            var md = $"# {RandomAscii(rng, 40)}\n- {RandomAscii(rng, 40)}\n{RandomAscii(rng, 60)}";
            var blocks = MarkdownReportParser.Parse(md);
            Assert.All(blocks.Where(b => b.Kind == ReportBlockKind.Heading), b => Assert.InRange(b.Level, 1, 3));
            if (i < 500)
            {
                var pdf = PdfReportWriter.Write(md);
                Assert.True(pdf.Length > 20 && pdf[0] == (byte)'%');
            }
        }

        // CrdtRecordMerge commutativity, idempotency, associativity
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 10_000; i++)
        {
            // Valid CRDT causal model: each (timestamp, actor) pair represents one logical write
            // (possibly encoded as different missing representations like null / "" / "   ").
            object? MissingOrValue(int v) => v switch { 0 => null, 1 => "", 2 => "   ", 3 => 1, _ => "x" };
            var v1 = rng.Next(5);
            var v2 = rng.Next(5);
            var v3 = rng.Next(5);
            var t1 = baseTime.AddSeconds(rng.Next(0, 3));
            var t2 = baseTime.AddSeconds(rng.Next(0, 3));
            var t3 = baseTime.AddSeconds(rng.Next(0, 3));
            var d1 = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(MissingOrValue(v1), t1, "a") };
            var d2 = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(MissingOrValue(v2), t2, "b") };
            var d3 = new Dictionary<string, CrdtFieldVersion> { ["k"] = new(MissingOrValue(v3), t3, "c") };

            var ab = CrdtRecordMerge.Merge(d1, d2)["k"];
            var ba = CrdtRecordMerge.Merge(d2, d1)["k"];
            Assert.Equal(ab.TimestampUtc, ba.TimestampUtc);
            Assert.Equal(ab.ActorId, ba.ActorId);
            Assert.Equal(ab.Value, ba.Value);

            var aa = CrdtRecordMerge.Merge(d1, d1)["k"];
            Assert.Equal(d1["k"].Value, aa.Value);

            var abc1 = CrdtRecordMerge.Merge(CrdtRecordMerge.Merge(d1, d2), d3)["k"];
            var abc2 = CrdtRecordMerge.Merge(d1, CrdtRecordMerge.Merge(d2, d3))["k"];
            Assert.Equal(abc1.Value, abc2.Value);
        }

        // FieldValidationEvaluator ReDoS guard + ImageResizePlan invariants
        var section = new FormSection { SectionId = "s", Label = "S" };
        var field = new FormField { FieldId = "x", Label = "X", Type = FormFieldType.Text };
        var redosRule = new FormFieldValidationRule { FieldId = "x", Pattern = "^(a+)+$" };
        _ = FieldValidationEvaluator.Evaluate(
            new FieldState(field, section, 0) { Value = "a" },
            [redosRule],
            new Dictionary<string, object?>());

        var redosSw = Stopwatch.StartNew();
        var redosErrors = FieldValidationEvaluator.Evaluate(
            new FieldState(field, section, 0) { Value = new string('a', 35) + "!" },
            [redosRule],
            new Dictionary<string, object?>());
        redosSw.Stop();
        Assert.NotEmpty(redosErrors);
        Assert.True(redosSw.ElapsedMilliseconds < 2000, $"Expected bounded ReDoS timeout, took {redosSw.ElapsedMilliseconds}ms.");

        for (var i = 0; i < 10_000; i++)
        {
            var w = rng.Next(1, 20000);
            var h = rng.Next(1, 20000);
            var max = rng.Next(1, 4096);
            var plan = ImageResizePlan.For(w, h, max);
            Assert.InRange(plan.TargetWidth, 1, max);
            Assert.InRange(plan.TargetHeight, 1, max);
        }
    }

    [Fact]
    public void Extractor_and_Automation_and_Maps_seeded_fuzz_invariants()
    {
        var rng = new Random(BaseSeed + 4);
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "S",
                    Fields =
                    [
                        new FormField { FieldId = "count", Label = "Count", Type = FormFieldType.Numeric },
                        new FormField { FieldId = "ok", Label = "Ok", Type = FormFieldType.YesNo },
                        new FormField { FieldId = "notes", Label = "Notes", Type = FormFieldType.Text },
                    ],
                },
            ],
        };

        for (var i = 0; i < 5_000; i++)
        {
            var text = RandomAscii(rng, 60, "countoknotes:=-.,;0123456789yesnotruefalse \n");
            var res = RuleBasedTextFieldExtractor.Extract(text, form);
            Assert.All(res.Suggestions, s =>
            {
                if (s.Value is double d)
                {
                    Assert.True(double.IsFinite(d));
                }
            });
        }

        object?[] vals = [null, "", "NaN", "Infinity", "-Infinity", "1e9999", "1e500", "100", 100, 100.0, 100L, double.NaN, double.PositiveInfinity, true, "true"];
        for (var i = 0; i < 10_000; i++)
        {
            var a = vals[rng.Next(vals.Length)];
            var b = vals[rng.Next(vals.Length)];
            Assert.Equal(AutomationValue.AreEqual(a, b), AutomationValue.AreEqual(b, a));
            var dict = new Dictionary<string, object?> { ["f"] = a };
            _ = new RuleCondition("f", ConditionOperator.GreaterThan, b).Matches(dict);
        }

        var validator = new RasterTileValidator();
        for (var i = 0; i < 2_000; i++)
        {
            var bytes = new byte[rng.Next(0, 64)];
            rng.NextBytes(bytes);
            if (bytes.Length >= 2 && i % 2 == 0)
            {
                bytes[0] = 0xFF;
                bytes[1] = 0xD8;
            }

            _ = validator.Accept(bytes);
            _ = OsmTileUrl.AllowsOfflinePrefetch(RandomAscii(rng, 40), true);
            _ = new SyncExtent(NextEdgeOrRandomDouble(rng), NextEdgeOrRandomDouble(rng), NextEdgeOrRandomDouble(rng), NextEdgeOrRandomDouble(rng))
                .Contains(new PlanarPoint(NextEdgeOrRandomDouble(rng), NextEdgeOrRandomDouble(rng)));
        }
    }
}
