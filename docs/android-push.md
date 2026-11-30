# Android push pilot

Build Field with the Android client configuration for the Firebase project that will send pilot messages. Register the existing Android package `io.honua.collect` in that project, download its `google-services.json`, and keep it outside the checkout. Leave `FieldFirebaseConfig` unset to build Field without Firebase.

```sh
dotnet build src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android \
  -p:FieldFirebaseConfig=/absolute/path/to/google-services.json
```

Use a phone with Google Play services. In Field, open **Account** and tap **Copy push registration token**. Allow notifications when Android asks. Transfer the copied token to the pilot operator over the approved private channel. The token identifies this installation. Keep the test device and token dedicated to the pilot, copy the current token again after reinstalling or clearing app data, and remove it from the operator's recipient list when the pilot ends. Field has no account-based token registration service. Restrict Firebase project sender access and keep service-account credentials on the sender.

## Message contract

Use FCM HTTP v1 to send a **data-only** message to the pilot device token. Each value in `data` is a string. Use a short, generic title and body suitable for a notification. Keep sensitive record data inside Field.

| `kind` | Optional entity field | Opens |
| --- | --- | --- |
| `NewAssignment` | `assignmentId` | Inbox, scrolling to a matching assignment when available |
| `AssignmentUpdated` | `assignmentId` | Inbox, scrolling to a matching assignment when available |
| `RecordRejected` | `recordId` | Locally available record history, or Records if the ID is absent locally |
| `SyncCompleted` | | Sync |
| `Message` | | Inbox |

`kind` and `title` are required. `body` is optional. A missing or blank ID on an assignment or record event routes to Inbox. Field's demo Inbox only contains bundled assignments. Delivery does not fetch an assignment or change any workflow state.

```json
{
  "message": {
    "token": "<pilot registration token>",
    "data": {
      "kind": "SyncCompleted",
      "title": "Field sync complete",
      "body": "Open Field to see sync status."
    }
  }
}
```

Use elevated Android priority only for time-sensitive, user-visible events. Messages can be delayed by Android battery policy or disabled by notification settings. Relaunch the app after force-stopping it before testing delivery.

## Verify on a device

1. Build and install with the real pilot configuration. Open Field and register the test device as above.
2. Send a sync event with Field open. Confirm Field posts a notification and opens Sync on tap.
3. Repeat with Field in the background and after removing it from Recents. Confirm taps still open Sync.
4. Send a message, an assignment event with a locally known ID, and a record-rejection event with a locally known ID. Verify Inbox, the matching assignment row, and record history respectively.
5. Disable notifications and confirm new messages do not produce system notifications. Re-enable them from Android settings.

CI uses synthetic project metadata to build the Firebase-enabled APK. An operator with a real Firebase project, target device, and sender authorization must complete the delivery check. See [Android FCM receive behavior](https://firebase.google.com/docs/cloud-messaging/android/receive-messages) and [HTTP v1 send requests](https://firebase.google.com/docs/cloud-messaging/send/v1-api).
