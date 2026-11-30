// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Notifications;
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
    [InlineData("RecordRejected", "assignmentId", NotificationTarget.Inbox, null)]
    public void ValidPushResolvesThroughCoreRouter(string kind, string entityKey, NotificationTarget target, string? id)
    {
        var payload = PushNotificationPayload.Parse(new Dictionary<string, string>
        {
            ["kind"] = kind,
            ["title"] = "Field update",
            ["body"] = "Open Field for details.",
            [entityKey] = id ?? "irrelevant"
        });

        Assert.NotNull(payload);
        Assert.Equal("Field update", payload.Title);
        Assert.Equal("Open Field for details.", payload.Body);
        Assert.Equal(new NotificationAction(target, id), PushNotificationRouter.Resolve(payload));
    }

    [Theory]
    [InlineData("unknown", "Field update")]
    [InlineData("0", "Field update")]
    [InlineData("Message", " ")]
    public void InvalidPushIsDropped(string kind, string title)
    {
        Assert.Null(PushNotificationPayload.Parse(new Dictionary<string, string>
        {
            ["kind"] = kind,
            ["title"] = title
        }));
    }
}
