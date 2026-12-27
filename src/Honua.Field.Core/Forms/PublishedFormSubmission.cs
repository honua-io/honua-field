// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Forms;

/// <summary>A durable file reference for one part of a form submission.</summary>
public sealed record SubmissionFile(string PartName, string LocalPath, string ContentType, string FileName);

/// <summary>
/// Correlated attachment metadata resolved from a frozen <see cref="PublishedFormSubmission"/>,
/// linking the client attachment, multipart file reference, optional SHA-256 content hash,
/// and optional repeat-row ownership <c>(RepeatFieldId, RepeatRowId, FieldId)</c>.
/// </summary>
/// <param name="ClientAttachmentId">Client-generated attachment identifier.</param>
/// <param name="FieldId">Field identifier that owns the attachment (child field id for repeat rows).</param>
/// <param name="File">Durable multipart file reference.</param>
/// <param name="RepeatFieldId">Repeatable section identifier when the attachment belongs to a repeat row.</param>
/// <param name="RepeatRowId">Stable durable repeat-row identifier when the attachment belongs to a repeat row.</param>
/// <param name="SizeBytes">Attachment size in bytes, when known.</param>
/// <param name="Sha256">Lowercase hexadecimal SHA-256 content digest, when known.</param>
public sealed record SubmissionAttachmentReference(
    string ClientAttachmentId,
    string FieldId,
    SubmissionFile File,
    string? RepeatFieldId = null,
    string? RepeatRowId = null,
    long? SizeBytes = null,
    string? Sha256 = null)
{
    /// <summary>
    /// Repeat-row correlation key <c>(RepeatFieldId, RepeatRowId, FieldId)</c> when this
    /// attachment belongs to a repeat row; <see langword="null"/> for top-level attachments.
    /// </summary>
    public RepeatRowEvidenceKey? RepeatEvidenceKey =>
        !string.IsNullOrWhiteSpace(RepeatFieldId) && !string.IsNullOrWhiteSpace(RepeatRowId)
            ? new RepeatRowEvidenceKey(RepeatFieldId, RepeatRowId, FieldId)
            : null;
}

/// <summary>
/// Correlation between a submitted client attachment (including repeat-row identity and
/// content hash) and its server-assigned attachment identifier from an accepted receipt.
/// </summary>
/// <param name="Attachment">Correlated client attachment reference.</param>
/// <param name="ServerAttachmentId">Server-assigned attachment identifier.</param>
/// <param name="PrivacyApplied">Whether server-side privacy transformations were reported.</param>
public sealed record ResolvedSubmissionAttachment(
    SubmissionAttachmentReference Attachment,
    long ServerAttachmentId,
    bool PrivacyApplied = false);

/// <summary>The versioned request and evidence captured before the first upload.</summary>
public sealed record PublishedFormSubmission(string FormId, string RequestJson, IReadOnlyList<SubmissionFile> Files, string? ServerBaseUrl = null)
{
    /// <summary>The local identity authorized to upload this request.</summary>
    public string? ReplayPrincipal { get; init; }

    /// <summary>Locates captured evidence in this installation without changing the request or its key.</summary>
    public PublishedFormSubmission ResolveMediaPaths(string mediaDirectory) =>
        this with
        {
            Files = Files.Select(file => file with
            {
                LocalPath = CapturedMediaPath.Resolve(file.LocalPath, mediaDirectory)
            }).ToArray()
        };

