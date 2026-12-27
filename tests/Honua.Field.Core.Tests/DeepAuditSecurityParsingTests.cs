// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Field.Core.Ai;
using Honua.Field.Core.Ai.OnDevice;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Reports;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests;

public class DeepAuditSecurityParsingTests
{
    private sealed class StubHandler(HttpStatusCode status, string body, string mediaType = "application/json") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType),
            });
    }

    [Fact]
    public void SecretScrubber_redacts_basic_auth_and_json_quoted_secrets()
    {
        var basic = SecretScrubber.Scrub("Authorization: Basic dXNlcjpzZWNyZXRwYXNz");
        Assert.DoesNotContain("dXNlcjpzZWNyZXRwYXNz", basic);
        Assert.Contains(SecretScrubber.Redacted, basic);

        var basicColon = SecretScrubber.Scrub("Authorization: Basic user:secretpass123");
        Assert.DoesNotContain("user", basicColon);
        Assert.DoesNotContain("secretpass123", basicColon);

        var standaloneBasic = SecretScrubber.Scrub("Basic user:secretpass123, realm=field");
        Assert.Equal($"Basic {SecretScrubber.Redacted}, realm=field", standaloneBasic);

        var json = SecretScrubber.Scrub("""{"access_token":"tok-12345","password":"pw-secret","api_key":"k-999","user":"alice"}""");
        Assert.DoesNotContain("tok-12345", json);
        Assert.DoesNotContain("pw-secret", json);
        Assert.DoesNotContain("k-999", json);
        using var parsed = JsonDocument.Parse(json!);
        Assert.Equal(SecretScrubber.Redacted, parsed.RootElement.GetProperty("access_token").GetString());
        Assert.Equal(SecretScrubber.Redacted, parsed.RootElement.GetProperty("password").GetString());
        Assert.Equal(SecretScrubber.Redacted, parsed.RootElement.GetProperty("api_key").GetString());
        Assert.Equal("alice", parsed.RootElement.GetProperty("user").GetString());
    }

    [Fact]
    public void SecretScrubber_redacts_escaped_json_and_url_userinfo_and_fails_closed_on_timeout()
    {
        var escaped = SecretScrubber.Scrub("""{\"password\":\"hunter2\",\"access_token\":\"tok-12345\",\"user\":\"bob\"}""");
        Assert.DoesNotContain("hunter2", escaped);
        Assert.DoesNotContain("tok-12345", escaped);
        Assert.Equal(
            $$"""{\"password\":\"{{SecretScrubber.Redacted}}\",\"access_token\":\"{{SecretScrubber.Redacted}}\",\"user\":\"bob\"}""",
            escaped);

        var httpsUrl = SecretScrubber.Scrub("Failed to connect to https://admin:supersecret@db.honua.test/api");
        Assert.Equal($"Failed to connect to https://{SecretScrubber.Redacted}@db.honua.test/api", httpsUrl);

        var atInPasswordUrl = SecretScrubber.Scrub("postgres://admin:p@ssword123@db.internal:5432/gis");
        Assert.Equal($"postgres://{SecretScrubber.Redacted}@db.internal:5432/gis", atInPasswordUrl);
        Assert.DoesNotContain("ssword123", atInPasswordUrl);

        // Non-userinfo '@' in paths or separate JSON fields must not be redacted.
        var pathEmail = "https://db.honua.test/users/a@b.com";
        Assert.Equal(pathEmail, SecretScrubber.Scrub(pathEmail));
        var urlAndEmailJson = """{"url":"https://db.honua.test","email":"ops@honua.test"}""";
        Assert.Equal(urlAndEmailJson, SecretScrubber.Scrub(urlAndEmailJson));

        var timedOut = SecretScrubber.ScrubCore(
            "secret=hunter2",
            static _ => throw new RegexMatchTimeoutException("secret=hunter2", "secret", TimeSpan.FromMilliseconds(250)));
        Assert.Equal(SecretScrubber.Redacted, timedOut);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("sub/report.md")]
    [InlineData("sub\\report.md")]
    [InlineData("/etc/passwd")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("C:evil.md")]
    [InlineData("report.md:stream")]
    [InlineData("")]
    public void ReportArchive_rejects_unsafe_entry_file_names(string fileName)
    {
        var manifest = new ReportManifest(
            ReportOutputFormat.Markdown,
            [new ReportManifestEntry("r1", fileName, Encoding.UTF8.GetBytes("hi"))]);

        Assert.Throws<ArgumentException>(() => ReportArchive.Bundle(manifest));
    }

    [Fact]
    public void ReportArchive_allows_double_dots_inside_valid_file_name()
    {
        var manifest = new ReportManifest(
            ReportOutputFormat.Markdown,
            [new ReportManifestEntry("r1", "report..2026.md", Encoding.UTF8.GetBytes("hi"))]);

        var bytes = ReportArchive.Bundle(manifest);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Equal("report..2026.md", Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public void ReportArchive_rejects_duplicate_entry_file_names()
    {
        var manifest = new ReportManifest(
            ReportOutputFormat.Markdown,
            [
                new ReportManifestEntry("r1", "dup.md", Encoding.UTF8.GetBytes("a")),
                new ReportManifestEntry("r2", "DUP.md", Encoding.UTF8.GetBytes("b")),
            ]);

        Assert.Throws<ArgumentException>(() => ReportArchive.Bundle(manifest));
    }

    [Fact]
    public async Task AnthropicPhotoToFieldsProvider_handles_NaN_confidence_and_huge_numeric_without_overflow()
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "s",
                    Fields =
                    [
                        new FormField { FieldId = "count", Label = "Count", Type = FormFieldType.Numeric },
                    ],
                },
            ],
        };

        var body = """
            { "content": [ { "type": "tool_use", "name": "provide_fields", "input": { "fields": [
                { "field_id": "count", "value": "1e25", "confidence": "NaN" }
            ] } } ] }
            """;

        var provider = new AnthropicPhotoToFieldsProvider(
            new HttpClient(new StubHandler(HttpStatusCode.OK, body)),
            new AnthropicPhotoToFieldsOptions { ApiKey = "test-key" });

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jpg");
        await File.WriteAllBytesAsync(path, [0x01, 0x02, 0x03]);
        try
        {
            var result = await provider.ExtractAsync(path, form);
            var field = Assert.Single(result.Fields);
            Assert.Equal(0.0, field.Confidence);
            Assert.False(field.Value is long, "Huge finite double 1e25 must not overflow unchecked (long) cast.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AnthropicPhotoToFieldsProvider_rejects_non_finite_numeric_strings()
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "s",
                    Fields = [new FormField { FieldId = "count", Label = "Count", Type = FormFieldType.Numeric }],
                },
            ],
        };

        var body = """
            { "content": [ { "type": "tool_use", "name": "provide_fields", "input": { "fields": [
                { "field_id": "count", "value": "NaN", "confidence": 0.9 }
            ] } } ] }
            """;

        var provider = new AnthropicPhotoToFieldsProvider(
            new HttpClient(new StubHandler(HttpStatusCode.OK, body)),
            new AnthropicPhotoToFieldsOptions { ApiKey = "test-key" });

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jpg");
        await File.WriteAllBytesAsync(path, [0x01, 0x02, 0x03]);
        try
        {
            var result = await provider.ExtractAsync(path, form);
            var field = Assert.Single(result.Fields);
            Assert.False(field.Value is double d && !double.IsFinite(d));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AiSuggestionMapper_safely_rejects_invalid_and_catastrophic_regex_patterns()
    {
        var badForm = new FormDefinition
        {
            FormId = "f",
            Name = "F",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "s",
                    Fields =
                    [
                        new FormField
                        {
                            FieldId = "code",
                            Label = "Code",
                            Type = FormFieldType.Text,
                            Validation = new FieldValidationRule { RegexPattern = "[unclosed" },
                        },
                    ],
                },
            ],
        };

        var session = FormSession.CreateForNewRecord(badForm, "r1");
        var mapped = AiSuggestionMapper.Map(
            session,
            new AiFieldSuggestions { Suggestions = [new AiFieldSuggestion("code", "abc", 0.95)] });

        Assert.Equal(AiSuggestionStatus.InvalidValue, Assert.Single(mapped.Suggestions).Status);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"oops\"")]
    [InlineData("{\"objectIdFieldName\":123,\"features\":[]}")]
    [InlineData("{\"features\":[null,\"bad\"]}")]
    public async Task GeoServicesFeatureSync_QueryAsync_handles_malformed_json_shapes_without_throwing(string body)
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, body))
        {
            BaseAddress = new Uri("https://server.example"),
        };
        using var sync = new GeoServicesFeatureSync(http, FeatureSyncRetryPolicy.None, preferGrpc: false);
        var result = await sync.QueryAsync(new GeoServicesTarget("https://server.example", "svc", 0));

        // Non-object root or non-string objectIdFieldName fails gracefully; null/non-object features are skipped.
        Assert.NotNull(result);
    }

    [Fact]
    public async Task GeoServicesFeatureSync_UpdateAsync_fails_gracefully_on_non_finite_values()
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, "{}"))
        {
            BaseAddress = new Uri("https://server.example"),
        };
        using var sync = new GeoServicesFeatureSync(http, FeatureSyncRetryPolicy.None, preferGrpc: false);
        var record = new FieldRecord
        {
            RecordId = "r1",
            FormId = "f",
            Location = new FieldGeoPoint(double.NaN, 0.0),
        };

        var result = await sync.UpdateAsync(1, record, new GeoServicesTarget("https://server.example", "svc", 0));
        Assert.False(result.Success);
    }
}
