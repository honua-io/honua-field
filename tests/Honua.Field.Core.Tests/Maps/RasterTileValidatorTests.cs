// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;
using Honua.Field.Core.Tests.Imaging;
using SkiaSharp;

namespace Honua.Field.Core.Tests.Maps;

public sealed class RasterTileValidatorTests
{
    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void AcceptsCompleteEncodedTilesAndRejectsDamagedCopies(SKEncodedImageFormat format)
    {
        var valid = SyntheticImage.TwoTone(256, 256, format);
        var validator = new RasterTileValidator();

        Assert.True(validator.Accept(valid));
        Assert.True(validator.Accept(valid.ToArray()));
        Assert.False(validator.Accept(valid[..(valid.Length / 2)]));
        Assert.False(validator.Accept([0, 1, 2, 3]));
        Assert.False(validator.Accept([]));
    }
}
