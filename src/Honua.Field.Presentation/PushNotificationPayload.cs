// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Notifications;

namespace Honua.Field.Presentation;

/// <summary>Decodes the data fields used by Field push senders.</summary>
public static class PushNotificationPayload
{
    /// <summary>Decodes a message, or returns null for an unrecognized or incomplete payload.</summary>
    public static PushNotification? Parse(IDictionary<string, string> data)
    {
        var kind = data.GetValueOrDefault("kind") switch
        {
            "NewAssignment" => PushNotificationKind.NewAssignment,
            "AssignmentUpdated" => PushNotificationKind.AssignmentUpdated,
            "RecordRejected" => PushNotificationKind.RecordRejected,
            "SyncCompleted" => PushNotificationKind.SyncCompleted,
            "Message" => PushNotificationKind.Message,
            _ => (PushNotificationKind?)null,
        };
        var title = data.GetValueOrDefault("title");
        if (kind is null || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return new PushNotification
        {
            Kind = kind.Value,
            Title = title,
            Body = data.GetValueOrDefault("body"),
            AssignmentId = data.GetValueOrDefault("assignmentId"),
            RecordId = data.GetValueOrDefault("recordId")
        };
    }

    private static string? GetValueOrDefault(this IDictionary<string, string> data, string key) =>
        data.TryGetValue(key, out var value) ? value : null;
}
