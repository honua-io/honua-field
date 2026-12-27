// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Honua.Field.Core.Enterprise;
using Honua.Sdk.Field.Records;
using Honua.Sdk.GeoServices.FeatureServer;
using NetTopologySuite.Geometries;

namespace Honua.Field.Core.Sync;

/// <summary>Identifies the GeoServices Feature Server layer a record submits to.</summary>
/// <param name="BaseUrl">Server base URL, e.g. <c>http://10.0.2.2:18080</c>.</param>
/// <param name="ServiceId">Feature service id.</param>
/// <param name="LayerId">Layer id within the service.</param>
public sealed record GeoServicesTarget(string BaseUrl, string ServiceId, int LayerId)
{
    /// <summary>The full applyEdits endpoint URL for this target.</summary>
    public string ApplyEditsUrl =>
        $"{BaseUrl.TrimEnd('/')}/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits";

    /// <summary>The full query endpoint URL for this target (used to pull features).</summary>
    public string QueryUrl =>
        $"{BaseUrl.TrimEnd('/')}/rest/services/{ServiceId}/FeatureServer/{LayerId}/query";

    /// <summary>The full addAttachment endpoint URL for a feature on this target.</summary>
    /// <param name="objectId">Object id of the feature the attachment belongs to.</param>
    public string AttachmentUrl(long objectId) =>
        $"{BaseUrl.TrimEnd('/')}/rest/services/{ServiceId}/FeatureServer/{LayerId}/{objectId.ToString(CultureInfo.InvariantCulture)}/addAttachment";
}

/// <summary>Result of submitting a record to the server.</summary>
/// <param name="Success">Whether the edit was applied.</param>
/// <param name="ObjectId">Server-assigned object id, when successful.</param>
/// <param name="Error">Error message, when not successful.</param>
/// <param name="ErrorCode">Server error code, when not successful.</param>
/// <param name="Attempts">Number of attempts made (including retries).</param>
public sealed record FeatureSyncResult(bool Success, long? ObjectId, string? Error, int? ErrorCode = null, int Attempts = 1)
{
    /// <summary>The server confirmed a validation rejection before applying the edit.</summary>
    public bool CanCorrectSubmission { get; init; }

    /// <summary>Builds a successful result for the given server object id.</summary>
    /// <param name="objectId">The server-assigned object id, when known.</param>
    public static FeatureSyncResult Ok(long? objectId) => new(true, objectId, null);

    /// <summary>Builds a failed result carrying the error message and optional code.</summary>
    /// <param name="error">The failure message.</param>
    /// <param name="code">The server/HTTP error code, when known.</param>
    public static FeatureSyncResult Fail(string error, int? code = null) => new(false, null, error, code);

    /// <summary>The server explicitly rejected this edit without assigning an object ID.</summary>
    public bool DefinitiveEditRejection { get; init; }

    /// <summary>Feature encoding failed before an add request could be sent.</summary>
    public bool AddNotDispatched { get; init; }

    /// <summary>The local destination or authenticated identity blocked this replay.</summary>
    public bool ReplayBlocked { get; init; }

    /// <summary>
    /// A single one-line description of this result's failure (message plus code when
    /// present), suitable for surfacing in the sync center; empty when successful.
    /// </summary>
    public string FailureDescription => Success
        ? string.Empty
        : ErrorCode is { } code
            ? $"{Error ?? "Upload was rejected."} (code {code.ToString(CultureInfo.InvariantCulture)})"
            : Error ?? "Upload was rejected.";
}

/// <summary>
/// A single feature pulled back from the server, decoded into a portable
/// <see cref="FieldRecord"/> plus the layer object id that identifies it remotely.
/// This inverts the submit encoding (service attributes -> Values, point geometry ->
/// Location) so a pulled feature can flow into the same conflict/merge model as a
/// locally captured record.
/// </summary>
/// <param name="ObjectId">The layer object id of the feature on the server.</param>
/// <param name="Record">The decoded record (attributes as Values, geometry as Location).</param>
public sealed record PulledRecord(long ObjectId, FieldRecord Record)
{
    /// <summary>The original WGS 84 geometry returned by the native query, when available.</summary>
    public Geometry? Wgs84Geometry { get; init; }
}

