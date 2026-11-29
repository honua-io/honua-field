// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Records;

namespace Honua.Field.Core.Storage;

/// <summary>Offline snapshot of snap paths for a single deployment, layer and account.</summary>
public sealed class DownloadedSnapCache(string directory)
{
    /// <summary>Returns the last complete snapshot saved for this scope.</summary>
    public async Task<SnapTarget[]> ReadAsync(OrdinaryReplayScope scope)
    {
        try
        {
            await using var file = File.OpenRead(PathFor(scope));
            return await JsonSerializer.DeserializeAsync(file, DownloadedSnapJson.Default.SnapTargetArray)
                .ConfigureAwait(false) ?? [];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Replaces the scope's snapshot after all paths have been written.</summary>
    public async Task SaveAsync(OrdinaryReplayScope scope, SnapTarget[] targets, CancellationToken cancellationToken)
    {
        var destination = PathFor(scope);
        Directory.CreateDirectory(directory);
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(file, targets, DownloadedSnapJson.Default.SnapTargetArray,
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string PathFor(OrdinaryReplayScope scope)
    {
        var key = JsonSerializer.Serialize(new[] {
            new Uri(scope.Target.BaseUrl.TrimEnd('/')).AbsoluteUri,
            new Uri(scope.NativeOrigin).AbsoluteUri,
            scope.Target.ServiceId,
            scope.Target.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            scope.Principal,
        }, DownloadedSnapJson.Default.StringArray);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(directory, hash + ".json");
    }
}

[JsonSerializable(typeof(SnapTarget[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class DownloadedSnapJson : JsonSerializerContext;
