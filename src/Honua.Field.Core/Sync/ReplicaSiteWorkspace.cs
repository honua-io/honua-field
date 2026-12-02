// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Sync;

/// <summary>The durable state of a worker's single-site replica update.</summary>
public enum ReplicaSiteState { Downloading, Ready, Saved, Uploading, Applied, Held, Removed }

/// <summary>A device copy of one site with its acknowledged generation and upload receipt.</summary>
public sealed record ReplicaSiteEdit(
    long ObjectId, string ReplicaId, long Generation, ReplicaSiteState State,
    string? SiteName = null, string? UploadId = null, string? ConflictId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectIdField = null);

/// <summary>The selected site's attributes and acknowledged generation from the same replica response.</summary>
public sealed record ReplicaSiteSnapshot(string ReplicaId, long Generation, string? SiteName, string ObjectIdField);

/// <summary>The server definitively rejected this payload before applying it.</summary>
public sealed class ReplicaSiteRejectedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Authenticated, ordinary-worker operations for a replica on one service and layer.</summary>
public interface IReplicaSiteTransport
{
    Task<ReplicaSiteSnapshot> DownloadSiteAsync(long objectId, ReplicaSiteEdit? previous, CancellationToken ct);
    Task<string?> UploadSiteAsync(ReplicaSiteEdit edit, CancellationToken ct);
}

