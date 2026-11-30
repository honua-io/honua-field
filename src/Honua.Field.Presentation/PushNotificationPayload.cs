// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Notifications;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;

namespace Honua.Field.Presentation;

/// <summary>Decodes the data fields used by Field push senders.</summary>
public sealed record PushNotificationPayload(string AccountId, PushNotification Notification)
{
    /// <summary>Decodes a message, or returns null for an unrecognized or incomplete payload.</summary>
    public static PushNotificationPayload? Parse(IDictionary<string, string> data)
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
        var accountId = data.GetValueOrDefault("accountId");
        if (kind is null || string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }

        return new PushNotificationPayload(accountId, new PushNotification
        {
            Kind = kind.Value,
            Title = "Honua Field",
            Body = "Open Field to view an update.",
            AssignmentId = data.GetValueOrDefault("assignmentId"),
            RecordId = data.GetValueOrDefault("recordId")
        });
    }

    /// <summary>Checks whether the intended account has a live session.</summary>
    public static bool IsForAccount(string accountId, AuthSession? session, DateTimeOffset now) =>
        session is not null && !session.IsExpired(now) && StringComparer.Ordinal.Equals(accountId, session.UserId);

    /// <summary>Checks whether a record can be opened without falling back to a legacy or anonymous owner.</summary>
    public static bool CanOpenRecord(FieldRecordEntry entry, string? principal, Uri baseUri,
        GeoServicesTarget target, string? nativeBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(principal))
        {
            return false;
        }

        if (entry.PublishedSubmission is { } submission)
        {
            return MatchesPublishedOwner(submission.ReplayPrincipal, submission.ServerBaseUrl);
        }

        if (entry.PublishedDraft is { } draft)
        {
            return MatchesPublishedOwner(draft.ReplayPrincipal, draft.ServerBaseUrl);
        }

        return entry.OrdinaryReplayScope is { } scope && scope.Matches(target, principal, nativeBaseUrl);

        bool MatchesPublishedOwner(string? owner, string? server) =>
            StringComparer.Ordinal.Equals(principal, owner) &&
            Uri.TryCreate(server, UriKind.Absolute, out var original) && original == baseUri;
    }

    private static string? GetValueOrDefault(this IDictionary<string, string> data, string key) =>
        data.TryGetValue(key, out var value) ? value : null;
}
