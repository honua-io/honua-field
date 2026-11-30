// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_ANDROID_FCM
using Firebase.Messaging;

namespace Honua.Field.App;

internal static class PushRegistration
{
    internal static async Task<string> GetTokenAsync()
    {
        var listener = new TokenListener();
        FirebaseMessaging.Instance.GetToken().AddOnCompleteListener(listener);
        return await listener.Completion.Task;
    }

    private sealed class TokenListener : Java.Lang.Object, global::Android.Gms.Tasks.IOnCompleteListener
    {
        internal TaskCompletionSource<string> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnComplete(global::Android.Gms.Tasks.Task task)
        {
            if (task.IsSuccessful && task.Result?.ToString() is { Length: > 0 } token)
            {
                Completion.TrySetResult(token);
            }
            else
            {
                Completion.TrySetException(new InvalidOperationException("Firebase registration failed."));
            }
        }
    }
}
#endif
