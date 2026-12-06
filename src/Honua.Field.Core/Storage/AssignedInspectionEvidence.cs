// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Forms;
using System.Text.Json.Serialization;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Tasks;
using FieldSubmission = Honua.Field.Core.Forms.PublishedFormSubmission;

namespace Honua.Field.Core.Storage;

internal sealed record AssignedEvidenceFile(
    string FieldId,
    string FileName,
    string ContentType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepeatFieldId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepeatRowId = null);

[JsonSerializable(typeof(AssignedEvidenceFile))]
internal partial class AssignedEvidenceJson : JsonSerializerContext;

internal sealed class AssignedInspectionEvidence(WorkTaskClient client, string directory) : IAssignedWorkAttachmentClient
{
    public Task<Guid> StageAsync(Guid taskId, AssignedAttachmentReference attachment, CancellationToken ct)
    {
        var file = JsonSerializer.Deserialize(attachment.LocalId, AssignedEvidenceJson.Default.AssignedEvidenceFile)
            ?? throw new InvalidDataException("The captured evidence reference is invalid.");
        var path = CapturedPath(directory, file.FileName);
        return client.StageAttachmentAsync(taskId,
            new PublishedFormPart(file.FieldId, file.FileName, file.ContentType, () => File.OpenRead(path)), ct);
    }

    public Task<WorkTaskReceipt> CompleteAsync(AssignedCommand command, CancellationToken ct) =>
        client.CompleteAsync(command.TaskId, command.Completion! with { Attachments = command.StagedAttachmentIds }, ct);

