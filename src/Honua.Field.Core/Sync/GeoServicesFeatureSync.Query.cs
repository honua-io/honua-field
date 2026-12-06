// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Sync;

public sealed partial class GeoServicesFeatureSync
{
    private sealed record QueryError(string Message, int? Code);

    private sealed record FeaturePage(IReadOnlyList<PulledRecord> Records, int RawCount, bool ExceededTransferLimit, QueryError? Error);

    /// <summary>
    /// Pulls existing features from the target layer's <c>query</c> endpoint and
    /// decodes them into <see cref="FieldRecord"/>s. This is the read side of
    /// bidirectional sync: where <see cref="SubmitAsync"/> pushes a record up,
    /// this fetches the server's current features so they can be merged into the
    /// local store and fed into conflict review.
    /// </summary>
    /// <remarks>
    /// Issues a <c>GET</c> with <c>f=json</c>, <c>outFields=*</c>,
    /// <c>returnGeometry=true</c> and the supplied <paramref name="where"/> clause,
    /// following server-side paging via <c>resultOffset</c>/<c>resultRecordCount</c>
    /// while the server reports <c>exceededTransferLimit</c>. A server
    /// <c>{"error":...}</c> response is returned as a failed
    /// <see cref="FeatureQueryResult"/> rather than thrown.
    /// </remarks>
    /// <param name="target">Target service/layer to query.</param>
    /// <param name="where">SQL-style filter; defaults to <c>1=1</c> (all features).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decoded features, or a failure describing the problem.</returns>
    public async Task<FeatureQueryResult> QueryAsync(
        GeoServicesTarget target,
        string where = "1=1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_nativeOnly)
        {
            return await QueryAllNativeAsync(target, where, cancellationToken).ConfigureAwait(false);
        }

        var effectiveWhere = string.IsNullOrWhiteSpace(where) ? "1=1" : where;

        var records = new List<PulledRecord>();
        var offset = 0;
        const int pageSize = 1000;
        const string ObjectIdOrderField = DefaultObjectIdField;

        // Hard upper bound on pages followed in a single pull. A server that always
        // reports exceededTransferLimit (a misbehaving/old server that ignores
        // resultOffset, or a pathologically large layer) would otherwise loop
        // forever and exhaust device memory accumulating records. 10k pages ×
        // 1k = 10M features is far beyond any realistic on-device pull, so hitting
        // it means the server is not paging correctly — fail with a clear error
        // rather than OOM the app.
        const int maxPages = 10_000;
        var pagesFetched = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (pagesFetched++ >= maxPages)
            {
                return FeatureQueryResult.Fail(
                    $"Server did not stop paging after {maxPages.ToString(CultureInfo.InvariantCulture)} pages " +
                    $"({records.Count.ToString(CultureInfo.InvariantCulture)} features pulled); aborting to bound memory. " +
                    "The layer's query endpoint may be ignoring resultOffset/orderByFields.");
            }

            var query = new Dictionary<string, string?>
            {
                ["f"] = "json",
                ["where"] = effectiveWhere,
                ["outFields"] = "*",
                ["returnGeometry"] = "true",
                // resultOffset paging is only well-defined under a stable sort: the
                // GeoServices REST spec requires orderByFields, otherwise the server may
                // return rows in an arbitrary/changing order across pages and a
                // layer larger than the page size can silently skip or double-count
                // features. Order by the object-id field (this product's layers key
                // on "objectid"; service field references are case-insensitive in the
                // SQL order-by, so this is stable against OBJECTID too).
                ["orderByFields"] = ObjectIdOrderField,
                ["resultOffset"] = offset.ToString(CultureInfo.InvariantCulture),
                ["resultRecordCount"] = pageSize.ToString(CultureInfo.InvariantCulture),
            };

            var url = $"{target.QueryUrl}?{BuildQueryString(query)}";

            string body;
            try
            {
                using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return FeatureQueryResult.Fail($"HTTP {(int)response.StatusCode}: {body}", (int)response.StatusCode);
                }
            }
            catch (HttpRequestException ex)
            {
                return FeatureQueryResult.Fail(ex.Message);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A TaskCanceledException whose token is NOT the caller's is an
                // HttpClient request timeout, not a user cancel. Surface it as a
                // failed pull (matching SubmitAsync/AddAttachmentAsync/PostEditsAsync)
                // so the caller reports a sync error and can retry, rather than
                // silently treating the aborted pull as a deliberate cancellation.
                return FeatureQueryResult.Fail(ex.Message);
            }

            FeaturePage page;
            try
            {
                page = ParseQueryPage(body);
            }
            catch (JsonException ex)
            {
                return FeatureQueryResult.Fail($"Invalid response: {ex.Message}");
            }

            if (page.Error is { } err)
            {
                return FeatureQueryResult.Fail(err.Message, err.Code);
            }

            records.AddRange(page.Records);

            // Advance and break on the raw feature count the server returned, not
            // the decoded count: DecodeFeature drops features lacking a recognized
            // object id, so paging on Records.Count would re-fetch the dropped
            // boundary features and could truncate early when a page decodes to
            // zero rows but still reports exceededTransferLimit.
            if (!page.ExceededTransferLimit || page.RawCount == 0)
            {
                break;
            }

            offset += page.RawCount;
        }

        return new FeatureQueryResult(true, records, null);
    }

    /// <summary>
    /// Fetches a single ordered page of features at <paramref name="offset"/> using
    /// <c>resultOffset</c>, <c>resultRecordCount</c>, and <c>orderByFields=objectid</c>,
    /// shaped as an <see cref="InboxPage"/> for <see cref="PagedInboxPull"/>.
    /// Throws <see cref="InvalidOperationException"/> on transport, JSON, or server
    /// error so <see cref="PagedInboxPull"/> pauses cleanly at the current cursor.
    /// </summary>
    /// <param name="target">Target service/layer to query.</param>
    /// <param name="offset">Zero-based feature offset to request.</param>
    /// <param name="pageSize">Maximum features to fetch in this page.</param>
    /// <param name="where">SQL-style filter; defaults to <c>1=1</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decoded page and continuation cursor metadata.</returns>
    public async Task<InboxPage> QueryPageAsync(
        GeoServicesTarget target,
        int offset,
        int pageSize = 100,
        string where = "1=1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        if (_nativeOnly)
        {
            return await QueryNativePageAsync(target, offset, pageSize, where, cancellationToken).ConfigureAwait(false);
        }

        var effectiveWhere = string.IsNullOrWhiteSpace(where) ? "1=1" : where;
        var query = new Dictionary<string, string?>
        {
            ["f"] = "json",
            ["where"] = effectiveWhere,
            ["outFields"] = "*",
            ["returnGeometry"] = "true",
            ["orderByFields"] = DefaultObjectIdField,
            ["resultOffset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["resultRecordCount"] = pageSize.ToString(CultureInfo.InvariantCulture),
        };

        var url = $"{target.QueryUrl}?{BuildQueryString(query)}";
        string body;
        try
        {
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {body}");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }

        FeaturePage page;
        try
        {
            page = ParseQueryPage(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid response: {ex.Message}", ex);
        }

        if (page.Error is { } err)
        {
            throw new InvalidOperationException(err.Message);
        }

        var hasMore = page.ExceededTransferLimit && page.RawCount > 0;
        var nextOffset = offset + page.RawCount;
        return new InboxPage(page.Records, hasMore, nextOffset);
    }

    private static string BuildQueryString(IReadOnlyDictionary<string, string?> parameters)
    {
        var pairs = parameters
            .Where(p => p.Value is not null)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}");
        return string.Join('&', pairs);
    }
}
