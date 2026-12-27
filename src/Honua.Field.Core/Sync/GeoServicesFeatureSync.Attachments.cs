// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text.Json;
using Honua.Field.Core.Records;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;

namespace Honua.Field.Core.Sync;

public sealed partial class GeoServicesFeatureSync
{
    internal async Task<long?> FindMatchingAttachmentAsync(
        long objectId,
        OrdinaryFeaturePhoto photo,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_nativeOnly)
            {
                return await FindNativeAttachmentAsync(objectId, photo, cancellationToken).ConfigureAwait(false);
            }

            var client = CreateFeatureServerClient(_http, photo.Target);
            var source = new FeatureSource { ServiceId = photo.Target.ServiceId, LayerId = photo.Target.LayerId };
            var attachments = await client.ListAttachmentsAsync(
                new FeatureAttachmentListRequest { Source = source, ObjectId = objectId }, cancellationToken).ConfigureAwait(false);
            var matches = attachments.Where(item => StringComparer.Ordinal.Equals(item.Name, photo.FileName)).ToArray();
            if (matches.Length != 1)
            {
                return null;
            }

            if (matches[0].AttachmentId is not > 0)
            {
                return null;
            }

            var attachmentId = matches[0].AttachmentId.GetValueOrDefault();
            var attachment = await client.DownloadAttachmentAsync(new FeatureAttachmentDownloadRequest
            {
                Source = source,
                ObjectId = objectId,
                AttachmentId = attachmentId,
            }, cancellationToken).ConfigureAwait(false);
            await using var stream = attachment.Content;
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(hash), photo.Sha256) ? attachmentId : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is Honua.Sdk.Abstractions.HonuaException or HttpRequestException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Uploads a media file to a feature's <c>addAttachment</c> endpoint as a
    /// <c>multipart/form-data</c> POST. Call this after <see cref="SubmitAsync"/>
    /// returns the feature's object id, once per captured media attachment.
    /// </summary>
    /// <param name="objectId">Object id of the feature to attach the file to.</param>
    /// <param name="filePath">Local file-system path of the media to upload.</param>
    /// <param name="contentType">MIME type of the file; defaults to <c>application/octet-stream</c>.</param>
    /// <param name="target">Target service/layer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result with the server-assigned attachment object id on success.</returns>
    public Task<FeatureSyncResult> AddAttachmentAsync(
        long objectId,
        string filePath,
        string? contentType,
        GeoServicesTarget target,
        CancellationToken cancellationToken = default) =>
        AddAttachmentWithCheckpointAsync(objectId, filePath, contentType, target, null, cancellationToken);

    internal async Task<FeatureSyncResult> AddAttachmentWithCheckpointAsync(
        long objectId,
        string filePath,
        string? contentType,
        GeoServicesTarget target,
        Func<NativePhotoCommit?, Task>? beforeCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (_nativeOnly)
        {
            return await UploadNativeAttachmentAsync(target, objectId, filePath, contentType, beforeCommit, cancellationToken)
                .ConfigureAwait(false);
        }

        if (beforeCommit is not null)
        {
            await beforeCommit(null).ConfigureAwait(false);
        }

        using var fileStream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        using var uploadCts = UploadDeadline.Start(fileStream.Length, cancellationToken);
        var client = CreateFeatureServerClient(_uploadHttp, target);

        try
        {
            var result = await client.AddAttachmentAsync(new FeatureAttachmentAddRequest
            {
                Source = new FeatureSource { ServiceId = target.ServiceId, LayerId = target.LayerId },
                ObjectId = objectId,
                Name = Path.GetFileName(filePath),
                ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
                Content = fileStream
            }, uploadCts.Token).ConfigureAwait(false);
            return result.Succeeded
                ? new FeatureSyncResult(true, result.AttachmentId, null)
                : new FeatureSyncResult(false, result.AttachmentId,
                    result.Error?.Message ?? "Attachment was not added.", result.Error?.Code);
        }
        catch (HonuaFeatureServerException ex) when (IsDefinitiveAttachmentRejection((int)ex.StatusCode)
            || ((int)ex.StatusCode is 200 or 400 && IsDefinitiveAttachmentRejection(ex.GeoServicesErrorCode)))
        {
            return new FeatureSyncResult(false, null, ex.Message, ex.GeoServicesErrorCode ?? (int)ex.StatusCode)
            {
                DefinitiveEditRejection = true
            };
        }
        catch (HonuaFeatureServerException ex) when (ex.GeoServicesErrorCode is { } code)
        {
            return new FeatureSyncResult(false, null, ex.Message, code);
        }
        catch (HonuaFeatureServerException ex) when ((int)ex.StatusCode >= 400)
        {
            return new FeatureSyncResult(false, null, $"HTTP {(int)ex.StatusCode}: {ex.ResponseBody ?? ex.Message}", (int)ex.StatusCode);
        }
        catch (HonuaFeatureServerException ex)
        {
            return FeatureSyncResult.Fail(ex.Message);
        }
        catch (Honua.Sdk.Abstractions.HonuaException ex)
        {
            return FeatureSyncResult.Fail(ex.Message);
        }
        catch (JsonException ex)
        {
            return FeatureSyncResult.Fail($"Invalid response: {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            return FeatureSyncResult.Fail(ex.Message);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The upload timed out and its outcome is unknown. The caller can
            // verify whether the server stored it.
            return FeatureSyncResult.Fail(ex.Message);
        }
    }

    private static bool IsDefinitiveAttachmentRejection(int? code) =>
        code is 401 or 403 or 413 or 415 or 422 or 1006 or 1007 or 1011 or 3001 or 3004;
}
