// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;

namespace Honua.Field.Core.Enterprise;

/// <summary>
/// Scrubs secrets out of free-form audit detail strings before they are persisted
/// (BACKLOG E3). Tokens, passwords, keys and bearer credentials must never land in
/// the durable audit trail. The scrubber is conservative: it redacts on a match
/// rather than trying to preserve the value, since an over-redacted audit note is
/// always preferable to a leaked credential at rest.
/// </summary>
public static partial class SecretScrubber
{
    /// <summary>Placeholder substituted for a redacted secret.</summary>
    public const string Redacted = "***REDACTED***";

    // URL userinfo credentials, including passwords containing '@' (e.g. postgres://user:p@ss@host/db).
    [GeneratedRegex(
        @"(?i)\b(?<scheme>[a-z][a-z0-9+.-]{0,31}://)(?<userinfo>[^/?#\s""'\\]+@)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex UrlUserInfo();

    // key=value / key: value where the key names a sensitive field (including JSON and escaped-JSON quotes).
    [GeneratedRegex(
        @"(?i)(?<keyQuote>\\?[""']?)(?<key>\b(?:password|passwd|pwd|secret|token|access[_-]?token|refresh[_-]?token|api[_-]?key|apikey|authorization|auth|bearer|client[_-]?secret|private[_-]?key)\b)\k<keyQuote>(?<sep>\s*[:=]\s*|\s+)(?:(?<valQuote>\\"")(?:[^""\\]|\\[^""])*\\""|(?<valQuote>\\')(?:[^'\\]|\\[^'])*\\'|(?<valQuote>"")(?:[^""\\]|\\.)*""|(?<valQuote>')(?:[^'\\]|\\.)*'|[^\s""',;\\}\]]+)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex KeyValueSecret();

    // Bearer <token> or Basic <credentials> (including user:pass) in an Authorization-style value.
    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[^\s""',;\\]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex SchemeToken();

    // JWT-shaped tokens (three base64url segments).
    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex JwtToken();

    /// <summary>
    /// Returns <paramref name="value"/> with any embedded secrets replaced by
    /// <see cref="Redacted"/>. Null/blank input is returned unchanged.
    /// </summary>
    /// <param name="value">Free-form text that may contain secrets.</param>
    /// <returns>The scrubbed text.</returns>
    public static string? Scrub(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return ScrubCore(value, static input =>
        {
            var scrubbed = UrlUserInfo().Replace(input, static m => $"{m.Groups["scheme"].Value}{Redacted}@");
            scrubbed = SchemeToken().Replace(scrubbed, static m => $"{m.Groups[1].Value} {Redacted}");
            scrubbed = JwtToken().Replace(scrubbed, Redacted);
            scrubbed = KeyValueSecret().Replace(
                scrubbed,
                static m =>
                {
                    var keyQuote = m.Groups["keyQuote"].Value;
                    var valQuote = m.Groups["valQuote"].Value;
                    return $"{keyQuote}{m.Groups["key"].Value}{keyQuote}{m.Groups["sep"].Value}{valQuote}{Redacted}{valQuote}";
                });
            return scrubbed;
        });
    }

    internal static string ScrubCore(string value, Func<string, string> transform)
    {
        try
        {
            return transform(value);
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed: an over-redacted audit note is always preferable to
            // crashing a caller or persisting an unredacted secret.
            return Redacted;
        }
    }
}
