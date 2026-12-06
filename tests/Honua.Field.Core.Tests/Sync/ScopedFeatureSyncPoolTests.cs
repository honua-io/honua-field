// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Tests.Sync;

public sealed class ScopedFeatureSyncPoolTests
{
    private static AuthSession Session(string userId, string token = "tok-1") => new()
    {
        UserId = userId,
        AccessToken = token,
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
    };

    private static ScopedFeatureSyncChannel CreateChannel(HttpMessageHandler inner, Uri baseAddress, out HttpClient http)
    {
        var client = new HttpClient(OrdinaryReplayRequest.BindAmbient(inner))
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(15),
        };
        http = client;
        var sync = new GeoServicesFeatureSync(
            client,
            grpcHttp: client,
            nativeOnly: true,
            useAmbientNativeReplay: true);
        return new ScopedFeatureSyncChannel(sync, client);
    }

    [Fact]
    public void Reuses_sync_and_grpc_channel_for_same_principal_and_origin()
    {
        var sessions = new AuthSessionStore();
        sessions.Set(Session("worker-1"));
        var principal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        var origin = new Uri("https://field.example/");
        var created = 0;

        using var pool = new ScopedFeatureSyncPool(sessions, () =>
        {
            created++;
            return CreateChannel(new StubHandler(), origin, out _);
        });

        GeoServicesFeatureSync firstSync;
        Grpc.Net.Client.GrpcChannel firstChannel;
        using (var lease1 = pool.Acquire(new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => true)))
        {
            firstSync = lease1.Sync;
            firstChannel = lease1.Sync.GetOrCreateNativeChannel(origin);
        }

        using (var lease2 = pool.Acquire(new OrdinaryReplayRequest(principal, "HTTPS://FIELD.EXAMPLE/", () => true)))
        {
            Assert.Same(firstSync, lease2.Sync);
            Assert.Same(firstChannel, lease2.Sync.GetOrCreateNativeChannel(origin));
            Assert.Equal(1, lease2.Sync.NativeChannelCreations);
        }

        Assert.Equal(1, created);
        Assert.Equal(1, pool.CachedScopeCount);
    }

    [Fact]
    public async Task Ambient_replay_isolates_per_operation_guards_and_fails_closed_outside_scope()
    {
        var sessions = new AuthSessionStore();
        sessions.Set(Session("worker-1"));
        var principal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        var origin = new Uri("https://field.example/");
        var capturedRequests = new List<OrdinaryReplayRequest>();
        var inner = new AuthHeaderHandler(sessions)
        {
            InnerHandler = new StubHandler(req =>
            {
                Assert.True(req.Options.TryGetValue(OrdinaryReplayRequest.Option, out var replay));
                lock (capturedRequests)
                {
                    capturedRequests.Add(replay!);
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
        };

        var http = new HttpClient(OrdinaryReplayRequest.BindAmbient(inner)) { BaseAddress = origin };
        using var sync = new GeoServicesFeatureSync(http, grpcHttp: http, nativeOnly: true, useAmbientNativeReplay: true);
        using var channel = new ScopedFeatureSyncChannel(sync, http);

        // Sending without an active ambient scope must fail closed.
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(new Uri(origin, "rest/test")));

        var allowed = new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => true);
        var blocked = new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => false);

        using (OrdinaryReplayRequest.EnterAmbient(allowed))
        {
            var response = await http.GetAsync(new Uri(origin, "rest/ok"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(allowed.WasBlocked);
        }

        using (OrdinaryReplayRequest.EnterAmbient(blocked))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(new Uri(origin, "rest/blocked")));
            Assert.True(blocked.WasBlocked);
        }

        // Previous operation's blocked state never leaks into subsequent operations on the same client.
        var third = new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => true);
        using (OrdinaryReplayRequest.EnterAmbient(third))
        {
            var response = await http.GetAsync(new Uri(origin, "rest/ok2"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(third.WasBlocked);
        }

        Assert.Equal([allowed, third], capturedRequests);
    }

    [Fact]
    public void Session_switch_and_sign_out_evict_and_dispose_stale_channels_while_token_refresh_retains_them()
    {
        var sessions = new AuthSessionStore();
        sessions.Set(Session("worker-1", "token-v1"));
        var principal1 = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        var origin = new Uri("https://field.example/");
        var channels = new List<ScopedFeatureSyncChannel>();

        using var pool = new ScopedFeatureSyncPool(sessions, () =>
        {
            var ch = CreateChannel(new StubHandler(), origin, out _);
            channels.Add(ch);
            return ch;
        });

        using (pool.Acquire(new OrdinaryReplayRequest(principal1, origin.AbsoluteUri, () => true)))
        {
        }

        Assert.Single(channels);
        Assert.False(channels[0].IsDisposed);

        // Token refresh for the SAME user keeps the cached channel alive.
        sessions.Set(Session("worker-1", "token-v2"));
        Assert.Equal(1, pool.CachedScopeCount);
        Assert.False(channels[0].IsDisposed);

        // Switching to a different user evicts and immediately disposes the idle channel.
        sessions.Set(Session("worker-2", "token-w2"));
        Assert.Equal(0, pool.CachedScopeCount);
        Assert.True(channels[0].IsDisposed);

        var principal2 = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        using (pool.Acquire(new OrdinaryReplayRequest(principal2, origin.AbsoluteUri, () => true)))
        {
        }

        Assert.Equal(2, channels.Count);
        Assert.False(channels[1].IsDisposed);

        // Sign-out evicts and disposes all channels.
        sessions.Set(null);
        Assert.Equal(0, pool.CachedScopeCount);
        Assert.True(channels[1].IsDisposed);
    }

    [Fact]
    public void Evicted_or_disposed_channel_waits_for_active_lease_before_disposing()
    {
        var sessions = new AuthSessionStore();
        sessions.Set(Session("worker-1"));
        var principal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        var origin = new Uri("https://field.example/");
        ScopedFeatureSyncChannel? created = null;

        var pool = new ScopedFeatureSyncPool(sessions, () =>
        {
            created = CreateChannel(new StubHandler(), origin, out _);
            return created;
        }, maxCachedScopes: 1);

        var activeLease = pool.Acquire(new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => true));
        Assert.NotNull(created);
        Assert.False(created!.IsDisposed);

        // Sign-out evicts from the pool, but active lease keeps channel alive until lease completes.
        sessions.Set(null);
        Assert.Equal(0, pool.CachedScopeCount);
        Assert.False(created.IsDisposed);

        activeLease.Dispose();
        Assert.True(created.IsDisposed);

        pool.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            pool.Acquire(new OrdinaryReplayRequest(principal, origin.AbsoluteUri, () => true)));
    }

    [Fact]
    public void Enforces_max_cached_scopes_by_evicting_least_recently_used()
    {
        var sessions = new AuthSessionStore();
        sessions.Set(Session("worker-1"));
        var principal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)!;
        var channels = new List<ScopedFeatureSyncChannel>();

        using var pool = new ScopedFeatureSyncPool(sessions, () =>
        {
            var ch = CreateChannel(new StubHandler(), new Uri("https://field.example/"), out _);
            channels.Add(ch);
            return ch;
        }, maxCachedScopes: 2);

        using (pool.Acquire(new OrdinaryReplayRequest(principal, "https://a.example/", () => true))) { }
        using (pool.Acquire(new OrdinaryReplayRequest(principal, "https://b.example/", () => true))) { }
        // Touch A so B becomes least recently used.
        using (pool.Acquire(new OrdinaryReplayRequest(principal, "https://a.example/", () => true))) { }
        // Adding C evicts B (channels[1]).
        using (pool.Acquire(new OrdinaryReplayRequest(principal, "https://c.example/", () => true))) { }

        Assert.Equal(2, pool.CachedScopeCount);
        Assert.Equal(3, channels.Count);
        Assert.False(channels[0].IsDisposed);
        Assert.True(channels[1].IsDisposed);
        Assert.False(channels[2].IsDisposed);

        pool.InvalidateAll();
        Assert.Equal(0, pool.CachedScopeCount);
        Assert.True(channels[0].IsDisposed);
        Assert.True(channels[2].IsDisposed);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK));
    }
}
