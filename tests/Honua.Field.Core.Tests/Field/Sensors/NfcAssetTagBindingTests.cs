// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Honua.Field.Core.Assignments;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Sensors.Nfc;
using Honua.Mobile.Sdk.Sensors.Nfc;
using Honua.Sdk.Field.Forms;

namespace Honua.Field.Core.Tests.Field.Sensors;

public sealed class NfcAssetTagBindingTests
{
    private static FormDefinition AssetInspectionForm() => new()
    {
        FormId = "hydrant-inspection",
        Name = "Hydrant Inspection",
        Sections =
        [
            new FormSection
            {
                SectionId = "main",
                Label = "Main",
                Fields =
                [
                    new FormField { FieldId = "assetId", Label = "Asset ID", Type = FormFieldType.Text },
                    new FormField { FieldId = "zone", Label = "Zone", Type = FormFieldType.Text },
                    new FormField { FieldId = "pressure", Label = "Pressure (PSI)", Type = FormFieldType.Numeric },
                    new FormField { FieldId = "active", Label = "Active", Type = FormFieldType.YesNo },
                    new FormField { FieldId = "tagUid", Label = "Tag UID", Type = FormFieldType.Text },
                ],
            },
        ],
    };

    private static byte[] BuildTextNdef(string text, string lang = "en", byte? headerOverride = null)
    {
        var langBytes = Encoding.ASCII.GetBytes(lang);
        var textBytes = Encoding.UTF8.GetBytes(text);
        var payload = new byte[1 + langBytes.Length + textBytes.Length];
        payload[0] = (byte)langBytes.Length;
        langBytes.CopyTo(payload, 1);
        textBytes.CopyTo(payload, 1 + langBytes.Length);

        return BuildRecord(tnf: 0x01, type: [(byte)'T'], payload, mb: true, me: true, headerOverride: headerOverride);
    }

    private static byte[] BuildUriNdef(byte prefixCode, string rest)
    {
        var restBytes = Encoding.UTF8.GetBytes(rest);
        var payload = new byte[1 + restBytes.Length];
        payload[0] = prefixCode;
        restBytes.CopyTo(payload, 1);
        return BuildRecord(tnf: 0x01, type: [(byte)'U'], payload, mb: true, me: true);
    }

    private static byte[] BuildRecord(
        byte tnf,
        byte[] type,
        byte[] payload,
        bool mb,
        bool me,
        bool chunked = false,
        byte? headerOverride = null)
    {
        var shortRecord = payload.Length <= 255;
        byte header = headerOverride ?? (byte)((mb ? 0x80 : 0) | (me ? 0x40 : 0) | (chunked ? 0x20 : 0) | (shortRecord ? 0x10 : 0) | tnf);

        using var ms = new MemoryStream();
        ms.WriteByte(header);
        ms.WriteByte((byte)type.Length);
        if (shortRecord && (header & 0x10) != 0)
        {
            ms.WriteByte((byte)payload.Length);
        }
        else
        {
            ms.WriteByte((byte)(payload.Length >> 24));
            ms.WriteByte((byte)(payload.Length >> 16));
            ms.WriteByte((byte)(payload.Length >> 8));
            ms.WriteByte((byte)payload.Length);
        }

        ms.Write(type);
        ms.Write(payload);
        return ms.ToArray();
    }

    // ---- Safe NDEF decoder -------------------------------------------------

    [Fact]
    public void Decoder_parses_valid_text_uri_and_uid_only_tags()
    {
        var textBytes = BuildTextNdef("HYDRANT-402");
        var decoded = NfcTagDecoder.Decode(textBytes, tagId: "04A1B2C3");

        Assert.True(decoded.Succeeded);
        Assert.Equal(NfcDecodeError.None, decoded.Error);
        Assert.Equal("HYDRANT-402", decoded.Payload!.Text);
        Assert.Equal("04A1B2C3", decoded.Payload.TagId);

        var uidOnly = NfcTagDecoder.Decode([], tagId: "04:AA:BB:CC");
        Assert.True(uidOnly.Succeeded);
        Assert.Equal("04:AA:BB:CC", uidOnly.Payload!.TagId);
        Assert.Equal("04:AA:BB:CC", uidOnly.Payload.PrimaryValue);
    }

    [Fact]
    public void Decoder_rejects_empty_oversized_and_invalid_tag_id_inputs()
    {
        var empty = NfcTagDecoder.Decode([], tagId: null);
        Assert.False(empty.Succeeded);
        Assert.Equal(NfcDecodeError.EmptyPayload, empty.Error);

        var oversized = new byte[NfcTagDecoder.MaxNdefMessageBytes + 1];
        var tooLarge = NfcTagDecoder.Decode(oversized);
        Assert.False(tooLarge.Succeeded);
        Assert.Equal(NfcDecodeError.PayloadTooLarge, tooLarge.Error);

        var badUid = NfcTagDecoder.Decode([], tagId: "04AB\nINJECT");
        Assert.False(badUid.Succeeded);
        Assert.Equal(NfcDecodeError.InvalidTagId, badUid.Error);

        var tooLongUid = NfcTagDecoder.Decode([], tagId: new string('A', NfcTagDecoder.MaxTagIdLength + 1));
        Assert.False(tooLongUid.Succeeded);
        Assert.Equal(NfcDecodeError.InvalidTagId, tooLongUid.Error);

        Assert.Throws<ArgumentOutOfRangeException>(() => NfcTagDecoder.Decode([], maxMessageBytes: 0));
    }

