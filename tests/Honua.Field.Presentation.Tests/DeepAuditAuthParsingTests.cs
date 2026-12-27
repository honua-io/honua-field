// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;
using Honua.Field.Presentation.Auth;

namespace Honua.Field.Presentation.Tests;

public class DeepAuditAuthParsingTests
{
    private static AuthSession Expiring() => new()
    {
        UserId = "crew-1",
        DisplayName = "Crew One",
        AccessToken = "old-token",
        RefreshToken = "rt-1",
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(2),
        Scopes = new HashSet<string>(StringComparer.Ordinal) { "collect.sync" },
    };

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"error\"")]
    [InlineData("123")]
    [InlineData("{\"token\":\"t\",\"expires\":999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":-999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":99999999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":-99999999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":1e30}")]
    public void ParseTokenResponse_returns_null_for_non_object_or_out_of_range_expiry(string json)
        => Assert.Null(ServerCredentialVerifier.ParseTokenResponse("crew-1", json));

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"error\"")]
    [InlineData("123")]
    [InlineData("{\"token\":\"t\",\"expires\":999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":-999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":99999999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":-99999999999999999999999}")]
    [InlineData("{\"token\":\"t\",\"expires\":1e30}")]
    public void ParseRefreshResponse_returns_null_for_non_object_or_out_of_range_expiry(string json)
        => Assert.Null(ServerTokenRefresher.ParseRefreshResponse(Expiring(), json));
}
