// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Storage;

public sealed class MediaStorageGuardTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("field-media-guard-");

    [Fact]
    public async Task CopyBoundedAsync_copies_files_within_limit_and_rejects_oversized_seekable_streams()
    {
        var destOk = Path.Combine(_root.FullName, "ok.bin");
        await using (var okStream = new MemoryStream(new byte[1024]))
        {
            var written = await MediaStorageGuard.CopyBoundedAsync(okStream, destOk, maxBytes: 1024);
            Assert.Equal(1024, written);
            Assert.True(File.Exists(destOk));
            Assert.Equal(1024, new FileInfo(destOk).Length);
        }

        var destTooBig = Path.Combine(_root.FullName, "too-big.bin");
        await using var oversized = new MemoryStream(new byte[1025]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MediaStorageGuard.CopyBoundedAsync(oversized, destTooBig, maxBytes: 1024));
        Assert.False(File.Exists(destTooBig));
    }

    [Fact]
    public async Task CopyBoundedAsync_deletes_partial_file_when_non_seekable_stream_exceeds_limit()
    {
        var dest = Path.Combine(_root.FullName, "streamed-too-big.bin");
        await using var source = new NonSeekableStream(new byte[2048]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MediaStorageGuard.CopyBoundedAsync(source, dest, maxBytes: 1024));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void CleanupOrphans_removes_only_unreferenced_expired_files_and_preserves_all_referenced_media()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var oldTime = now.AddHours(-3).UtcDateTime;
        var recentTime = now.AddMinutes(-10).UtcDateTime;

        string WriteFile(string name, int bytes, DateTime mtimeUtc)
        {
            var path = Path.Combine(_root.FullName, name);
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, mtimeUtc);
            return path;
        }

        var mediaFile = WriteFile("record-media.jpg", 100, oldTime);
        var ordinaryPhotoFile = WriteFile("ordinary-photo.jpg", 200, oldTime);
        var publishedFile = WriteFile("published-file.jpg", 300, oldTime);
        var draftFile = WriteFile("draft-photo.jpg", 400, oldTime);
        var valueFile = WriteFile("value-photo.jpg", 500, oldTime);
        var extraReferenced = WriteFile("assigned-evidence.jpg", 600, oldTime);
        var recentOrphan = WriteFile("fresh-capture.jpg", 700, recentTime);
        var expiredOrphan1 = WriteFile("orphan-1.jpg", 800, oldTime);
        var expiredOrphan2 = WriteFile("orphan-2.wav", 900, oldTime);

        var rec1 = new FieldRecord { RecordId = "r1", FormId = "f1", Status = RecordStatus.Submitted };
        rec1.Media.Add(new FieldMediaAttachment
        {
            AttachmentId = "att-1",
            FieldId = "photo",
            FileName = "record-media.jpg",
            MediaType = FieldMediaType.Photo,
        });
        rec1.Values["signature"] = valueFile;
        var entry1 = new FieldRecordEntry(rec1);
        entry1.MarkPending();
        entry1.AddOrdinaryPhoto(new OrdinaryFeaturePhoto(
            Guid.NewGuid(),
            "ordinary-photo.jpg",
            "image/jpeg",
            "ordinary-photo.jpg",
            "abc",
            new GeoServicesTarget("https://field.example/", "svc", 0)));

        var rec2 = new FieldRecord { RecordId = "r2", FormId = "f2", Status = RecordStatus.Submitted };
        var entry2 = new FieldRecordEntry(rec2)
        {
            PublishedSubmission = new PublishedFormSubmission(
                "f2",
                """{"idempotencyKey":"k1"}""",
                [new SubmissionFile("p", publishedFile, "image/jpeg", "published-file.jpg")]),
            PublishedDraft = new PublishedFormDraft(
                "f2",
                "r2",
                "https://field.example/",
                "{}",
                $$"""{"media":[{"localPath":"{{draftFile.Replace("\\", "\\\\")}}"}]}"""),
        };

        var result = MediaStorageGuard.CleanupOrphans(
            _root.FullName,
            [entry1, entry2],
            additionalReferencedPaths: [extraReferenced],
            minAge: TimeSpan.FromHours(1),
            nowUtc: now);

        Assert.Equal(2, result.DeletedFiles);
        Assert.Equal(1700, result.ReclaimedBytes);

        // Referenced and within-grace-period files are untouched.
        Assert.True(File.Exists(mediaFile));
        Assert.True(File.Exists(ordinaryPhotoFile));
        Assert.True(File.Exists(publishedFile));
        Assert.True(File.Exists(draftFile));
        Assert.True(File.Exists(valueFile));
        Assert.True(File.Exists(extraReferenced));
        Assert.True(File.Exists(recentOrphan));

        // Expired orphans are removed.
        Assert.False(File.Exists(expiredOrphan1));
        Assert.False(File.Exists(expiredOrphan2));
    }

    public void Dispose()
    {
        if (_root.Exists)
        {
            _root.Delete(recursive: true);
        }
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - _pos;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(count, Math.Min(remaining, 256));
            Array.Copy(data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }
    }
}
