// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Forms;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Forms;

/// <summary>Field runtime session extensions over <see cref="PublishedFormPackage"/>.</summary>
public static class PublishedFormPackageExtensions
{
    /// <summary>Starts a new record with the form's defaults, repeat bounds, and expression runtime.</summary>
    public static FormSession CreateSession(this PublishedFormPackage package, string recordId)
    {
        ArgumentNullException.ThrowIfNull(package);
        return FormSession.CreatePublished(package.Definition, recordId, package.RepeatBounds, package.Defaults, package.Expressions);
    }

    internal static FormSession OpenRecord(this PublishedFormPackage package, FieldRecord record)
    {
        ArgumentNullException.ThrowIfNull(package);
        return FormSession.OpenPublished(package.Definition, record, package.RepeatBounds, package.Expressions, defaults: package.Defaults);
    }
}