    /// <summary>
    /// Returns every attachment correlated between <see cref="RequestJson"/> and <see cref="Files"/>,
    /// preserving repeat-row identity <c>(RepeatFieldId, RepeatRowId, FieldId)</c> and content hash.
    /// </summary>
    public IReadOnlyList<SubmissionAttachmentReference> GetAttachments()
    {
        using var document = JsonDocument.Parse(RequestJson);
        if (!document.RootElement.TryGetProperty("attachments", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var filesByPart = Files.ToDictionary(file => file.PartName, StringComparer.Ordinal);
        var references = new List<SubmissionAttachmentReference>();
        foreach (var item in array.EnumerateArray())
        {
            var clientAttachmentId = ReadOptionalString(item, "clientAttachmentId");
            var fieldId = ReadOptionalString(item, "fieldId");
            var partName = ReadOptionalString(item, "partName");
            if (string.IsNullOrWhiteSpace(clientAttachmentId)
                || string.IsNullOrWhiteSpace(fieldId)
                || string.IsNullOrWhiteSpace(partName)
                || !filesByPart.TryGetValue(partName, out var file))
            {
                continue;
            }

            long? sizeBytes = item.TryGetProperty("sizeBytes", out var sizeElement)
                && sizeElement.ValueKind == JsonValueKind.Number
                && sizeElement.TryGetInt64(out var parsedSize)
                ? parsedSize
                : null;

            references.Add(new SubmissionAttachmentReference(
                clientAttachmentId,
                fieldId,
                file,
                ReadOptionalString(item, "repeatFieldId"),
                ReadOptionalString(item, "repeatRowId"),
                sizeBytes,
                ReadOptionalString(item, "sha256")));
        }

        return references;
    }

    /// <summary>
    /// Resolves all attachments belonging to a specific repeat row by its durable
    /// <paramref name="repeatFieldId"/> and <paramref name="repeatRowId"/>, optionally
    /// filtered to a single child field.
    /// </summary>
    /// <param name="repeatFieldId">Repeatable section identifier.</param>
    /// <param name="repeatRowId">Stable repeat-row identifier.</param>
    /// <param name="childFieldId">Optional child field identifier to filter by.</param>
    /// <returns>Matching correlated attachment references in submission order.</returns>
    public IReadOnlyList<SubmissionAttachmentReference> GetRepeatRowAttachments(
        string repeatFieldId,
        string repeatRowId,
        string? childFieldId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repeatFieldId);
        ArgumentException.ThrowIfNullOrWhiteSpace(repeatRowId);

        return GetAttachments()
            .Where(attachment =>
                string.Equals(attachment.RepeatFieldId, repeatFieldId, StringComparison.Ordinal)
                && string.Equals(attachment.RepeatRowId, repeatRowId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(childFieldId)
                    || string.Equals(attachment.FieldId, childFieldId, StringComparison.Ordinal)))
            .ToArray();
    }

    /// <summary>Resolves a single submitted attachment by its <paramref name="clientAttachmentId"/>.</summary>
    /// <param name="clientAttachmentId">Client-generated attachment identifier.</param>
    /// <param name="attachment">Resolved attachment reference when found.</param>
    /// <returns><see langword="true"/> when a matching attachment was found.</returns>
    public bool TryResolveAttachment(string clientAttachmentId, out SubmissionAttachmentReference? attachment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientAttachmentId);
        attachment = GetAttachments().FirstOrDefault(
            candidate => string.Equals(candidate.ClientAttachmentId, clientAttachmentId, StringComparison.Ordinal));
        return attachment is not null;
    }

    /// <summary>
    /// Returns the ordered repeat-row identifiers recorded in <see cref="RequestJson"/> per
    /// repeatable section. For legacy submissions captured without <c>repeatRowIds</c>,
    /// derives deterministic fallback identifiers from <c>(idempotencyKey, sectionId, rowIndex)</c>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetRepeatRowIds()
    {
        using var document = JsonDocument.Parse(RequestJson);
        var root = document.RootElement;
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        if (root.TryGetProperty("repeatRowIds", out var rowIdsElement) && rowIdsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var section in rowIdsElement.EnumerateObject())
            {
                if (section.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var ids = section.Value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!)
                    .Where(RepeatRowIdentity.IsValid)
                    .ToArray();
                result[section.Name] = ids;
            }

            return result;
        }

