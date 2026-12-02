// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;

namespace Honua.Field.Core.Tests.Enterprise;

public class AuthSessionSerializerTests
{
    private static AuthSession Sample() => new()
    {
        UserId = "u1",
        DisplayName = "User One",
        VerifiedReplicaActorId = "server-worker",
        VerifiedReplicaDeployment = "https://server.example/tenant/",
        AccessToken = "access-123",
        RefreshToken = "refresh-456",
        ExpiresAtUtc = new DateTimeOffset(2026, 6, 14, 12, 0, 0, TimeSpan.Zero),
        Scopes = new HashSet<string> { "collect.sync", "collect.capture" },
    };

    [Fact]
    public void Round_trips_all_fields()
    {
        var original = Sample();

        var restored = AuthSessionSerializer.TryDeserialize(AuthSessionSerializer.Serialize(original));

        Assert.NotNull(restored);
        Assert.Equal(original.UserId, restored!.UserId);
        Assert.Equal(original.DisplayName, restored.DisplayName);
        Assert.Equal(original.VerifiedReplicaActorId, restored.VerifiedReplicaActorId);
        Assert.Equal(original.VerifiedReplicaDeployment, restored.VerifiedReplicaDeployment);
        Assert.Equal(original.AccessToken, restored.AccessToken);
        Assert.Equal(original.RefreshToken, restored.RefreshToken);
        Assert.Equal(original.ExpiresAtUtc, restored.ExpiresAtUtc);
        Assert.True(restored.Scopes.SetEquals(original.Scopes));
    }

    [Fact]
    public void Old_push_proof_does_not_replace_native_actor_or_discard_assigned_work_scope()
    {
        var original = Sample() with
        {
            VerifiedAccountId = "pilot-actor",
            AssignedWorkActorId = "assigned-worker",
            AssignedWorkOwnerId = "personal-owner",
            AssignedWorkServer = "https://field.example",
        };

        var json = AuthSessionSerializer.Serialize(original);
        Assert.Equal("pilot-actor", AuthSessionSerializer.TryDeserialize(json)?.VerifiedAccountId);

        var restored = AuthSessionSerializer.TryDeserialize(json.Replace(
            "\"verifiedActor\"", "\"verifiedAccount\"", StringComparison.Ordinal));

        Assert.NotNull(restored);
        Assert.Null(restored.VerifiedAccountId);
        Assert.Equal(original.AssignedWorkActorId, restored.AssignedWorkActorId);
        Assert.Equal(original.AssignedWorkOwnerId, restored.AssignedWorkOwnerId);
        Assert.Equal(original.AssignedWorkServer, restored.AssignedWorkServer);
        Assert.Equal(original.UserId, restored.UserId);
    }

    [Fact]
    public void Round_trips_a_minimal_session_without_optional_fields()
    {
        var minimal = new AuthSession
        {
            UserId = "u2",
            AccessToken = "at",
            ExpiresAtUtc = new DateTimeOffset(2026, 6, 14, 12, 0, 0, TimeSpan.Zero),
        };

        var restored = AuthSessionSerializer.TryDeserialize(AuthSessionSerializer.Serialize(minimal));

        Assert.NotNull(restored);
        Assert.Null(restored!.DisplayName);
        Assert.Null(restored.VerifiedReplicaActorId);
        Assert.Null(restored.VerifiedReplicaDeployment);
        Assert.Null(restored.RefreshToken);
        Assert.False(restored.CanRefresh);
        Assert.Empty(restored.Scopes);
    }

    [Fact]
    public void Serialize_null_throws()
    {
        Assert.Throws<ArgumentNullException>(() => AuthSessionSerializer.Serialize(null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{")]
    public void TryDeserialize_returns_null_for_blank_or_garbage(string? json)
    {
        Assert.Null(AuthSessionSerializer.TryDeserialize(json));
    }

    [Theory]
    [InlineData("{\"name\":\"x\"}")] // no uid / at
    [InlineData("{\"uid\":\"u1\"}")] // missing access token
    [InlineData("{\"at\":\"t\"}")] // missing user id
    public void TryDeserialize_returns_null_when_identifying_fields_missing(string json)
    {
        Assert.Null(AuthSessionSerializer.TryDeserialize(json));
    }

    [Fact]
    public void Scoped_round_trips_for_matching_server_uri()
    {
        var original = Sample();
        var server = new Uri("https://field.example/deployment/");

        var payload = AuthSessionSerializer.SerializeScoped(original, server);
        var restored = AuthSessionSerializer.TryDeserializeScoped(payload, server);

        Assert.NotNull(restored);
        Assert.Equal(original.UserId, restored!.UserId);
        Assert.Equal(original.AccessToken, restored.AccessToken);
    }

    [Theory]
    [InlineData("https://other.example/deployment/")]
    [InlineData("https://field.example/deployment/sub/")]
    [InlineData("https://field.example/")]
    public void TryDeserializeScoped_rejects_different_server_uri(string otherServer)
    {
        var payload = AuthSessionSerializer.SerializeScoped(Sample(), new Uri("https://field.example/deployment/"));

        Assert.Null(AuthSessionSerializer.TryDeserializeScoped(payload, new Uri(otherServer)));
    }

    [Fact]
    public void TryDeserializeScoped_rejects_unprefixed_and_signed_out_payloads()
    {
        var server = new Uri("https://field.example/");
        var unprefixed = AuthSessionSerializer.Serialize(Sample());

        Assert.Null(AuthSessionSerializer.TryDeserializeScoped(unprefixed, server));
        Assert.Null(AuthSessionSerializer.TryDeserializeScoped("signed-out", server));
        Assert.Null(AuthSessionSerializer.TryDeserializeScoped(null, server));
    }
}
