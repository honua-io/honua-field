# Android push pilot

Register the existing Android package `io.honua.collect` in the pilot Firebase project. Download its Android client configuration, `google-services.json`, and keep it outside the checkout. Leave `FieldFirebaseConfig` unset to build Field without Firebase.

```sh
dotnet build src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android \
  -p:FieldFirebaseConfig=/absolute/path/to/google-services.json
```

Use a phone with Google Play services. Sign in to the pilot account. A previous unscoped sign-in or a session saved for a different server requires signing in again. Open **Account**, and tap **Share push registration token**. Allow notifications when Android asks. Transfer the token and the intended account mapping to the pilot operator through the approved private channel via the Android share sheet (Field does not write the registration token to the system clipboard). Use the case-sensitive canonical account identifier included in the share payload. Field gets it from the bearer-authenticated Honua session endpoint at `GET api/v1/auth/session` relative to the configured deployment. Use its `personalActorId` for the recipient. Push requires an individual account identified by the server. A server without a verified profile can still accept ordinary sign-ins, while push enrollment and delivery require a verified account. The token identifies the installation and can change. Share it again after reinstalling or clearing app data, and remove it from the sender's recipient list at the end of the pilot. Field has no automatic enrollment or token rotation service. Restrict Firebase sender access and keep its credentials on the sender.

Field currently calls this endpoint through a local adapter. The SDK migration is tracked in [honua-sdk-dotnet#618](https://github.com/honua-io/honua-sdk-dotnet/issues/618).

## Message contract

Use FCM HTTP v1 to send a data-only message to the pilot token. Omit the FCM `notification` block so Android does not display a notification before Field checks the active account. Each `data` value is a string. `accountId`, `serverBaseUrl`, and `kind` are required. Use the exact configured Field server URL, including any path. Field supplies generic notification text and discards messages for a different server or a different, unverified, expired, or missing session.

| `kind` | Entity field | Opens |
| --- | --- | --- |
| `NewAssignment` | | Inbox |
| `AssignmentUpdated` | | Inbox |
| `RecordRejected` | `recordId` required for navigation | Read-only local edit history for an owned record on the current server |
| `SyncCompleted` | | Sync |
| `Message` | | Inbox |

Inbox currently displays bundled demo assignments. A push does not fetch or select an assignment or modify workflow state. Field rechecks the session on tap. If a rejected record is absent, lacks verified ownership, or belongs to another account or server, Field skips navigation. Create ordinary pilot records after a verified sign-in. The rejection route requires an ordinary record whose capture metadata identifies that verified account. Published inspections and earlier captures continue to use their existing queue and sync behavior.

```json
{
  "message": {
    "token": "<pilot registration token>",
    "data": {
      "accountId": "<Field account identifier>",
      "serverBaseUrl": "https://field.example.org/",
      "kind": "SyncCompleted"
    }
  }
}
```

Set the Android message TTL to the event's useful delivery window. Use elevated priority only for time-sensitive, user-visible events. Android battery policy or notification settings can delay or suppress delivery. Relaunch Field after force-stopping it before testing.

## Verify on a device

1. Install the configured build and enroll a pilot device as above.
2. Send a sync event to the signed-in account with Field open. Confirm Field shows a generic notification and opens Sync on tap.
3. Repeat in the background and after removing Field from Recents. Confirm each tap opens Sync.
4. Send a message and an assignment event. Confirm both open Inbox. Send a rejection referencing an owned local record and confirm it opens read-only history. Repeat with absent, ownerless, and other-account records and confirm no navigation.
5. While signed in as account A, send an event for account B and confirm no notification appears. Leave an account A notification pending, switch to B, and confirm tapping it reveals no account A details. While viewing account A history opened via a push, switch accounts and confirm the previous history disappears.
6. Disable notifications and confirm new pushes do not produce system notifications. Re-enable notifications from Android settings.

CI uses synthetic configuration to compile the Firebase-enabled APK. Live delivery requires a real Firebase project, an authorized sender, and an enrolled Play Services device. [Android FCM receive behavior](https://firebase.google.com/docs/cloud-messaging/android/receive-messages) · [HTTP v1 send requests](https://firebase.google.com/docs/cloud-messaging/send/v1-api)
