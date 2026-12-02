// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Honua.Field.Core.Enterprise;

namespace Honua.Field.Core.Tests.Enterprise;

public sealed class RoleClaimParserTests
{
    private static string BuildJwt(string payloadJson)
    {
        static string Base64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return $"{Base64Url("""{"alg":"RS256","typ":"JWT"}""")}.{Base64Url(payloadJson)}.sig";
    }

    [Fact]
    public void Extracts_roles_groups_and_nested_claims_from_json()
    {
        using var doc = JsonDocument.Parse("""
        {
            "token": "opaque",
            "roles": ["field-worker", " ", "supervisor"],
            "role": "inspector, reviewer",
            "groups": ["crew-a"],
            "claims": {
                "http://schemas.microsoft.com/ws/2008/06/identity/claims/role": ["admin"]
            },
            "realm_access": {
                "roles": ["kc-role"]
            }
        }
        """);

        var found = RoleClaimParser.TryExtractRoles(doc.RootElement, "opaque", out var roles);

        Assert.True(found);
        Assert.Contains("field-worker", roles);
        Assert.Contains("supervisor", roles);
        Assert.Contains("inspector", roles);
        Assert.Contains("reviewer", roles);
        Assert.Contains("crew-a", roles);
        Assert.Contains("admin", roles);
        Assert.Contains("kc-role", roles);
    }

    [Fact]
    public void Extracts_roles_from_jwt_payload()
    {
        var jwt = BuildJwt("""{"sub":"u1","roles":["field-worker"],"realm_access":{"roles":["supervisor"]}}""");
        using var doc = JsonDocument.Parse($$"""{"token":"{{jwt}}"}""");

        var roles = RoleClaimParser.ExtractRoles(doc.RootElement, jwt);

        Assert.Equal(2, roles.Count);
        Assert.Contains("field-worker", roles);
        Assert.Contains("supervisor", roles);
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("a.b")]
    [InlineData("a.b.c.d")]
    [InlineData("a.!!!invalid-base64!!!.c")]
    [InlineData("a.bm90LWpzb24.c")] // "not-json"
    [InlineData("a.WzFd.c")] // "[1]" (non-object JSON)
    public void Ignores_opaque_or_malformed_tokens_without_throwing(string token)
    {
        using var doc = JsonDocument.Parse("""{"token":"x"}""");

        var found = RoleClaimParser.TryExtractRoles(doc.RootElement, token, out var roles);

        Assert.False(found);
        Assert.Empty(roles);
    }

    [Fact]
    public void Distinguishes_explicit_empty_roles_from_omitted_roles()
    {
        using var explicitEmpty = JsonDocument.Parse("""{"token":"t","roles":[]}""");
        Assert.True(RoleClaimParser.TryExtractRoles(explicitEmpty.RootElement, "t", out var emptyRoles));
        Assert.Empty(emptyRoles);

        using var omitted = JsonDocument.Parse("""{"token":"t"}""");
        Assert.False(RoleClaimParser.TryExtractRoles(omitted.RootElement, "t", out var omittedRoles));
        Assert.Empty(omittedRoles);
    }

    [Fact]
    public async Task AuditSink_convenience_methods_record_export_edit_and_delete()
    {
        var trail = new AuditTrail(new InMemoryAuditStore());
        IAuditSink sink = trail;

        await sink.DataExportedAsync("u1", "field-site", "format=csv;records=3");
        await sink.RecordEditedAsync("u1", "rec-1", "undo-last-change");
        await sink.RecordDeletedAsync("u1", "rec-2", "remoteId=42");

        var entries = await trail.QueryAsync();
        Assert.Equal(3, entries.Count);
        Assert.Equal(AuditAction.DataExported, entries[0].Event.Action);
        Assert.Equal("field-site", entries[0].Event.RecordId);
        Assert.Equal(AuditAction.RecordEdited, entries[1].Event.Action);
        Assert.Equal("rec-1", entries[1].Event.RecordId);
        Assert.Equal(AuditAction.RecordDeleted, entries[2].Event.Action);
        Assert.Equal("rec-2", entries[2].Event.RecordId);
        Assert.True(await trail.VerifyAsync());
    }
}