/// <summary>
/// Result of a <see cref="GeoServicesFeatureSync.QueryAsync"/> pull. On success
/// <see cref="Records"/> carries the decoded features (paging already followed);
/// on failure <see cref="Error"/> describes the server/transport problem and
/// <see cref="Records"/> is empty. A server <c>{"error":...}</c> response surfaces
/// here as a failure rather than an exception.
/// </summary>
/// <param name="Success">Whether the query completed.</param>
/// <param name="Records">The decoded features, when successful.</param>
/// <param name="Error">Error message, when not successful.</param>
/// <param name="ErrorCode">Server/HTTP error code, when not successful.</param>
public sealed record FeatureQueryResult(bool Success, IReadOnlyList<PulledRecord> Records, string? Error, int? ErrorCode = null)
{
    /// <summary>An empty successful result.</summary>
    public static FeatureQueryResult Empty { get; } = new(true, [], null);

    /// <summary>Builds a failed result with no records.</summary>
    public static FeatureQueryResult Fail(string error, int? code = null) => new(false, [], error, code);
}

/// <summary>
/// Controls automatic retry of transient submission failures (server-side write
/// contention on a feature, HTTP 5xx/429/408, transient network errors). Field
/// submissions are concurrent and contend on shared rows, so a single attempt
/// can fail transiently; retrying with backoff lets the submission succeed
/// instead of surfacing a spurious error to the user. Permanent failures
/// (feature-not-found, auth, validation) are never retried.
/// </summary>
/// <param name="MaxAttempts">Total attempts, including the first. Defaults to 4.</param>
/// <param name="BaseDelay">Base backoff delay; grows exponentially with jitter.</param>
public sealed record FeatureSyncRetryPolicy(int MaxAttempts = 4, TimeSpan BaseDelay = default)
{
    /// <summary>The effective base delay (defaults to 150ms when unset).</summary>
    public TimeSpan EffectiveBaseDelay => BaseDelay == default ? TimeSpan.FromMilliseconds(150) : BaseDelay;

    /// <summary>The default policy (4 attempts, 150ms base backoff).</summary>
    public static FeatureSyncRetryPolicy Default { get; } = new();

    /// <summary>A policy that never retries (single attempt).</summary>
    public static FeatureSyncRetryPolicy None { get; } = new(MaxAttempts: 1);

    /// <summary>
    /// Substrings (case-insensitive) in a server error message that mark a
    /// failure as permanent when no explicit per-feature error code applies
    /// (e.g. legacy or third-party GeoServices servers).
    /// </summary>
    internal static readonly string[] PermanentMessagePatterns =
        ["not found", "does not exist", "invalid", "unauthorized", "forbidden", "permission", "not allowed", "not supported"];
}

/// <summary>
/// Submits a captured <see cref="FieldRecord"/> to a Honua or GeoServices REST
/// Feature Server via <c>applyEdits</c>. Record values become
/// feature attributes and <see cref="FieldRecord.Location"/> becomes the point
/// geometry. The <see cref="HttpClient"/> is injected (the host configures the
/// base address, the <c>X-API-Key</c>/token auth header, and the platform
/// handler), so this is portable and unit-testable. Transient failures are
/// retried per the <see cref="FeatureSyncRetryPolicy"/>.
/// </summary>
public sealed partial class GeoServicesFeatureSync : IDisposable
{
    /// <summary>
    /// This product's default object-id field name. Service field references are
    /// case-insensitive, so this is stable against <c>OBJECTID</c> too.
    /// </summary>
    private const string DefaultObjectIdField = "objectid";

    /// <summary>
    /// The attribute name a feature's client-generated GlobalID is written under on
    /// an <c>add</c>. This is the at-most-once idempotency key: a stable id the
    /// client derives once (from the record's <see cref="FieldRecord.RecordId"/>)
    /// and re-sends on every (re)attempt, so a lost-response add that actually
    /// committed is recognised by the server on the retry instead of inserting a
    /// second feature. Paired with <c>useGlobalIds=true</c> on the request, this is
    /// the GeoServices REST shape a server dedupes on (server-side dedupe on this
    /// key is the matching honua-server follow-up; see the PR notes).
    /// </summary>
    private const string DefaultGlobalIdField = "globalid";