    internal static string CapturedPath(string directory, string name)
    {
        if (name != Path.GetFileName(name) || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
        {
            throw new InvalidDataException("The photo must be captured into this installation's private media directory.");
        }

        return Path.Combine(directory, name);
    }
}

/// <summary>Freezes a published inspection against the assignment and its observed asset revision.</summary>
public static class AssignedInspectionCapture
{
    public static Task QueueAsync(AssignedWorkPilot pilot, AuthSession owner, WorkTask task, long? summaryRevision,
        int? condition, FieldSubmission submission, Guid commandId, CancellationToken ct = default)
    {
        if (task.Type == "inspection" && condition is not (>= 1 and <= 5))
        {
            throw new InvalidOperationException("Select the observed asset condition from 1 through 5.");
        }
        if (task.Type != "inspection" && condition.HasValue)
        {
            throw new InvalidOperationException("An asset condition can only be recorded on an inspection.");
        }

        if (task.Form is null || !string.Equals(task.Form.FormId, submission.FormId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The captured form does not match the assigned form.");
        }

        using var document = JsonDocument.Parse(submission.RequestJson);
        var body = document.RootElement;
        if (!Uri.TryCreate(submission.ServerBaseUrl, UriKind.Absolute, out var destination) || destination != pilot.Server ||
            body.GetProperty("formVersion").GetInt32() != task.Form.Version)
        {
            throw new InvalidOperationException("The destination or form version changed. Reopen the assignment.");
        }
        if (body.TryGetProperty("geometry", out var geometry) && geometry.ValueKind != JsonValueKind.Null)
        {
            throw new InvalidOperationException("This assignment uses the asset's location. Ask the dispatcher for a form without a separate inspection location.");
        }

        var directory = pilot.MediaDirectory ?? throw new InvalidOperationException("Assigned evidence storage is unavailable.");
        var byPart = submission.Files.ToDictionary(file => file.PartName, StringComparer.Ordinal);
        var attachments = new List<AssignedAttachmentReference>();
        foreach (var row in body.GetProperty("attachments").EnumerateArray())
        {
            var file = byPart[row.GetProperty("partName").GetString()!];
            var path = AssignedInspectionEvidence.CapturedPath(directory, file.FileName);
            if (Path.GetFullPath(path) != Path.GetFullPath(file.LocalPath) || !File.Exists(path))
            {
                throw new FileNotFoundException("The captured photo is unavailable.");
            }

            var repeatFieldId = row.TryGetProperty("repeatFieldId", out var repeatField) && repeatField.ValueKind == JsonValueKind.String
                ? repeatField.GetString()
                : null;
            var repeatRowId = row.TryGetProperty("repeatRowId", out var repeatRow) && repeatRow.ValueKind == JsonValueKind.String
                ? repeatRow.GetString()
                : null;
            var item = new AssignedEvidenceFile(row.GetProperty("fieldId").GetString()!, file.FileName, file.ContentType, repeatFieldId, repeatRowId);
            attachments.Add(new(JsonSerializer.Serialize(item, AssignedEvidenceJson.Default.AssignedEvidenceFile)));
        }

        return pilot.QueueOwnedInspectionAsync(owner, task.TaskId, new WorkTaskCompletionRequest
        {
            CommandId = commandId,
            ExpectedVersion = task.Version,
            SummaryRevision = summaryRevision,
            Condition = condition,
            Form = task.Form,
            ObservedAt = body.GetProperty("submittedAt").GetDateTimeOffset(),
            Answers = body.GetProperty("values").Clone()
        }, attachments, ct);
    }
}
public sealed partial class AssignedWorkPilot
{
    /// <summary>Loads the exact assigned form version for the active worker.</summary>
    public Task<PublishedFormPackage> PrepareInspectionAsync(AuthSession owner, WorkTask task, bool online,
        CancellationToken ct = default) =>
        UseAsync(owner.UserId, async (_, _, token) =>
        {
            var form = task.Form ?? throw new InvalidOperationException("This task has no assigned inspection form.");
            var scope = WorkScope(owner)!;
            var parts = new[] { scope.Server, scope.AccountSubject, scope.ServiceId, scope.Assignee,
                form.FormId, form.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            var key = string.Concat(parts.Select(value => $"{value.Length}:{value}"));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            var directory = MediaDirectory ?? throw new InvalidOperationException("Assigned storage is unavailable.");
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(directory))!, "assigned-forms", hash);
            var cached = PublishedFormPackage.LoadCached(form.FormId, path);
            if (cached?.Version == form.Version && cached.OfflineEnabled)
            {
                return RequireAssetLocationPolicy(cached);
            }

            if (!online)
            {
                throw new InvalidOperationException("Open this assigned inspection once while connected to prepare its form.");
            }

            using var http = AuthorizedClient(owner);
            PublishedFormPackage package;
            try
            {
                package = await new FormPackageClient(http).DownloadPublishedAsync(form.FormId, token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.Gone
                or System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                throw;
            }

            if (package.Version != form.Version)
            {
                throw new InvalidOperationException("The published form version does not match the assignment.");
            }

            if (!package.OfflineEnabled)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                throw new InvalidOperationException("The assigned form does not permit offline capture or queued submissions.");
            }

            var cacheDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(cacheDirectory);
            var temporaryPath = Path.Combine(cacheDirectory, Path.GetRandomFileName());
            try
            {
                await File.WriteAllTextAsync(temporaryPath, package.EnvelopeJson, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }

            return RequireAssetLocationPolicy(package);
        }, ct, owner);

    private static PublishedFormPackage RequireAssetLocationPolicy(PublishedFormPackage package)
    {
        var requiresLocationAnswer = package.Definition.Sections.Where(section => !section.Repeatable)
            .SelectMany(section => section.Fields)
            .Any(field => field.Type == FormFieldType.Location && field.Required &&
                field.VisibilityRule is null && string.IsNullOrWhiteSpace(field.RelevanceExpression));
        if (package.RequiresGeometry || requiresLocationAnswer)
        {
            throw new InvalidOperationException("This form requires a separate inspection location. Ask the dispatcher for a form that uses the assigned asset's location.");
        }
        return package;
    }

    internal Task QueueOwnedInspectionAsync(AuthSession owner, Guid taskId, WorkTaskCompletionRequest request,
        IReadOnlyList<AssignedAttachmentReference> attachments, CancellationToken ct) =>
        UseAsync<object?>(owner.UserId, async (work, _, token) =>
        {
            await work.QueueCompletionWithAttachmentsAsync(taskId, request, attachments, token).ConfigureAwait(false);
            return null;
        }, ct, owner);
}
