// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Notifications;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Records;
using Honua.Field.Presentation;

namespace Honua.Field.Presentation.Tests.Notifications;

public sealed class PushNotificationPayloadTests
{
    [Theory]
    [InlineData("NewAssignment", "assignmentId", NotificationTarget.Assignment, "a/1")]
    [InlineData("AssignmentUpdated", "assignmentId", NotificationTarget.Assignment, "a/1")]
    [InlineData("RecordRejected", "recordId", NotificationTarget.Record, "r/1")]
    [InlineData("SyncCompleted", "recordId", NotificationTarget.SyncCenter, null)]
    [InlineData("Message", "assignmentId", NotificationTarget.Inbox, null)]
    [InlineData("NewAssignment", "recordId", NotificationTarget.Inbox, null)]
    public void ValidPushResolvesThroughCoreRouter(string kind, string entityKey, NotificationTarget target, string? id)
    {
        var payload = PushNotificationPayload.Parse(new Dictionary<string, string>
        {
            ["kind"] = kind,
            ["accountId"] = "pilot-a",
            ["serverBaseUrl"] = "https://pilot.example.test/",
            ["title"] = "Sensitive sender text",
            ["body"] = "Another person’s record details.",
            [entityKey] = id ?? "irrelevant"
        });

        Assert.NotNull(payload);
        Assert.Equal("pilot-a", payload.AccountId);
        Assert.Equal("https://pilot.example.test/", payload.ServerBaseUrl);
        Assert.Equal("Honua Field", payload.Notification.Title);
        Assert.Equal("Open Field to view an update.", payload.Notification.Body);
        Assert.Equal(new NotificationAction(target, id), PushNotificationRouter.Resolve(payload.Notification));
    }

    [Theory]
    [InlineData("unknown", "pilot-a")]
    [InlineData("0", "pilot-a")]
    [InlineData("Message", " ")]
    [InlineData("Message", null)]
    [InlineData("RecordRejected", "pilot-a")]
    public void InvalidPushIsDropped(string kind, string? accountId)
    {
        var data = new Dictionary<string, string> { ["kind"] = kind, ["serverBaseUrl"] = "https://pilot.example.test/" };
        if (accountId is not null)
        {
            data["accountId"] = accountId;
        }

        Assert.Null(PushNotificationPayload.Parse(data));
    }

    [Theory]
    [InlineData("https://pilot.example.test/field", true)]
    [InlineData("https://pilot.example.test/", false)]
    [InlineData("https://other.example.test/field", false)]
    [InlineData("field", false)]
    public void ServerMustMatchConfiguredEndpoint(string server, bool expected)
    {
        Assert.Equal(expected, PushNotificationPayload.IsForServer(server, new Uri("https://pilot.example.test/field")));
    }

    [Fact]
    public void CurrentAccountMustMatchAndBeUnexpired()
    {
        var now = new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
        var session = new AuthSession { UserId = "typed-alias", VerifiedAccountId = "pilot-a", AccessToken = "test-token", ExpiresAtUtc = now.AddMinutes(1) };

        Assert.True(PushNotificationPayload.IsForAccount("pilot-a", session, now));
        Assert.False(PushNotificationPayload.IsForAccount("pilot-a", null, now));
        Assert.False(PushNotificationPayload.IsForAccount("pilot-a", session with { VerifiedAccountId = "pilot-b" }, now));
        Assert.False(PushNotificationPayload.IsForAccount("PILOT-A", session, now));
        Assert.False(PushNotificationPayload.IsForAccount("typed-alias", session, now));
        Assert.False(PushNotificationPayload.IsForAccount("pilot-a", session with { UserId = "pilot-a", VerifiedAccountId = null }, now));
        Assert.False(PushNotificationPayload.IsForAccount("pilot-a", session, session.ExpiresAtUtc));
    }

    [Theory]
    [InlineData("pilot-a", true)]
    [InlineData("pilot-b", false)]
    [InlineData(null, false)]
    public void OnlyVerifiedOrdinaryCaptureCanOpenFromPush(string? storedOwner, bool canOpen)
    {
        var target = new GeoServicesTarget("https://pilot.example.test/", "inspections", 1);
        const string replayPrincipal = "account:original-alias";
        var entry = new FieldRecordEntry(new FieldRecord { FormId = "form", RecordId = "record" })
        {
            OrdinaryReplayScope = new(target, replayPrincipal) { NotificationAccountId = storedOwner }
        };

        Assert.Equal(canOpen, PushNotificationPayload.CanOpenRecord(entry, "pilot-a", replayPrincipal, target, null));
        Assert.False(PushNotificationPayload.CanOpenRecord(entry, "pilot-a", null, target, null));
        Assert.False(PushNotificationPayload.CanOpenRecord(entry, "pilot-a", "account:other", target, null));
        var otherTarget = new GeoServicesTarget("https://other.example.test/", "inspections", 1);
        Assert.False(PushNotificationPayload.CanOpenRecord(entry, "pilot-a", replayPrincipal, otherTarget, null));
    }
}
