// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Grpc;
using NetTopologySuite.Geometries;
using Native = Honua.Sdk.Grpc.Models;

namespace Honua.Field.Core.Sync;

public sealed partial class GeoServicesFeatureSync
{
    private readonly ConcurrentDictionary<string, Lazy<NativeEndpoint>> _nativeEndpoints = new(StringComparer.Ordinal);
    private int _nativeChannelCreations;
    private int _disposed;

    internal int CachedNativeChannelCount => _nativeEndpoints.Count;

    internal int NativeChannelCreations => Volatile.Read(ref _nativeChannelCreations);

    /// <summary>Disposes cached native gRPC channel wrappers without disposing injected HTTP clients.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var key in _nativeEndpoints.Keys.ToArray())
        {
            if (_nativeEndpoints.TryRemove(key, out var lazy) && lazy.IsValueCreated)
            {
                lazy.Value.Dispose();
            }
        }
    }

    private Uri? GetNativeAddress(GeoServicesTarget target)
    {
        if (_grpcHttp is null || !Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https") || address.PathAndQuery != "/"
            || address.Fragment.Length != 0 || address.UserInfo.Length != 0)
        {
            return null;
        }

        if (_grpcDevelopmentBaseAddress is { IsAbsoluteUri: true } development
            && address.Scheme == Uri.UriSchemeHttp && development.Scheme == Uri.UriSchemeHttp
            && address.Host.Equals(development.Host, StringComparison.OrdinalIgnoreCase)
            && EndpointSecurity.IsDevelopmentLoopback(development)
            && development.PathAndQuery == "/" && development.Fragment.Length == 0 && development.UserInfo.Length == 0)
        {
            return development;
        }

        return address;
    }

    private Uri RequireNativeAddress(GeoServicesTarget target) =>
        GetNativeAddress(target) ?? throw new InvalidOperationException("This target requires an HTTP/2 Honua server origin.");

    private static string NormalizeNativeOrigin(Uri address) =>
        address.GetLeftPart(UriPartial.Authority);

    private HonuaGrpcClient GetNativeClient(Uri address) =>
        GetNativeEndpoint(address).Client;

    internal GrpcChannel GetOrCreateNativeChannel(Uri address) =>
        GetNativeEndpoint(address).Channel;

    private NativeEndpoint GetNativeEndpoint(Uri address)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var origin = NormalizeNativeOrigin(address);
        var lazy = _nativeEndpoints.GetOrAdd(
            origin,
            static (normalizedOrigin, self) => new Lazy<NativeEndpoint>(
                () => self.CreateNativeEndpoint(new Uri(normalizedOrigin, UriKind.Absolute)),
                LazyThreadSafetyMode.ExecutionAndPublication),
            this);

        NativeEndpoint endpoint;
        try
        {
            endpoint = lazy.Value;
        }
        catch
        {
            _nativeEndpoints.TryRemove(new KeyValuePair<string, Lazy<NativeEndpoint>>(origin, lazy));
            throw;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            _nativeEndpoints.TryRemove(new KeyValuePair<string, Lazy<NativeEndpoint>>(origin, lazy));
            endpoint.Dispose();
            throw new ObjectDisposedException(nameof(GeoServicesFeatureSync));
        }

        return endpoint;
    }

    private NativeEndpoint CreateNativeEndpoint(Uri normalizedAddress)
    {
        var channel = GrpcChannel.ForAddress(normalizedAddress, new GrpcChannelOptions { HttpClient = _grpcHttp });
        try
        {
            var client = new HonuaGrpcClient(channel, new HonuaGrpcClientOptions
            {
                Timeout = _grpcHttp is { Timeout: var timeout } && timeout != Timeout.InfiniteTimeSpan
                    ? timeout : TimeSpan.FromSeconds(100),
            });
            Interlocked.Increment(ref _nativeChannelCreations);
            return new NativeEndpoint(channel, client);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    private sealed record NativeEndpoint(GrpcChannel Channel, HonuaGrpcClient Client) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Client.Dispose();
            Channel.Dispose();
        }
    }

    private static FeatureSyncResult NativeUnavailable(string message) =>
        new(false, null, message, Attempts: 0) { DefinitiveEditRejection = true, AddNotDispatched = true };

    private static FeatureSyncResult NativeAddUnavailable() =>
        NativeUnavailable("This operation requires native Honua edits. Located records require a layer confirmed as WGS 84 (EPSG:4326).");

    private async Task<Native.LayerDescriptor> DescribeNativeLayerAsync(
        GeoServicesTarget target, CancellationToken cancellationToken)
    {
        var client = GetNativeClient(RequireNativeAddress(target));
        var response = await client.DescribeLayerAsync(new Native.DescribeLayerRequest
        {
            ServiceId = target.ServiceId,
            LayerId = target.LayerId,
        }, cancellationToken).ConfigureAwait(false);

        return response.Layer is { } layer && layer.LayerId == target.LayerId
            ? layer
            : throw new InvalidOperationException("The server did not return metadata for the requested layer.");
    }

    private static bool IsNativeWgs84(Native.SpatialReference? reference) =>
        reference is { Wkid: 4326, LatestWkid: 0 or 4326 } or { Wkid: 0, LatestWkid: 4326 };

    /// <summary>Downloads one native page inside the worker's WGS84 download envelope.</summary>
    public Task<InboxPage> QueryDownloadPageAsync(
        GeoServicesTarget target, int offset, int pageSize, LayerSyncScope selection, CancellationToken ct)
    {
        if (!selection.Enabled)
            return Task.FromResult(new InboxPage([], false, offset));
        var areas = selection.Areas;
        var filter = areas.Count == 0 ? null : new Native.SpatialFilter
        {
            Geometry = new Dictionary<string, object?>
            {
                ["xmin"] = areas.Min(area => area.MinLongitude),
                ["ymin"] = areas.Min(area => area.MinLatitude),
                ["xmax"] = areas.Max(area => area.MaxLongitude),
                ["ymax"] = areas.Max(area => area.MaxLatitude),
            },
            SpatialReference = new Native.SpatialReference { Wkid = 4326 },
            SpatialRelationship = Native.SpatialRelationship.Intersects,
        };
        return QueryNativePageAsync(target, offset, pageSize, selection.Where?.Where ?? "1=1", ct, filter);
    }

    private async Task<FeatureQueryResult> QueryAllNativeAsync(
        GeoServicesTarget target, string where, CancellationToken cancellationToken)
    {
        try
        {
            var records = new List<PulledRecord>();
            var offset = 0;
            for (var index = 0; index < 10_000; index++)
            {
                var page = await QueryNativePageAsync(target, offset, 1000, where, cancellationToken)
                    .ConfigureAwait(false);
                records.AddRange(page.Records);
                if (!page.HasMore)
                {
                    return new FeatureQueryResult(true, records, null);
                }

                offset = page.NextOffset;
            }

            return FeatureQueryResult.Fail("The server did not stop paging after 10000 pages.");
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            return FeatureQueryResult.Fail(ex.Message);
        }
    }

    private async Task<InboxPage> QueryNativePageAsync(
        GeoServicesTarget target, int offset, int pageSize, string where, CancellationToken cancellationToken,
        Native.SpatialFilter? filter = null)
    {
        var client = GetNativeClient(RequireNativeAddress(target));
        try
        {
            var response = await client.QueryFeaturesAsync(new Native.QueryFeaturesRequest
            {
                ServiceId = target.ServiceId,
                LayerId = target.LayerId,
                Where = string.IsNullOrWhiteSpace(where) ? "1=1" : where,
                SpatialFilter = filter,
#if HONUA_FIELD_ASSIGNED_PHOTO
                OutputCrs = new Native.SpatialReference { Wkid = 4326 },
                Fields = ["*"],
                IncludeGeometry = true,
                Offset = offset,
                Limit = pageSize,
#else
                OutSr = new Native.SpatialReference { Wkid = 4326 },
                OutFields = ["*"],
                ReturnGeometry = true,
                // The server orders paged reads by this layer's declared object ID.
                ResultOffset = offset,
                ResultRecordCount = pageSize,
#endif
            }, cancellationToken).ConfigureAwait(false);

            var records = new List<PulledRecord>(response.Features.Count);
            var objectIdField = string.IsNullOrEmpty(response.ObjectIdFieldName) ? DefaultObjectIdField : response.ObjectIdFieldName;
            foreach (var feature in response.Features)
            {
                if (feature.Id <= 0)
                {
                    throw new InvalidOperationException("The server returned a feature without an object ID.");
                }

                FieldGeoPoint? location = null;
                var geometry = feature.ToGeometry();
                if (geometry is Point { IsEmpty: false } point)
                {
                    if (!IsNativeWgs84(response.SpatialReference)
                        || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                    {
                        throw new InvalidOperationException("The server did not return a valid WGS 84 point.");
                    }

                    location = new FieldGeoPoint(point.Y, point.X);
                }

                var record = new FieldRecord
                {
                    RecordId = feature.Id.ToString(CultureInfo.InvariantCulture),
                    FormId = string.Empty,
                    Location = location,
                    Status = RecordStatus.Submitted,
                };
                foreach (var (name, value) in feature.Attributes)
                {
                    if (!name.Equals(objectIdField, StringComparison.OrdinalIgnoreCase))
                    {
                        record.Values[name] = value;
                    }
                }

                if (!string.IsNullOrEmpty(response.GlobalIdFieldName) && !string.IsNullOrEmpty(feature.GlobalId))
                {
                    record.Values[response.GlobalIdFieldName] = feature.GlobalId;
                }

                records.Add(new PulledRecord(feature.Id, record)
                {
                    Wgs84Geometry = IsNativeWgs84(response.SpatialReference) ? geometry : null,
                });
            }

            if (response.ExceededTransferLimit && records.Count == 0)
            {
                throw new InvalidOperationException("The server returned an empty page with a continuation flag.");
            }

            return new InboxPage(records, response.ExceededTransferLimit, checked(offset + records.Count));
        }
        catch (HonuaGrpcException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    private async Task<FeatureSyncResult> EditNativeAsync(
        GeoServicesTarget target, long objectId, FieldRecord? record, CancellationToken cancellationToken)
    {
        if (objectId <= 0 || GetNativeAddress(target) is not { } address)
        {
            return NativeUnavailable("A valid object ID and a native Honua server origin are required.");
        }

        Native.Feature? update = null;
        if (record is not null)
        {
            try
            {
                var feature = BuildGrpcFeature(record, includeGlobalId: false);
                update = new Native.Feature
                {
                    Id = objectId,
                    Attributes = feature.Attributes,
                    NtsGeometry = feature.NtsGeometry,
                };
            }
            catch (ArgumentException)
            {
                return AddEncodingFailure();
            }

            if (update.NtsGeometry is not null
                && !await HasWgs84LayerAsync(target, cancellationToken).ConfigureAwait(false))
            {
                return NativeUnavailable("Located edits require a layer confirmed as WGS 84 (EPSG:4326).");
            }
        }

        var client = GetNativeClient(address);
        try
        {
            var response = await client.ApplyEditsAsync(new Native.ApplyEditsRequest
            {
                ServiceId = target.ServiceId,
                LayerId = target.LayerId,
                Updates = update is null ? null : [update],
                Deletes = update is null ? [objectId] : null,
                RollbackOnFailure = true,
            }, cancellationToken).ConfigureAwait(false);

            var results = update is null ? response.DeleteResults : response.UpdateResults;
            var unexpected = update is null ? response.UpdateResults : response.DeleteResults;
            if (response.Error is not null || response.AddResults.Count != 0 || unexpected.Count != 0 || results.Count != 1)
            {
                return FeatureSyncResult.Fail("The server did not confirm the feature edit outcome.");
            }

            var edit = results[0];
            if (edit is { Success: true, Error: null } && edit.ObjectId == objectId)
            {
                return FeatureSyncResult.Ok(objectId);
            }

            return !edit.Success && (edit.ObjectId == 0 || edit.ObjectId == objectId) && edit.Error is { } error
                ? FeatureSyncResult.Fail(error.Message, error.Code) with { DefinitiveEditRejection = true }
                : FeatureSyncResult.Fail("The server returned an invalid feature edit result.");
        }
        catch (HonuaGrpcException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ex.InnerException is RpcException rpc && IsUnsupportedGrpcMethod(rpc)
                ? NativeUnavailable("This server does not support native feature edits.")
                : FeatureSyncResult.Fail(ex.Message);
        }
    }

    private async Task<long?> FindNativeAttachmentAsync(
        long objectId, OrdinaryFeaturePhoto photo, CancellationToken cancellationToken)
    {
        if (objectId <= 0 || GetNativeAddress(photo.Target) is not { } address)
        {
            return null;
        }

        var client = GetNativeClient(address);
        var parent = AttachmentParent(photo.Target, objectId);
        Native.AttachmentDescriptor? match = null;
        var pageToken = string.Empty;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await client.ListAttachmentsAsync(new Native.ListAttachmentsRequest
            {
                Parent = parent,
                PageToken = pageToken,
                PageSize = 100,
            }, cancellationToken).ConfigureAwait(false);
            foreach (var attachment in page.Attachments)
            {
                if (!StringComparer.Ordinal.Equals(attachment.Name, photo.FileName))
                {
                    continue;
                }

                if (match is not null)
                {
                    return null;
                }

                match = attachment;
            }

            pageToken = page.NextPageToken;
            if (pageToken.Length > 0 && (!seenTokens.Add(pageToken) || seenTokens.Count >= 1000))
            {
                return null;
            }
        }
        while (pageToken.Length > 0);

        if (match is not { AttachmentId: > 0 }
            || (photo.NativeCommit is { } commit && match.SizeBytes != commit.SizeBytes))
        {
            return null;
        }

        if (!match.Sha256.IsEmpty)
        {
            return MatchesPhotoHash(match.Sha256.Span, photo.Sha256) ? match.AttachmentId : null;
        }

        if (_signedDownloadHttp is null)
        {
            return null;
        }

        var result = await client.GetAttachmentUrlAsync(new Native.GetAttachmentUrlRequest
        {
            Parent = parent,
            AttachmentId = match.AttachmentId,
        }, cancellationToken).ConfigureAwait(false);
        if (result.Attachment is not { } descriptor
            || descriptor.AttachmentId != match.AttachmentId
            || !StringComparer.Ordinal.Equals(descriptor.Name, match.Name))
        {
            return null;
        }

        if (!descriptor.Sha256.IsEmpty)
        {
            return MatchesPhotoHash(descriptor.Sha256.Span, photo.Sha256) ? match.AttachmentId : null;
        }

        const string signedRoute = "/api/v1/attachments/downloads/";
        if (result.Url is not { IsAbsoluteUri: true, UserInfo.Length: 0, Fragment.Length: 0, Query.Length: 0 } url
            || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp
                && EndpointSecurity.IsDevelopmentLoopback(url)))
            || !url.AbsolutePath.StartsWith(signedRoute, StringComparison.Ordinal)
            || url.AbsolutePath.Length == signedRoute.Length
            || !url.AbsolutePath[signedRoute.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            || !url.GetLeftPart(UriPartial.Authority).Equals(address.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (_nativeReplay?.MatchesContext() == false)
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_signedDownloadHttp.Timeout);
        using var download = await _signedDownloadHttp.GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        download.EnsureSuccessStatusCode();
        await using var content = await download.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var hash = await SHA256.HashDataAsync(content, deadline.Token).ConfigureAwait(false);
        return MatchesPhotoHash(hash, photo.Sha256) ? match.AttachmentId : null;
    }

    private static bool MatchesPhotoHash(ReadOnlySpan<byte> hash, string expected) =>
        hash.Length == 32 && StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(hash), expected);

    private async Task<FeatureSyncResult> UploadNativeAttachmentAsync(
        GeoServicesTarget target, long objectId, string filePath, string? contentType,
        Func<NativePhotoCommit?, Task>? beforeCommit, CancellationToken cancellationToken)
    {
        if (objectId <= 0 || GetNativeAddress(target) is not { } address)
        {
            return NativeUnavailable("A valid object ID and a native Honua server origin are required.");
        }

        var checkpointing = false;
        var committing = false;
        try
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65536, useAsync: true);
            using var deadline = UploadDeadline.Start(file.Length, cancellationToken);
            var token = deadline.Token;
            var hash = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
            var parent = AttachmentParent(target, objectId);
            var name = Path.GetFileName(filePath);
            var mediaType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
            var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                target.ServiceId, target.LayerId.ToString(CultureInfo.InvariantCulture),
                objectId.ToString(CultureInfo.InvariantCulture), name, mediaType, Convert.ToHexString(hash),
            }, MobileRecordJsonContext.Default.StringArray)));

            var client = GetNativeClient(address);
            var begin = await client.BeginAttachmentUploadAsync(new Native.BeginAttachmentUploadRequest
            {
                Upload = new Native.AttachmentUpload
                {
                    Parent = parent,
                    Name = name,
                    ContentType = mediaType,
                    SizeBytes = file.Length,
                    Sha256 = hash,
                    IdempotencyKey = key,
                },
            }, token).ConfigureAwait(false);
            if (begin.Session is not { SessionId.Length: > 0, MaxChunkBytes: > 0 } session
                || session.NextOffsetBytes < 0 || session.NextOffsetBytes > file.Length)
            {
                return FeatureSyncResult.Fail("The server returned an invalid attachment upload session.");
            }

            file.Position = session.NextOffsetBytes;
            var buffer = new byte[(int)Math.Min(session.MaxChunkBytes, 256 * 1024)];
            while (file.Position < file.Length)
            {
                var offset = file.Position;
                var length = (int)Math.Min(buffer.Length, file.Length - offset);
                var chunk = buffer.AsMemory(0, length);
                await file.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                var uploaded = await client.UploadAttachmentChunkAsync(new Native.UploadAttachmentChunkRequest
                {
                    SessionId = session.SessionId,
                    OffsetBytes = offset,
                    Content = chunk,
                    Sha256 = SHA256.HashData(chunk.Span),
                }, token).ConfigureAwait(false);
                if (uploaded.Session is not { } progress || progress.SessionId != session.SessionId
                    || progress.NextOffsetBytes != file.Position)
                {
                    return FeatureSyncResult.Fail("The server did not confirm attachment upload progress.");
                }
            }

            // Begin and chunks only stage bytes. Persist verification state before publication.
            token.ThrowIfCancellationRequested();
            if (beforeCommit is not null)
            {
                var checkpoint = new NativePhotoCommit(session.SessionId, address, objectId, file.Length);
                if (_nativeReplay is { } replay)
                {
                    replay.BeforeAttachmentCommit = () => beforeCommit(checkpoint);
                }
                else
                {
                    checkpointing = true;
                    await beforeCommit(checkpoint).ConfigureAwait(false);
                    checkpointing = false;
                }
            }

            token.ThrowIfCancellationRequested();
            committing = true;
            return await CommitNativeAttachmentAsync(client, session.SessionId, name, file.Length,
                Convert.ToHexString(hash), token).ConfigureAwait(false);
        }
        catch (HonuaGrpcException ex) when (!checkpointing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_nativeReplay?.WasBlocked == true)
            {
                return FeatureSyncResult.Fail(ex.Message) with { ReplayBlocked = true, DefinitiveEditRejection = true };
            }

            return !committing && ex.InnerException is RpcException rpc && IsUnsupportedGrpcMethod(rpc)
                ? NativeUnavailable("This server does not support native attachment upload.")
                : FeatureSyncResult.Fail(ex.Message);
        }
        catch (OperationCanceledException) when (!checkpointing && !cancellationToken.IsCancellationRequested)
        {
            return FeatureSyncResult.Fail("The attachment upload timed out.");
        }
        catch (IOException) when (!checkpointing)
        {
            return FeatureSyncResult.Fail("The captured attachment could not be read.");
        }
        finally
        {
            if (_nativeReplay is { } replay)
            {
                replay.BeforeAttachmentCommit = null;
            }
        }
    }

    internal async Task<long?> RecoverNativeAttachmentCommitAsync(
        long objectId, OrdinaryFeaturePhoto photo, NativePhotoCommit commit, CancellationToken cancellationToken)
    {
        if (!_nativeOnly || objectId <= 0 || commit.ObjectId != objectId
            || string.IsNullOrWhiteSpace(commit.SessionId) || commit.SizeBytes < 0
            || GetNativeAddress(photo.Target) is not { } address || address != commit.Address)
        {
            return null;
        }

        try
        {
            using var deadline = UploadDeadline.Start(commit.SizeBytes, cancellationToken);
            var client = GetNativeClient(address);
            var result = await CommitNativeAttachmentAsync(client, commit.SessionId, photo.FileName,
                commit.SizeBytes, photo.Sha256, deadline.Token).ConfigureAwait(false);
            return result.ObjectId;
        }
        catch (HonuaGrpcException ex) when (ex.InnerException is RpcException
            { StatusCode: StatusCode.NotFound, Status.Detail: "The attachment operation could not be completed." })
        {
            // The upload store can expire its session even after publishing the attachment.
            cancellationToken.ThrowIfCancellationRequested();
            return await FindMatchingAttachmentAsync(objectId, photo, cancellationToken).ConfigureAwait(false);
        }
        catch (HonuaGrpcException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<FeatureSyncResult> CommitNativeAttachmentAsync(
        HonuaGrpcClient client, string sessionId, string name, long sizeBytes, string hash, CancellationToken cancellationToken)
    {
        var receipt = await client.CommitAttachmentUploadAsync(new Native.CommitAttachmentUploadRequest
        {
            SessionId = sessionId,
        }, cancellationToken).ConfigureAwait(false);
        return receipt.Attachment is { AttachmentId: > 0 } attachment
            && StringComparer.Ordinal.Equals(attachment.Name, name)
            && attachment.SizeBytes == sizeBytes
            && MatchesPhotoHash(attachment.Sha256.Span, hash)
            ? FeatureSyncResult.Ok(attachment.AttachmentId)
            : FeatureSyncResult.Fail("The server did not confirm the expected attachment.");
    }

    private static Native.AttachmentParent AttachmentParent(GeoServicesTarget target, long objectId) => new()
    {
        ServiceId = target.ServiceId,
        LayerId = target.LayerId,
        ObjectId = objectId,
    };
}