    [Fact]
    public void Decoder_rejects_malformed_framing_chunked_reserved_tnf_trailing_bytes_and_excess_records()
    {
        // Missing MB flag on first record
        var noMb = BuildTextNdef("A", headerOverride: 0x51); // ME|SR|WellKnown without MB
        Assert.Equal(NfcDecodeError.MalformedNdef, NfcTagDecoder.Decode(noMb).Error);

        // Missing ME flag on final record
        var noMe = BuildTextNdef("A", headerOverride: 0x91); // MB|SR|WellKnown without ME
        Assert.Equal(NfcDecodeError.MalformedNdef, NfcTagDecoder.Decode(noMe).Error);

        // Chunked record (CF flag)
        var chunked = BuildRecord(0x01, [(byte)'T'], [0x02, (byte)'e', (byte)'n', (byte)'X'], mb: true, me: true, chunked: true);
        Assert.Equal(NfcDecodeError.UnsupportedChunkedRecord, NfcTagDecoder.Decode(chunked).Error);

        // Reserved TNF (0x07)
        var reservedTnf = BuildRecord(0x07, [], [], mb: true, me: true);
        Assert.Equal(NfcDecodeError.MalformedNdef, NfcTagDecoder.Decode(reservedTnf).Error);

        // Trailing garbage after ME
        var valid = BuildTextNdef("OK");
        var trailing = valid.Concat(new byte[] { 0x00 }).ToArray();
        Assert.Equal(NfcDecodeError.MalformedNdef, NfcTagDecoder.Decode(trailing).Error);

        // Truncated payload
        var truncated = new byte[] { 0xD1, 0x01, 0x0A, (byte)'T', 0x02, (byte)'e', (byte)'n' };
        Assert.Equal(NfcDecodeError.MalformedNdef, NfcTagDecoder.Decode(truncated).Error);

        // Too many records (> MaxRecordCount)
        using var many = new MemoryStream();
        for (var i = 0; i < NfcTagDecoder.MaxRecordCount + 1; i++)
        {
            var rec = BuildRecord(0x01, [(byte)'T'], [0x00, (byte)'a'], mb: i == 0, me: i == NfcTagDecoder.MaxRecordCount);
            many.Write(rec);
        }

        Assert.Equal(NfcDecodeError.TooManyRecords, NfcTagDecoder.Decode(many.ToArray()).Error);

        // Decoded value exceeding MaxDecodedValueLength
        var hugeValue = BuildTextNdef(new string('X', NfcTagDecoder.MaxDecodedValueLength + 10));
        Assert.Equal(NfcDecodeError.ValueTooLarge, NfcTagDecoder.Decode(hugeValue).Error);
    }

    // ---- Asset tag resolution ----------------------------------------------

    [Fact]
    public void Resolver_decodes_json_uri_keyvalue_urn_plain_text_and_uid_formats()
    {
        // JSON text record
        var jsonTag = NfcTagPayload.FromText(
            """{"assetId":"HYDRANT-402","formId":"hydrant-inspection","assignmentId":"ASN-402","prefill":{"zone":"North","pressure":68.5,"active":true}}""",
            tagId: "04A1");
        Assert.True(NfcAssetTagBinder.TryResolve(jsonTag, out var jsonRes, out var err));
        Assert.Null(err);
        Assert.Equal("HYDRANT-402", jsonRes!.AssetId);
        Assert.Equal("hydrant-inspection", jsonRes.FormId);
        Assert.Equal("ASN-402", jsonRes.AssignmentId);
        Assert.Equal("North", jsonRes.PrefillValues["zone"]);
        Assert.Equal("68.5", jsonRes.PrefillValues["pressure"]);
        Assert.Equal("true", jsonRes.PrefillValues["active"]);

        // HTTPS URI with path + query parameters
        var uriTag = NfcTagDecoder.Decode(BuildUriNdef(0x04, "field.honua.io/assets/VALVE-9?form=hydrant-inspection&assignment=ASN-9&zone=East")).Payload!;
        Assert.True(NfcAssetTagBinder.TryResolve(uriTag, out var uriRes, out _));
        Assert.Equal("VALVE-9", uriRes!.AssetId);
        Assert.Equal("hydrant-inspection", uriRes.FormId);
        Assert.Equal("ASN-9", uriRes.AssignmentId);
        Assert.Equal("East", uriRes.PrefillValues["zone"]);

        // Key=value shorthand
        var kvTag = NfcTagPayload.FromText("asset=PUMP-7;form=hydrant-inspection;zone=South;pressure=55");
        Assert.True(NfcAssetTagBinder.TryResolve(kvTag, out var kvRes, out _));
        Assert.Equal("PUMP-7", kvRes!.AssetId);
        Assert.Equal("hydrant-inspection", kvRes.FormId);
        Assert.Equal("South", kvRes.PrefillValues["zone"]);

        // URN
        var urnTag = NfcTagPayload.FromUri("urn:honua:asset:SIGN-19");
        Assert.True(NfcAssetTagBinder.TryResolve(urnTag, out var urnRes, out _));
        Assert.Equal("SIGN-19", urnRes!.AssetId);

        // Plain text
        var plainTag = NfcTagPayload.FromText("TREE-88");
        Assert.True(NfcAssetTagBinder.TryResolve(plainTag, out var plainRes, out _));
        Assert.Equal("TREE-88", plainRes!.AssetId);

        // UID fallback
        var uidTag = NfcTagPayload.FromId("04DEADBEEF");
        Assert.True(NfcAssetTagBinder.TryResolve(uidTag, out var uidRes, out _));
        Assert.Equal("04DEADBEEF", uidRes!.AssetId);
    }

