// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using Honua.Field.Core.Enterprise;
using Honua.Field.Presentation.Auth;

namespace Honua.Field.Presentation.Tests;

public class ServerCredentialVerifierTests
{
    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private static (ServerCredentialVerifier, StubHandler) Build(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(status, body);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://server.example") };
        return (new ServerCredentialVerifier(http), handler);
    }

    [Theory]
    [InlineData("https://server.example", null, "/sharing/rest/generateToken")]
    [InlineData("https://server.example/", null, "/sharing/rest/generateToken")]
    [InlineData("https://server.example/edge/honua", null, "/edge/honua/sharing/rest/generateToken")]
    [InlineData("https://server.example/edge/honua/", null, "/edge/honua/sharing/rest/generateToken")]
    [InlineData("https://server.example/edge/honua/", "/custom/token", "/custom/token")]
    [InlineData("https://server.example/edge/honua/", "/sharing/rest/generateToken", "/sharing/rest/generateToken")]
    public async Task Uses_the_deployment_prefix_for_the_default_exchange(string baseAddress, string? tokenEndpoint, string expectedPath)
    {
        var handler = new StubHandler(HttpStatusCode.OK, """{"token":"valid-token"}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri(baseAddress) };
        var client = tokenEndpoint is null ? new ServerCredentialVerifier(http) : new ServerCredentialVerifier(http, tokenEndpoint);

        Assert.NotNull(await client.VerifyAsync("crew-1", "secret-key", CancellationToken.None));
        Assert.Equal(expectedPath, handler.Last!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Rejects_a_token_body_on_a_failed_exchange()
    {
        var (client, _) = Build(HttpStatusCode.Unauthorized, """{"token":"unexpected-token"}""");

        Assert.Null(await client.VerifyAsync("crew-1", "secret-key", CancellationToken.None));
    }

    [Fact]
    public async Task Exchanges_credentials_for_a_bearer_token_at_generateToken()
    {
        var expires = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeMilliseconds();
        var (verifier, handler) = Build(HttpStatusCode.OK, $$"""{"token":"portal-tok-abc","expires":{{expires}},"ssl":true}""");

        var session = await verifier.VerifyAsync("crew-1", "secret-key", CancellationToken.None);

        Assert.NotNull(session);
        Assert.Equal("crew-1", session!.UserId);
        Assert.Equal("portal-tok-abc", session.AccessToken); // the server token, NOT the password
        Assert.NotEqual("secret-key", session.AccessToken);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(expires), session.ExpiresAtUtc);
        // POSTed to the token endpoint with the credentials + IP client binding.
        Assert.Equal(HttpMethod.Post, handler.Last!.Method);
        Assert.EndsWith("/sharing/rest/generateToken", handler.Last!.RequestUri!.AbsolutePath);
        Assert.Contains("username=crew-1", handler.LastBody);
        Assert.Contains("password=secret-key", handler.LastBody);
        Assert.Contains("client=ip", handler.LastBody);
    }

    private sealed class PilotIdentityHandler(HttpStatusCode profileStatus, string profileBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"pilot-bearer"}""") });
            }

            Assert.Equal("/edge/honua/api/v1/auth/session", request.RequestUri!.PathAndQuery);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("pilot-bearer", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(profileStatus) { Content = new StringContent(profileBody) });
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"actorId":"task-account","personalActorId":"server-account"}""", "server-account")]
    [InlineData(HttpStatusCode.Unauthorized, """{"actorId":"task-account","personalActorId":"operator-entered-alias"}""", null)]
    [InlineData(HttpStatusCode.OK, """{"id":"task-account","personalActorId":"operator-entered-alias"}""", null)]
    [InlineData(HttpStatusCode.OK, """{"actorId":"shared-admin"}""", null)]
    [InlineData(HttpStatusCode.OK, """{"actorId":"task-account","personalActorId":true}""", null)]
    [InlineData(HttpStatusCode.OK, """{"actorId":"task-account","personalActorId":" "}""", null)]
    [InlineData(HttpStatusCode.OK, """{"actorId":"missing-eligibility"}""", null)]
    [InlineData(HttpStatusCode.NotFound, "", null)]
    [InlineData(HttpStatusCode.OK, "invalid JSON", null)]
    public async Task PilotUsesOnlyCanonicalBearerIdentity(HttpStatusCode status, string body, string? expectedAccount)
    {
        using var http = new HttpClient(new PilotIdentityHandler(status, body)) { BaseAddress = new Uri("https://server.example/edge/honua") };
        var verifier = new ServerCredentialVerifier(http, verifyAccount: true);

        var session = await verifier.VerifyAsync("operator-entered-alias", "password", CancellationToken.None);

        Assert.NotNull(session);
        Assert.Equal("operator-entered-alias", session.UserId);
        Assert.Equal(expectedAccount, session.VerifiedAccountId);
    }

    [Fact]
    public async Task Binds_replica_actor_to_the_verified_deployment()
    {
        using var http = new HttpClient(new PilotIdentityHandler(HttpStatusCode.OK,
            """{"actorId":"task-account","personalActorId":"server-account"}"""))
        {
            BaseAddress = new Uri("https://server.example/edge/honua"),
        };
        var verifier = new ServerCredentialVerifier(http, verifyAccount: true);
        var session = await verifier.VerifyAsync("typed alias", "secret", CancellationToken.None);
        Assert.Equal("task-account", session?.VerifiedReplicaActorId);
        Assert.Equal("https://server.example/edge/honua/", session?.VerifiedReplicaDeployment);
    }

    [Fact]
    public async Task An_error_response_returns_null()
    {
        var (verifier, _) = Build(HttpStatusCode.OK, """{"error":{"code":400,"message":"Unable to generate token","details":["Invalid username or password."]}}""");
        Assert.Null(await verifier.VerifyAsync("crew-1", "wrong", CancellationToken.None));
    }

    [Fact]
    public async Task A_401_with_no_token_returns_null()
    {
        var (verifier, _) = Build(HttpStatusCode.Unauthorized, "Username or password is incorrect");
        Assert.Null(await verifier.VerifyAsync("crew-1", "wrong", CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"expires\":123}")]            // no token
    [InlineData("{\"token\":\"\"}")]              // empty token
    public void ParseTokenResponse_returns_null_for_non_token_bodies(string body)
        => Assert.Null(ServerCredentialVerifier.ParseTokenResponse("u", body));

    [Fact]
    public void ParseTokenResponse_defaults_expiry_when_absent()
    {
        var session = ServerCredentialVerifier.ParseTokenResponse("u", """{"token":"t"}""");
        Assert.NotNull(session);
        Assert.True(session!.ExpiresAtUtc > DateTimeOffset.UtcNow);
        Assert.Empty(session.Roles);
    }

    [Fact]
    public void ParseTokenResponse_populates_roles_from_json_and_jwt_and_works_with_DeviceAuthorization()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"sub":"crew-1","roles":["field-worker"]}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"eyJhbGciOiJSUzI1NiJ9.{payload}.sig";

        var session = ServerCredentialVerifier.ParseTokenResponse(
            "crew-1",
            $$"""{"token":"{{jwt}}","groups":["supervisor"]}""");

        Assert.NotNull(session);
        Assert.Contains("field-worker", session!.Roles);
        Assert.Contains("supervisor", session.Roles);

        var store = new AuthSessionStore();
        store.Set(session);
        var map = CapabilityMap.Build()
            .Role("field-worker", FieldPermission.CaptureRecords)
            .Role("supervisor", FieldPermission.ExportData)
            .Create();
        var authz = new DeviceAuthorization(store, map);

        Assert.True(authz.Can(FieldPermission.CaptureRecords));
        Assert.True(authz.Can(FieldPermission.ExportData));
        Assert.False(authz.Can(FieldPermission.ConfigureForms));
    }

    [Fact]
    public async Task VerifyAsync_merges_roles_from_verified_actor_profile()
    {
        using var http = new HttpClient(new PilotIdentityHandler(
            HttpStatusCode.OK,
            """{"actorId":"task-account","personalActorId":"server-account","roles":["supervisor"]}"""))
        {
            BaseAddress = new Uri("https://server.example/edge/honua"),
        };
        var verifier = new ServerCredentialVerifier(http, verifyAccount: true);

        var session = await verifier.VerifyAsync("crew-1", "secret", CancellationToken.None);

        Assert.NotNull(session);
        Assert.Contains("supervisor", session!.Roles);
    }
}