        if (root.TryGetProperty("values", out var valuesElement) && valuesElement.ValueKind == JsonValueKind.Object)
        {
            var key = ReadOptionalString(root, "idempotencyKey") ?? FormId;
            foreach (var property in valuesElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var items = property.Value.EnumerateArray().ToArray();
                if (items.Length > 0 && items.All(item => item.ValueKind == JsonValueKind.Object))
                {
                    var fallbackIds = Enumerable.Range(0, items.Length)
                        .Select(index => RepeatRowIdentity.CreateLegacyRowId(key, property.Name, index))
                        .ToArray();
                    result[property.Name] = fallbackIds;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Correlates an accepted server <see cref="PublishedFormSubmissionReceipt"/> back to
    /// every submitted attachment, preserving each repeat row's <c>(RepeatFieldId, RepeatRowId, FieldId)</c>
    /// ownership and SHA-256 content digest for deterministic per-row readback.
    /// </summary>
    /// <param name="receipt">Accepted server submission receipt.</param>
    /// <returns>Resolved client-to-server attachment bindings in receipt order.</returns>
    public IReadOnlyList<ResolvedSubmissionAttachment> CorrelateReceiptAttachments(PublishedFormSubmissionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Status != "accepted" || receipt.AttachmentOutcomes is null)
        {
            throw new InvalidOperationException("Cannot correlate attachments from an unaccepted or incomplete submission receipt.");
        }

        var expected = GetAttachments().ToDictionary(a => a.ClientAttachmentId, StringComparer.Ordinal);
        var resolved = new List<ResolvedSubmissionAttachment>(expected.Count);

        foreach (var outcome in receipt.AttachmentOutcomes)
        {
            if (outcome?.Status != "accepted"
                || outcome.AttachmentId is not { } serverAttachmentId
                || string.IsNullOrWhiteSpace(outcome.ClientAttachmentId)
                || !expected.Remove(outcome.ClientAttachmentId, out var reference)
                || (!string.IsNullOrWhiteSpace(outcome.FieldId)
                    && !string.Equals(outcome.FieldId, reference.FieldId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("The server receipt contains an invalid or mismatched attachment outcome.");
            }

            resolved.Add(new ResolvedSubmissionAttachment(reference, serverAttachmentId, outcome.PrivacyApplied));
        }

        if (expected.Count > 0)
        {
            throw new InvalidOperationException("The server receipt omitted one or more submitted attachments.");
        }

        return resolved;
    }

    /// <summary>Uploads through a dedicated named client configured with Field authentication.</summary>
    public Task<FeatureSyncResult> UploadForReplayAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ServerBaseUrl) || string.IsNullOrWhiteSpace(ReplayPrincipal))
        {
            return Task.FromResult(FeatureSyncResult.Fail(
                "Review this saved inspection in Records before retrying it."));
        }

        AuthHeaderHandler.BindReplayClient(http, ReplayPrincipal);
        return UploadAsync(http, cancellationToken);
    }

    /// <summary>Freezes the request, destination, repeat-row identities, and evidence references for replay.</summary>
    public static PublishedFormSubmission Capture(PublishedFormPackage package, FormSession session, Uri serverBaseUri,
        DateTimeOffset? submittedAt = null, string? idempotencyKey = null)
    {
        var files = new List<SubmissionFile>();
        var attachments = new List<FormAttachment>();
        var point = session.Fields.Any(field => field.Field.Type == FormFieldType.Location)
            ? null : session.Record.Location;

        Dictionary<string, object?> ReadValues(IEnumerable<FieldState> fields, RepeatInstance? repeatRow = null)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                if (repeatRow is not null && field.Value is FieldGeoPoint)
                {
                    throw new InvalidOperationException("This server form supports location on the inspection only.");
                }

                foreach (var attachment in field.Media)
                {
                    var partName = $"file{files.Count}";
                    var file = new SubmissionFile(partName, attachment.LocalPath,
                        attachment.ContentType ?? "application/octet-stream", Path.GetFileName(attachment.LocalPath));
                    files.Add(file);
                    attachments.Add(new FormAttachment(
                        attachment.AttachmentId,
                        field.FieldId,
                        partName,
                        file.FileName,
                        file.ContentType,
                        attachment.SizeBytes,
                        repeatRow?.SectionId,
                        repeatRow?.RepeatRowId,
                        TryComputeSha256(attachment.LocalPath)));
                }

                if (field.Value is FieldGeoPoint location && field.Field.Type == FormFieldType.Location)
                {
                    point = location;
                }
                else if (field.Value is { } value && !FormFieldTypes.IsMedia(field.Field.Type)
                    && field.Field.Type is not (FormFieldType.Calculated or FormFieldType.Location)
                    && string.IsNullOrWhiteSpace(field.Field.CalculatedExpression))
                {
                    values[field.FieldId] = field.Field.Type == FormFieldType.Numeric && value is string number
                        && decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericValue)
                        ? numericValue : package.GetValueForSubmission(field.FieldId, value);
                }
            }