    [Fact]
    public void Resolver_rejects_unsafe_uri_schemes_malformed_json_and_control_characters()
    {
        Assert.False(NfcAssetTagBinder.TryResolve(NfcTagPayload.FromUri("javascript:alert(1)"), out _, out var jsErr));
        Assert.NotNull(jsErr);

        Assert.False(NfcAssetTagBinder.TryResolve(NfcTagPayload.FromUri("file:///etc/passwd"), out _, out _));
        Assert.False(NfcAssetTagBinder.TryResolve(NfcTagPayload.FromText("{not valid json"), out _, out _));
        Assert.False(NfcAssetTagBinder.TryResolve(NfcTagPayload.FromText("ASSET\0BAD"), out _, out _));
        Assert.False(NfcAssetTagBinder.TryResolve(new NfcTagPayload(null, []), out _, out _));
    }

    // ---- Form prefill & assignment lookup ----------------------------------

    [Fact]
    public void ApplyToForm_populates_explicit_bindings_prefill_values_and_asset_id_safely()
    {
        var session = FormSession.CreateForNewRecord(AssetInspectionForm(), "rec-1");
        var tag = NfcTagPayload.FromText(
            """{"assetId":"HYDRANT-402","prefill":{"zone":"North","pressure":72.5,"active":true,"unknownField":"ignored"}}""",
            tagId: "04CAFE");
        Assert.True(NfcAssetTagBinder.TryResolve(tag, out var resolution, out _));

        var result = NfcAssetTagBinder.ApplyToForm(
            resolution!,
            session,
            [
                new NfcFieldBinding("tagUid", NfcTagSource.TagId),
                new NfcFieldBinding("missingField", NfcTagSource.Primary),
            ]);

        Assert.True(result.AppliedAny);
        Assert.Equal("HYDRANT-402", session.GetValue("assetId"));
        Assert.Equal("04CAFE", session.GetValue("tagUid"));
        Assert.Equal("North", session.GetValue("zone"));
        Assert.Equal(72.5, session.GetValue("pressure"));
        Assert.Equal(true, session.GetValue("active"));
        Assert.Contains("missingField", result.SkippedFieldIds);
        Assert.Contains("unknownField", result.SkippedFieldIds);
    }

    [Fact]
    public void FindMatchingAssignment_prefers_explicit_id_and_exact_token_without_prefix_collisions()
    {
        var completed = new FieldAssignment
        {
            AssignmentId = "ASN-OLD",
            FormId = "hydrant-inspection",
            AssignedToUserId = "crew-1",
            Title = "Inspect PUMP-1",
        };
        completed.Accept();
        completed.Start("rec-old");
        completed.Complete();

        var pump10 = new FieldAssignment
        {
            AssignmentId = "ASN-10",
            FormId = "hydrant-inspection",
            AssignedToUserId = "crew-1",
            Title = "Inspect PUMP-10 at Main St",
        };

        var pump1Open = new FieldAssignment
        {
            AssignmentId = "ASN-01",
            FormId = "hydrant-inspection",
            AssignedToUserId = "crew-1",
            Title = "Quarterly check for PUMP-1",
        };

        var assignments = new[] { completed, pump10, pump1Open };

        // Exact token match prefers open assignment and never collides with PUMP-10.
        Assert.True(NfcAssetTagBinder.TryResolve(NfcTagPayload.FromText("PUMP-1"), out var resPump1, out _));
        var matched = NfcAssetTagBinder.FindMatchingAssignment(resPump1!, assignments);
        Assert.Equal("ASN-01", matched?.AssignmentId);

        // PUMP-1 against only PUMP-10 yields no false match.
        Assert.Null(NfcAssetTagBinder.FindMatchingAssignment(resPump1!, [pump10]));

        // Explicit assignmentId takes top priority.
        Assert.True(NfcAssetTagBinder.TryResolve(
            NfcTagPayload.FromUri("https://field.honua.io/assets/PUMP-1?assignment=ASN-10"),
            out var resExplicit,
            out _));
        Assert.Equal("ASN-10", NfcAssetTagBinder.FindMatchingAssignment(resExplicit!, assignments)?.AssignmentId);
    }
}
