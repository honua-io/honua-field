// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Honua.Field.Core.Field;

/// <summary>
/// Shared value-coercion helpers for comparing portable field values. Form
/// values arrive as loosely typed <see cref="object"/>s (a number may be an
/// <see cref="int"/>, a <see cref="double"/>, or a numeric string), so equality
/// and ordering need consistent coercion. Used by both the form runtime
/// (visibility evaluation) and the conflict detector so they agree on whether
/// two values are "the same".
/// </summary>
internal static class FieldValues
{
    /// <summary>Loosely-typed equality: numeric when both coerce to finite numbers, else case-insensitive text.</summary>
    public static bool AreEqual(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if ((left is double ld && double.IsNaN(ld)) || (left is float lf && float.IsNaN(lf)) ||
            (right is double rd && double.IsNaN(rd)) || (right is float rf && float.IsNaN(rf)))
        {
            return false;
        }

        if (TryAsDouble(left, out var l) && TryAsDouble(right, out var r))
        {
            return l == r || Math.Abs(l - r) < 0.000001;
        }

        return string.Equals(ToText(left), ToText(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Attempts to coerce a value to a finite <see cref="double"/>.</summary>
    public static bool TryAsDouble(object? value, out double parsed)
    {
        switch (value)
        {
            case null:
                parsed = default;
                return false;
            case double d:
                parsed = d;
                return double.IsFinite(d);
            case float f:
                parsed = f;
                return float.IsFinite(f);
            case decimal m:
                parsed = (double)m;
                return true;
            case int i:
                parsed = i;
                return true;
            case long l:
                parsed = l;
                return true;
            default:
                return double.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture,
                    out parsed) && double.IsFinite(parsed);
        }
    }

    /// <summary>Renders a value to its invariant text form.</summary>
    public static string ToText(object? value) => value switch
    {
        null => string.Empty,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
