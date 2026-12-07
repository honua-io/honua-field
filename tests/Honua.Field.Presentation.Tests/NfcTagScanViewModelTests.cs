// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Honua.Field.Core.Assignments;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Sensors.Nfc;
using Honua.Field.Presentation.Platform;
using Honua.Field.Presentation.Sensors;
using Honua.Sdk.Field.Forms;

namespace Honua.Field.Presentation.Tests;

public sealed class NfcTagScanViewModelTests
{
    private static FormDefinition Form() => new()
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
                    new FormField { FieldId = "pressure", Label = "Pressure", Type = FormFieldType.Numeric },
                ],
            },
        ],
    };

    private static byte[] BuildTextNdef(string text)
    {
        var textBytes = Encoding.UTF8.GetBytes(text);
        var payload = new byte[3 + textBytes.Length];
        payload[0] = 2; // UTF-8, lang len 2
        payload[1] = (byte)'e';
        payload[2] = (byte)'n';
        textBytes.CopyTo(payload, 3);

        var record = new byte[4 + payload.Length];
        record[0] = 0xD1; // MB | ME | SR | Well-Known
        record[1] = 1;
        record[2] = (byte)payload.Length;
        record[3] = (byte)'T';
        payload.CopyTo(record, 4);
        return record;
    }

    [Fact]
    public async Task Unsupported_reader_reports_unavailable_without_throwing()
    {
        var vm = new NfcTagScanViewModel(UnsupportedNfcTagReader.Instance);
        Assert.False(vm.IsSupported);
        Assert.Null(await UnsupportedNfcTagReader.Instance.ReadTagAsync());

        var outcome = await vm.ScanAsync();
        Assert.False(outcome.Succeeded);
        Assert.False(outcome.Cancelled);
        Assert.NotNull(vm.LastError);
        Assert.True(vm.ClearCommand.CanExecute(null));

        vm.ClearCommand.Execute(null);
        Assert.Null(vm.LastError);
        Assert.Null(vm.StatusMessage);
        Assert.False(vm.ClearCommand.CanExecute(null));
    }

    [Fact]
    public async Task ScanAsync_decodes_tag_prefills_form_and_matches_assignment()
    {
        var ndef = BuildTextNdef("""{"assetId":"HYDRANT-42","formId":"hydrant-inspection","prefill":{"zone":"West","pressure":64}}""");
        var reader = new FakeNfcReader(_ => Task.FromResult<NfcRawTagRead?>(new NfcRawTagRead(ndef, "04A1B2C3")));
        var vm = new NfcTagScanViewModel(reader);

        var session = FormSession.CreateForNewRecord(Form(), "rec-1");
        var assignment = new FieldAssignment
        {
            AssignmentId = "ASN-42",
            FormId = "hydrant-inspection",
            AssignedToUserId = "crew-1",
            Title = "Inspect HYDRANT-42",
        };

        var outcome = await vm.ScanAsync(session, assignments: [assignment]);

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.Cancelled);
        Assert.False(vm.IsScanning);
        Assert.Equal("HYDRANT-42", vm.ResolvedAssetId);
        Assert.Equal("hydrant-inspection", vm.ResolvedFormId);
        Assert.Equal("ASN-42", vm.MatchedAssignment?.AssignmentId);
        Assert.Equal("HYDRANT-42", session.GetValue("assetId"));
        Assert.Equal("West", session.GetValue("zone"));
        Assert.Equal(64d, session.GetValue("pressure"));
        Assert.Equal(3, vm.LastAppliedFieldIds.Count);
        Assert.Contains("HYDRANT-42", vm.StatusMessage);
        Assert.Null(vm.LastError);
    }

    [Fact]
    public async Task ScanAsync_handles_null_cancellation_io_error_and_malformed_ndef()
    {
        // Null tag read
        var nullVm = new NfcTagScanViewModel(new FakeNfcReader(_ => Task.FromResult<NfcRawTagRead?>(null)));
        var none = await nullVm.ScanAsync();
        Assert.False(none.Succeeded);
        Assert.False(none.Cancelled);

        // Cancelled scan
        var cancelVm = new NfcTagScanViewModel(new FakeNfcReader(ct => Task.FromCanceled<NfcRawTagRead?>(ct)));
        var cancelled = await cancelVm.ScanAsync(cancellationToken: new CancellationToken(canceled: true));
        Assert.False(cancelled.Succeeded);
        Assert.True(cancelled.Cancelled);

        // Reader IO error
        var ioVm = new NfcTagScanViewModel(new FakeNfcReader(_ => Task.FromException<NfcRawTagRead?>(new IOException("Tag lost"))));
        var failed = await ioVm.ScanAsync();
        Assert.False(failed.Succeeded);
        Assert.Equal("Tag lost", ioVm.LastError);

        // Malformed NDEF rejection via ProcessRawTag
        var malformed = nullVm.ProcessRawTag([0xD1, 0x01, 0x10, (byte)'T']);
        Assert.False(malformed.Succeeded);
        Assert.NotNull(nullVm.LastError);

        // Oversized payload rejection
        var oversized = nullVm.ProcessRawTag(new byte[NfcTagDecoder.MaxNdefMessageBytes + 1]);
        Assert.False(oversized.Succeeded);
        Assert.Contains("safety limit", nullVm.LastError, StringComparison.OrdinalIgnoreCase);

        // UID-only fallback succeeds
        var uidOnly = nullVm.ProcessRawTag([], tagId: "04AABBCC");
        Assert.True(uidOnly.Succeeded);
        Assert.Equal("04AABBCC", nullVm.ResolvedAssetId);
    }

    private sealed class FakeNfcReader(Func<CancellationToken, Task<NfcRawTagRead?>> readAsync) : INfcTagReader
    {
        public bool IsSupported => true;

        public Task<NfcRawTagRead?> ReadTagAsync(CancellationToken cancellationToken = default)
            => readAsync(cancellationToken);
    }
}