/// <summary>Stores the replica, edit and retry identity in the encrypted Field database.</summary>
public sealed class ReplicaSiteWorkspace(
    string databasePath, string? encryptionKey, OrdinaryReplayScope scope,
    Func<bool> matchesScope, IReplicaSiteTransport transport) : SqliteStoreBase(databasePath, encryptionKey)
{
    // A second page opening the same previously unseen site must reuse its registration.
    private sealed class Registration
    {
        public int Users;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
    private static readonly Dictionary<(string, string, long), Registration> Registrations = [];
    private readonly string _registrationPath = Path.GetFullPath(databasePath);
    protected override string StoreDescription => "replica edit database";

    protected override async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS field_replica_site_edits (
                scope TEXT NOT NULL, object_id INTEGER NOT NULL, edit TEXT NOT NULL,
                PRIMARY KEY (scope, object_id));
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Resumes an existing local copy offline, or downloads the identified site.</summary>
    public async Task<ReplicaSiteEdit> OpenSiteAsync(long objectId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(objectId);
        EnsureScope();
        var edit = await ReadAsync(objectId, ct).ConfigureAwait(false);
        if (edit is { State: not ReplicaSiteState.Downloading })
        {
            EnsureScope();
            return edit;
        }
        return await DownloadAsync(objectId, null, ct).ConfigureAwait(false);
    }

    private async Task<ReplicaSiteEdit> DownloadAsync(long objectId, ReplicaSiteEdit? refresh, CancellationToken ct)
    {
        var key = (_registrationPath, scope.StorageKey(), objectId);
        Registration registration;
        lock (Registrations)
        {
            if (!Registrations.TryGetValue(key, out registration!))
                Registrations.Add(key, registration = new Registration());
            registration.Users++;
        }
        try
        {
            await registration.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var edit = await ReadAsync(objectId, ct).ConfigureAwait(false);
                EnsureScope();
                if (refresh is not null && refresh != edit)
                    throw new InvalidOperationException("Reopen the current site before refreshing.");
                if (refresh is not null || edit is null or { State: ReplicaSiteState.Downloading })
                {
                    var snapshot = await transport.DownloadSiteAsync(objectId, edit, ct).ConfigureAwait(false);
                    edit = await WriteAsync(edit, new(objectId, snapshot.ReplicaId, snapshot.Generation,
                        snapshot.SiteName is null ? ReplicaSiteState.Removed : ReplicaSiteState.Ready,
                        snapshot.SiteName, ObjectIdField: snapshot.ObjectIdField),
                        CancellationToken.None).ConfigureAwait(false);
                }
                EnsureScope();
                return edit;
            }
            finally { registration.Gate.Release(); }
        }
        finally
        {
            lock (Registrations)
            {
                if (--registration.Users == 0)
                {
                    Registrations.Remove(key);
                    registration.Gate.Dispose();
                }
            }
        }
    }

    /// <summary>Saves a new payload and retry identity before the worker leaves the page.</summary>
    public async Task<ReplicaSiteEdit> SaveAsync(ReplicaSiteEdit edit, string siteName, CancellationToken ct = default)
    {
        EnsureScope();
        ArgumentException.ThrowIfNullOrWhiteSpace(siteName);
        if (edit.State is not (ReplicaSiteState.Ready or ReplicaSiteState.Saved))
            throw new InvalidOperationException("This upload has already started.");
        return await WriteAsync(edit, edit with
        {
            State = ReplicaSiteState.Saved, SiteName = siteName, UploadId = Guid.NewGuid().ToString("D"),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Records an applied or held receipt, reusing the frozen payload after an uncertain response.</summary>
    public async Task<ReplicaSiteEdit> UploadAsync(ReplicaSiteEdit edit, CancellationToken ct = default)
    {
        EnsureScope();
        if (edit.State == ReplicaSiteState.Saved)
            edit = await WriteAsync(edit, edit with { State = ReplicaSiteState.Uploading }, ct).ConfigureAwait(false);
        if (edit.State != ReplicaSiteState.Uploading || await ReadAsync(edit.ObjectId, ct).ConfigureAwait(false) != edit)
            throw new InvalidOperationException("Reopen the current saved edit before uploading.");
        EnsureScope();
        string? conflictId;
        try { conflictId = await transport.UploadSiteAsync(edit, ct).ConfigureAwait(false); }
        catch (ReplicaSiteRejectedException)
        {
            await WriteAsync(edit, edit with { State = ReplicaSiteState.Saved }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        var result = await WriteAsync(edit, edit with
        {
            State = conflictId is null ? ReplicaSiteState.Applied : ReplicaSiteState.Held, ConflictId = conflictId,
        }, CancellationToken.None).ConfigureAwait(false);
        EnsureScope();
        return result;
    }

    /// <summary>Downloads subsequent server changes to an applied or removed site.</summary>
    public Task<ReplicaSiteEdit> RefreshSiteAsync(ReplicaSiteEdit edit, CancellationToken ct = default)
    {
        EnsureScope();
        if (edit.State is not (ReplicaSiteState.Applied or ReplicaSiteState.Removed))
            throw new InvalidOperationException("Reopen the current applied or removed site before refreshing.");
        return DownloadAsync(edit.ObjectId, edit, ct);
    }

    private void EnsureScope()
    {
        if (!matchesScope())
            throw new InvalidOperationException("Reconnect to the original layer and sign in with the original account.");
    }

    private async Task<ReplicaSiteEdit?> ReadAsync(long objectId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT edit FROM field_replica_site_edits WHERE scope = $scope AND object_id = $id;";
        cmd.Parameters.AddWithValue("$scope", scope.StorageKey());
        cmd.Parameters.AddWithValue("$id", objectId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json
            ? JsonSerializer.Deserialize(json, ReplicaSiteJson.Default.ReplicaSiteEdit) : null;
    }

    private async Task<ReplicaSiteEdit> WriteAsync(ReplicaSiteEdit? previous, ReplicaSiteEdit next, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = previous is null
            ? "INSERT OR IGNORE INTO field_replica_site_edits (scope, object_id, edit) VALUES ($scope, $id, $next);"
            : "UPDATE field_replica_site_edits SET edit = $next WHERE scope = $scope AND object_id = $id AND edit = $previous;";
        cmd.Parameters.AddWithValue("$scope", scope.StorageKey());
        cmd.Parameters.AddWithValue("$id", next.ObjectId);
        cmd.Parameters.AddWithValue("$next", JsonSerializer.Serialize(next, ReplicaSiteJson.Default.ReplicaSiteEdit));
        if (previous is not null)
            cmd.Parameters.AddWithValue("$previous", JsonSerializer.Serialize(previous, ReplicaSiteJson.Default.ReplicaSiteEdit));
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The saved replica edit changed. Reopen the site to continue.");
        return next;
    }
}

[JsonSerializable(typeof(ReplicaSiteEdit))]
[JsonSerializable(typeof(string))]
internal sealed partial class ReplicaSiteJson : JsonSerializerContext;