            return values;
        }

        var values = ReadValues(session.VisibleFields);
        Dictionary<string, string[]>? repeatRowIds = null;
        foreach (var group in session.RepeatGroups)
        {
            values[group.SectionId] = group.Instances.Select(row => ReadValues(row.VisibleFields, row)).ToArray();
            if (group.Instances.Count > 0)
            {
                repeatRowIds ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
                repeatRowIds[group.SectionId] = group.Instances.Select(row => row.RepeatRowId).ToArray();
            }
        }

        if (package.RequiresGeometry && point is null)
        {
            throw new InvalidOperationException("Capture a location before submitting this inspection.");
        }

        session.Record.Location = point;
        var geometry = point is null ? null : new SubmissionGeometry(point.Longitude, point.Latitude, new(4326));
        var request = new FormRequest(package.Version, "create", idempotencyKey ?? session.Record.RecordId,
            submittedAt ?? DateTimeOffset.UtcNow, values, geometry, attachments, repeatRowIds);
        return new(session.Form.FormId, JsonSerializer.Serialize(request, FormWireJson.Default.FormRequest),
            files, serverBaseUri.AbsoluteUri);
    }

    /// <summary>Uploads the frozen submission and checks its feature and attachment receipts.</summary>
    public async Task<FeatureSyncResult> UploadAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        if (http.BaseAddress is null || (ServerBaseUrl is not null && new Uri(ServerBaseUrl) != http.BaseAddress))
        {
            return FeatureSyncResult.Fail("Reconnect to the server where this inspection was captured.");
        }

        using var sent = JsonDocument.Parse(RequestJson);
        var expected = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in sent.RootElement.GetProperty("attachments").EnumerateArray())
        {
            var clientAttachmentId = item.GetProperty("clientAttachmentId").GetString();
            if (clientAttachmentId is not null)
            {
                expected[clientAttachmentId] = ReadOptionalString(item, "fieldId");
            }
        }

        var parts = Files.Select(file => new PublishedFormPart(
            file.PartName, file.FileName, file.ContentType, () => File.OpenRead(file.LocalPath))).ToArray();

        PublishedFormSubmissionReceipt receipt;
        try
        {
            var submission = new Honua.Sdk.Field.Forms.PublishedFormSubmission
            {
                FormId = FormId,
                RequestJson = RequestJson,
                Files = parts,
                CreateUploadDeadline = bytes => UploadDeadline.Start(bytes, cancellationToken)
            };
            receipt = await new PublishedFormSubmissionClient(http).SubmitAsync(submission, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeatureSyncResult.Fail("The form submission timed out before the server receipt was confirmed.");
        }
        catch (JsonException)
        {
            return FeatureSyncResult.Fail("The server returned an unreadable or mismatched submission receipt.");
        }
        catch (PublishedReplayIdentityException exception)
        {
            return FeatureSyncResult.Fail(exception.Message);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is { } statusCode)
        {
            return FeatureSyncResult.Fail($"Form submission returned HTTP {(int)statusCode}.", (int)statusCode);
        }

        var responseCode = (int)receipt.HttpStatusCode;
        var success = responseCode is >= 200 and <= 299;
        if (receipt.Status == "rejected" && receipt.TargetFeatureId is null && receipt.EditOutcome is null
            && receipt.Retry?.Retryable is false)
        {
            var message = receipt.ValidationIssues?.Select(issue => issue?.Message)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return FeatureSyncResult.Fail(message ?? "Correct the rejected inspection before submitting it again.",
                success ? null : responseCode) with { CanCorrectSubmission = true };
        }

        if (!success)
        {
            return FeatureSyncResult.Fail($"Form submission returned HTTP {responseCode}.", responseCode);
        }

        if (receipt.Status != "accepted" || receipt.EditOutcome?.Succeeded != true
            || receipt.TargetFeatureId is not { } objectId)
        {
            return FeatureSyncResult.Fail("The server did not confirm the requested form version and feature edit.");
        }

        if (receipt.AttachmentOutcomes is null)
        {
            return FeatureSyncResult.Fail("The server omitted the attachment receipts.");
        }

        foreach (var outcome in receipt.AttachmentOutcomes)
        {
            if (outcome?.Status != "accepted"
                || outcome.AttachmentId is null
                || outcome.ClientAttachmentId is null
                || !expected.Remove(outcome.ClientAttachmentId, out var expectedFieldId)
                || (!string.IsNullOrWhiteSpace(outcome.FieldId)
                    && !string.Equals(outcome.FieldId, expectedFieldId, StringComparison.Ordinal)))
            {
                return FeatureSyncResult.Fail("The server did not confirm the captured evidence.");
            }
        }

        return expected.Count == 0 ? FeatureSyncResult.Ok(objectId)
            : FeatureSyncResult.Fail("The server omitted an attachment receipt.");
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? TryComputeSha256(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            return null;
        }

        using var stream = File.OpenRead(localPath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

internal sealed record FormRequest(
    int FormVersion,
    string Operation,
    string IdempotencyKey,
    DateTimeOffset SubmittedAt,
    Dictionary<string, object?> Values,
    SubmissionGeometry? Geometry,
    List<FormAttachment> Attachments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? RepeatRowIds = null);

internal sealed record SubmissionGeometry(double X, double Y, SpatialReference SpatialReference);
internal sealed record SpatialReference(int Wkid);

internal sealed record FormAttachment(
    string ClientAttachmentId,
    string FieldId,
    string PartName,
    string Filename,
    string ContentType,
    long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepeatFieldId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepeatRowId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FormRequest))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(Dictionary<string, object?>[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
internal sealed partial class FormWireJson : JsonSerializerContext;
