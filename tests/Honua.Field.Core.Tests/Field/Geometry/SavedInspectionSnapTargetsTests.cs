// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Field.Geometry;

public class SavedInspectionSnapTargetsTests
{
    private static readonly Uri Server = new("https://example.test/workspace/");
    private const string Form = "inspection";
    private const string Principal = "account:owner";

    [Fact]
    public void Selects_only_saved_valid_points_in_the_active_scope_and_excludes_the_current_record()
    {
        var valid = new FieldGeoPoint(21.31, -157.81);
        var entries = new[]
        {
            Entry("eligible", valid),
            Entry("current", new(21, -157)),
            Entry("assigned", valid, assignedTo: "operator"),
            Entry("different-form", valid, form: "different"),
            Entry("different-server", valid, server: "https://example.test/other/"),
            Entry("different-account", valid, principal: "account:somebody"),
            Entry("missing-account", valid, principal: null),
            Entry("missing-submission", valid, hasSubmission: false),
            Entry("missing-point", null),
            Entry("draft", valid, status: RecordStatus.Draft),
            Entry("deleted", valid, status: RecordStatus.Deleted),
            Entry("clipped-latitude", new(89, 0)),
            Entry("invalid-longitude", new(0, 181)),
            Entry("nonfinite-coordinate", new(double.NaN, 0)),
        };

        var targets = SavedInspectionSnapTargets.Select(entries, Server, Form, Principal, "current");

        Assert.Equal(valid, Assert.Single(Assert.Single(targets).Vertices));
        Assert.Empty(SavedInspectionSnapTargets.Select(entries, Server, Form, null));
    }

    [Fact]
    public async Task Selects_a_locally_submitted_inspection_after_the_offline_store_reopens()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = Path.Combine(directory.FullName, "records.sqlite");
            var saved = Entry("saved", new(21.31, -157.81));
            var original = new RecordBook(await MobileRecordStore.OpenEncryptedAsync(database, "snap-test-key"));
            await original.AddSubmittedAsync(saved.Record, saved.PublishedSubmission);

            var reopened = new RecordBook(await MobileRecordStore.OpenEncryptedAsync(database, "snap-test-key"));
            await reopened.InitializeAsync();

            var target = Assert.Single(SavedInspectionSnapTargets.Select(reopened.All, Server, Form, Principal));
            Assert.Equal(saved.Record.Location, Assert.Single(target.Vertices));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static FieldRecordEntry Entry(string id, FieldGeoPoint? point, string? assignedTo = null, string form = Form,
        string? server = null, string? principal = Principal, bool hasSubmission = true,
        RecordStatus status = RecordStatus.Submitted) =>
        new(new FieldRecord
        {
            RecordId = id,
            FormId = form,
            AssignedUserId = assignedTo,
            Status = status,
            Location = point,
        })
        {
            PublishedSubmission = hasSubmission
                ? new PublishedFormSubmission(form, """{"idempotencyKey":"test-submission"}""", [], server ?? Server.AbsoluteUri) { ReplayPrincipal = principal }
                : null,
        };
}