    /// <summary>
    /// Namespace for the deterministic (RFC 4122 v5) GlobalID derived from a
    /// record id. Fixed so the same <see cref="FieldRecord.RecordId"/> always maps
    /// to the same GlobalID — across retries, app restarts, and re-edits — without
    /// having to persist a separate key (the record id is already durably stored).
    /// </summary>
    private static readonly Guid IdempotencyNamespace = new("9f1d2c3b-4a5e-46f7-8a9b-0c1d2e3f4a5b");

    private readonly HttpClient _http;
    private readonly HttpClient _uploadHttp;
    private readonly FeatureSyncRetryPolicy _retry;
    private readonly HttpClient? _grpcHttp;
    private readonly bool _nativeOnly;
    private readonly OrdinaryReplayRequest? _nativeReplay;
    private readonly bool _useAmbientNativeReplay;
    private readonly HttpClient? _signedDownloadHttp;
    private readonly Uri? _grpcDevelopmentBaseAddress;

    private OrdinaryReplayRequest? ActiveNativeReplay =>
        _nativeReplay ?? (_useAmbientNativeReplay ? OrdinaryReplayRequest.Current : null);

    /// <summary>Creates the sync client over a configured HTTP client.</summary>
    /// <param name="http">HTTP client (base address/auth headers set by the host).</param>
    /// <param name="retryPolicy">Retry policy; defaults to <see cref="FeatureSyncRetryPolicy.Default"/>.</param>
    /// <param name="uploadHttp">
    /// Optional dedicated client for large attachment bodies. Its
    /// <see cref="HttpClient.Timeout"/> MUST be long (ideally
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) because
    /// <see cref="AddAttachmentAsync"/> bounds the upload with its own
    /// size-derived per-request deadline instead — a short total timeout on this
    /// client would defeat that and abort large media on slow links. Defaults to
    /// <paramref name="http"/> when not supplied (e.g. in tests).
    /// </param>
    /// <param name="grpcHttp">Optional HTTP/2 client for native feature adds. Defaults to the authenticated HTTP client.</param>
    /// <param name="grpcDevelopmentBaseAddress">Optional alternate cleartext HTTP/2 port on the same development host.</param>
    /// <param name="preferGrpc">Whether compatibility consumers should try native gRPC first for adds.</param>
    /// <param name="nativeOnly">Require the native Honua service for all feature operations.</param>
    /// <param name="signedDownloadHttp">An anonymous client with redirects disabled for signed Honua attachment downloads.</param>
    /// <param name="nativeReplay">Optional per-operation replay authorization and checkpoint.</param>
    /// <param name="useAmbientNativeReplay">
    /// When true and <paramref name="nativeReplay"/> is null, reads the per-operation replay context from
    /// <see cref="OrdinaryReplayRequest.EnterAmbient"/> so one sync instance and its gRPC channel can be reused across calls.
    /// </param>
    public GeoServicesFeatureSync(
        HttpClient http,
        FeatureSyncRetryPolicy? retryPolicy = null,
        HttpClient? uploadHttp = null,
        HttpClient? grpcHttp = null,
        Uri? grpcDevelopmentBaseAddress = null,
        bool preferGrpc = true,
        bool nativeOnly = false,
        HttpClient? signedDownloadHttp = null,
        OrdinaryReplayRequest? nativeReplay = null,
        bool useAmbientNativeReplay = false)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _uploadHttp = uploadHttp ?? _http;
        _retry = retryPolicy ?? FeatureSyncRetryPolicy.Default;
        _nativeOnly = nativeOnly;
        _nativeReplay = nativeReplay;
        _useAmbientNativeReplay = useAmbientNativeReplay;
        _signedDownloadHttp = signedDownloadHttp;
        _grpcHttp = (nativeOnly || preferGrpc) ? grpcHttp ?? _http : null;
        _grpcDevelopmentBaseAddress = grpcDevelopmentBaseAddress;
    }

    /// <summary>
    /// The stable, client-generated GlobalID used as the at-most-once idempotency
    /// key for adding this record. It is a deterministic function of the record's
    /// <see cref="FieldRecord.RecordId"/>, so it is identical on every (re)attempt,
    /// after a restart, and after the entry is rehydrated from storage — no extra
    /// persistence is needed beyond the record id itself. Returned in brace-delimited GUID
    /// format (<c>{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}</c>).
    /// </summary>
    /// <param name="record">The record whose stable GlobalID is wanted.</param>
    /// <returns>The deterministic GlobalID for the record.</returns>
    public static string GlobalIdFor(FieldRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return GlobalIdFor(record.RecordId);
    }

    /// <summary>
    /// The stable client GlobalID for a record id. See <see cref="GlobalIdFor(FieldRecord)"/>.
    /// </summary>
    /// <param name="recordId">The stable record id to derive the GlobalID from.</param>
    /// <returns>The deterministic GlobalID for the record id.</returns>
    public static string GlobalIdFor(string recordId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordId);
        return DeterministicGuid(IdempotencyNamespace, recordId).ToString("B").ToUpperInvariant();
    }

    private static HonuaFeatureServerClient CreateFeatureServerClient(HttpClient http, GeoServicesTarget target) =>
        new(http, new HonuaFeatureServerClientOptions { RootAddress = new Uri(target.BaseUrl, UriKind.Absolute) });

    private static bool IsRetryable(FeatureSyncResult result, bool idempotent)
    {
        // HTTP-level failures carry their status as the code: only 408/429/5xx
        // are transient; other 4xx (auth/validation) are permanent.
        if (result.ErrorCode is >= 400 and < 600 and var http)
        {
            // For a non-idempotent add a 408/429/5xx is ambiguous — the write may
            // have committed before the failure response (e.g. 502-after-commit),
            // so retrying risks a duplicate feature. Only idempotent update/delete
            // are auto-retried at the HTTP level.
            if (!idempotent)
            {
                return false;
            }

            return http is 408 or 429 or (>= 500 and <= 599);
        }

        // Explicit Honua Server per-feature edit error codes (honua-server#12522):
        // 1003 (RolledBack) and 3003 (Locked) are transient contention and safe to retry;
        // 1000 (Unclassified), 1006 (legacy validation), 1007 (AccessDenied), 1011 (NotFound),
        // 3001 (InvalidObjectId), 3002 (UpdateConflict), 3004 (ValidationFailed), and
        // 3005 (CommitOutcomeUnknown) are permanent or ambiguous and must never be retried.
        if (result.ErrorCode is 1003 or 3003)
        {
            return true;
        }

        if (result.ErrorCode is 1000 or 1006 or 1007 or 1011 or 3001 or 3002 or 3004 or 3005)
        {
            return false;
        }

        // Application/per-edit failures with other codes: permanent when the message says so
        // (e.g. "feature not found"); otherwise treat as transient contention.
        var message = result.Error ?? string.Empty;
        return !FeatureSyncRetryPolicy.PermanentMessagePatterns.Any(
            p => message.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private TimeSpan BackoffDelay(int attempt)
    {
        if (_retry.EffectiveBaseDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // Exponential backoff with full jitter.
        var max = _retry.EffectiveBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * max);
    }

    /// <summary>
    /// Computes an RFC 4122 §4.3 name-based (version 5, SHA-1) UUID from a namespace
    /// and a name. Deterministic, so it yields a stable GlobalID for a given record
    /// id without storing one.
    /// </summary>
    private static Guid DeterministicGuid(Guid ns, string name)
    {
        var nsBytes = ns.ToByteArray();
        SwapGuidByteOrder(nsBytes); // .NET's Guid byte layout -> RFC big-endian
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);

        var input = new byte[nsBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(nsBytes, 0, input, 0, nsBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, input, nsBytes.Length, nameBytes.Length);

        var hash = System.Security.Cryptography.SHA1.HashData(input);

        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50); // version 5
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80); // RFC 4122 variant

        SwapGuidByteOrder(guidBytes); // RFC big-endian -> .NET Guid byte layout
        return new Guid(guidBytes);
    }

    private static void SwapGuidByteOrder(byte[] guid)
    {
        (guid[0], guid[3]) = (guid[3], guid[0]);
        (guid[1], guid[2]) = (guid[2], guid[1]);
        (guid[4], guid[5]) = (guid[5], guid[4]);
        (guid[6], guid[7]) = (guid[7], guid[6]);
    }
}
