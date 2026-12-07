// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Forms;
using Honua.Field.Presentation.Sync;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;
using FieldPublishedSubmission = Honua.Field.Core.Forms.PublishedFormSubmission;

namespace Honua.Field.Presentation.Tests;

/// <summary>
/// Headless Presentation workflow tests exercising all six county asset and resident
/// schemas (#276 / #170) through <see cref="FormSession"/>, <see cref="FormPageViewModel"/>,
/// and <see cref="SyncCenterViewModel"/>.
/// </summary>
public sealed class CountyWorkflowsPresentationTests
{
    public static TheoryData<string, string, Dictionary<string, object?>> SixCountyWorkflows => new()
    {
        {
            "sign-inspection",
            "COUNTY-SIGN-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-SIGN-001",
                ["observation"] = "Maintenance yard stop sign faded",
                ["condition"] = "poor",
            }
        },
        {
            "stormwater-screening",
            "COUNTY-OUTFALL-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-OUTFALL-001",
                ["catch_basin"] = "COUNTY-BASIN-001",
                ["observation"] = "Turbid discharge at North channel outlet",
            }
        },
        {
            "tree-inventory",
            "COUNTY-TREE-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-TREE-001",
                ["condition"] = "poor",
                ["observation"] = "Moved canopy point to (-156.47139, 20.89115)",
            }
        },
        {
            "code-enforcement-reinspection",
            "COUNTY-PARCEL-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-PARCEL-001",
                ["condition"] = "poor",
                ["observation"] = "Scheduled follow-up confirms prior citation open",
            }
        },
        {
            "asset-condition-road",
            "COUNTY-ROAD-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-ROAD-001",
                ["condition"] = "4",
                ["observation"] = "Depot approach rated Poor (4)",
            }
        },
        {
            "resident-request-followup",
            "COUNTY-311-001",
            new Dictionary<string, object?>
            {
                ["asset_code"] = "COUNTY-ROAD-001",
                ["public_status"] = "closed",
                ["observation"] = "Private worker note: gate code verified",
            }
        },
    };

    [Theory]
    [MemberData(nameof(SixCountyWorkflows))]
    public async Task County_workflow_validates_required_fields_survives_503_retry_and_reaches_sent(
        string workflowId,
        string recordKey,
        Dictionary<string, object?> answers)
    {
        var form = BuildCountyForm(workflowId, answers.Keys);
        var session = FormSession.CreateForNewRecord(form, $"rec-{workflowId}-{recordKey}");
        var page = new FormPageViewModel(session);

        // Required answers block Submit until populated.
        Assert.False(page.CanSubmit);
        foreach (var (fieldId, value) in answers)
        {
            page.Fields.Single(f => f.FieldId == fieldId).Value = value;
        }

        Assert.True(page.CanSubmit);
        FieldRecord? submitted = null;
        page.SubmitSucceeded += (_, r) => submitted = r;
        page.SubmitCommand.Execute(null);
        Assert.NotNull(submitted);
        Assert.Equal(RecordStatus.Submitted, submitted!.Status);

        var entry = new FieldRecordEntry(submitted)
        {
            PublishedSubmission = new FieldPublishedSubmission(
                form.FormId,
                $$"""{"idempotencyKey":"{{workflowId}}-{{recordKey}}","workflow":"{{workflowId}}"}""",
                [],
                "https://county.test")
        };
        entry.MarkPending();

        var clock = new TestClock(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        var seenPayloads = new List<string>();
        var vm = new SyncCenterViewModel(
            [entry],
            (_, _) => throw new InvalidOperationException("Published workflow must not use legacy uploader."),
            puller: null,
            form: form,
            replayPublished: (pending, _) =>
            {
                seenPayloads.Add(pending.PublishedSubmission!.RequestJson);
                if (++attempts == 1)
                {
                    pending.MarkFailed("HTTP 503 transient outage", clock.GetUtcNow());
                    return Task.FromResult(false);
                }

                pending.MarkSynced($"srv-{workflowId}", clock.GetUtcNow());
                return Task.FromResult(true);
            },
            timeProvider: clock);

        // First sync fails with transient 503 -> stays pending in Outbox.
        Assert.Equal(0, await vm.SyncAsync());
        Assert.Equal(RecordBox.Outbox, entry.Box);
        Assert.True(entry.IsPendingUpload);

        // Once the retry backoff window elapses, second sync replays identical payload and reaches Sent.
        clock.Advance(FieldRecordEntry.CalculateBackoffDelay(1));
        Assert.Equal(1, await vm.SyncAsync());
        Assert.Equal(RecordBox.Sent, entry.Box);
        Assert.Equal(2, seenPayloads.Count);
        Assert.Equal(seenPayloads[0], seenPayloads[1]);
    }

    [Fact]
    public void Stormwater_form_blocks_submit_until_associated_catch_basin_is_selected()
    {
        var form = BuildCountyForm("stormwater-screening", ["asset_code", "catch_basin", "observation"]);
        var page = new FormPageViewModel(FormSession.CreateForNewRecord(form, "rec-storm-1"));

        page.Fields.Single(f => f.FieldId == "asset_code").Value = "COUNTY-OUTFALL-001";
        page.Fields.Single(f => f.FieldId == "observation").Value = "Turbid discharge";
        Assert.False(page.CanSubmit);
        Assert.True(page.Fields.Single(f => f.FieldId == "catch_basin").HasError);

        page.Fields.Single(f => f.FieldId == "catch_basin").Value = "COUNTY-BASIN-001";
        Assert.True(page.CanSubmit);
        Assert.False(page.Fields.Single(f => f.FieldId == "catch_basin").HasError);
    }

    [Fact]
    public async Task Definitive_server_rejection_parks_county_workflow_for_correction()
    {
        var form = BuildCountyForm("asset-condition-road", ["asset_code", "condition", "observation"]);
        var page = new FormPageViewModel(FormSession.CreateForNewRecord(form, "rec-road-reject"));
        page.Fields.Single(f => f.FieldId == "asset_code").Value = "COUNTY-ROAD-001";
        page.Fields.Single(f => f.FieldId == "condition").Value = "99";
        page.Fields.Single(f => f.FieldId == "observation").Value = "Invalid rating";
        page.SubmitCommand.Execute(null);

        var entry = new FieldRecordEntry(page.Record)
        {
            PublishedSubmission = new FieldPublishedSubmission(form.FormId, """{"condition":99}""", [], "https://county.test")
        };
        entry.MarkPending();

        var vm = new SyncCenterViewModel(
            [entry],
            (_, _) => throw new InvalidOperationException("Unexpected legacy upload"),
            puller: null,
            form: form,
            replayPublished: (pending, _) =>
            {
                pending.MarkSubmissionRejected("Condition rating must be between 1 and 5.");
                return Task.FromResult(false);
            });

        Assert.Equal(0, await vm.SyncAsync());
        Assert.Equal(RecordSyncState.SubmissionRejected, entry.SyncState);
        Assert.Equal(RecordBox.Outbox, entry.Box);
        Assert.Contains("between 1 and 5", entry.LastError);
    }

    private static FormDefinition BuildCountyForm(string workflowId, IEnumerable<string> requiredFields) => new()
    {
        FormId = $"county_{workflowId.Replace('-', '_')}",
        Name = $"County {workflowId}",
        Sections =
        [
            new FormSection
            {
                SectionId = "county",
                Label = "County Observation",
                Fields = requiredFields.Select(id => new FormField
                {
                    FieldId = id,
                    Label = id,
                    Type = FormFieldType.Text,
                    Required = true,
                }).ToList(),
            },
        ],
    };

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
