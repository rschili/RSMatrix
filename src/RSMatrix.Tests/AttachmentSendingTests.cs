using System.Net;
using System.Text.Json;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class AttachmentSendingTests
{
    private const string Upload = "/_matrix/media/v3/upload";

    /// <summary>Answers uploads with a new content URI each and keeps what was uploaded.</summary>
    private sealed class FakeMediaServer
    {
        public List<(string Path, string? ContentType, byte[] Content)> Uploads { get; } = [];
        public int RateLimitedUploads { get; set; }

        public FakeMediaServer(MatrixTestContext context)
        {
            context.Send = async (request, token) =>
            {
                if (!request.RequestUri!.AbsolutePath.StartsWith(Upload, StringComparison.Ordinal))
                    return MatrixTestContext.Json("""{"event_id":"$sent"}""");
                var content = await request.Content!.ReadAsByteArrayAsync(token);
                Uploads.Add((request.RequestUri.PathAndQuery, request.Content.Headers.ContentType?.MediaType, content));
                if (RateLimitedUploads > 0)
                {
                    RateLimitedUploads--;
                    return MatrixTestContext.Json("""{"errcode":"M_LIMIT_EXCEEDED","error":"Slow down"}""", HttpStatusCode.TooManyRequests);
                }
                return MatrixTestContext.Json($$"""{"content_uri":"mxc://example.org/file{{Uploads.Count}}"}""");
            };
        }
    }

    private static JsonElement SentEvent(MatrixTestContext context)
        => JsonDocument.Parse(context.Requests.Single(r => r.Path.Contains("/send/m.room.message/")).Body).RootElement;

    [Test]
    public async Task Image_UploadsFileAndThumbnail_AndDescribesBoth()
    {
        using var context = new MatrixTestContext();
        var server = new FakeMediaServer(context);
        using var image = new MemoryStream([9, 9, 1, 2, 3, 4, 5]) { Position = 2 };

        var eventId = await context.Room().SendImageAsync(image, "image/png", "screen shot.png", 1920, 1080,
            new ThumbnailUpload([7, 7], "image/jpeg", 800, 450));

        await Assert.That(eventId).IsEqualTo("$sent");
        await Assert.That(server.Uploads.Count).IsEqualTo(2);
        await Assert.That(server.Uploads[0].Path).IsEqualTo($"{Upload}?filename=screen%20shot.png");
        await Assert.That(server.Uploads[0].ContentType).IsEqualTo("image/png");
        await Assert.That(server.Uploads[0].Content).IsEquivalentTo(new byte[] { 1, 2, 3, 4, 5 });
        await Assert.That(server.Uploads[1].Path).IsEqualTo(Upload);
        await Assert.That(server.Uploads[1].ContentType).IsEqualTo("image/jpeg");
        await Assert.That(image.CanRead).IsTrue();

        var content = SentEvent(context);
        await Assert.That(content.GetProperty("msgtype").GetString()).IsEqualTo("m.image");
        await Assert.That(content.GetProperty("body").GetString()).IsEqualTo("screen shot.png");
        await Assert.That(content.GetProperty("filename").GetString()).IsEqualTo("screen shot.png");
        await Assert.That(content.GetProperty("url").GetString()).IsEqualTo("mxc://example.org/file1");
        await Assert.That(content.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(content.GetProperty("m.mentions").GetRawText()).IsEqualTo("{}");
        await Assert.That(content.TryGetProperty("m.relates_to", out _)).IsFalse();
        var info = content.GetProperty("info");
        await Assert.That(info.GetProperty("mimetype").GetString()).IsEqualTo("image/png");
        await Assert.That(info.GetProperty("size").GetInt64()).IsEqualTo(5);
        await Assert.That(info.GetProperty("w").GetInt32()).IsEqualTo(1920);
        await Assert.That(info.GetProperty("h").GetInt32()).IsEqualTo(1080);
        await Assert.That(info.GetProperty("thumbnail_url").GetString()).IsEqualTo("mxc://example.org/file2");
        var thumbnailInfo = info.GetProperty("thumbnail_info");
        await Assert.That(thumbnailInfo.GetProperty("mimetype").GetString()).IsEqualTo("image/jpeg");
        await Assert.That(thumbnailInfo.GetProperty("size").GetInt64()).IsEqualTo(2);
        await Assert.That(thumbnailInfo.GetProperty("w").GetInt32()).IsEqualTo(800);
        await Assert.That(thumbnailInfo.GetProperty("h").GetInt32()).IsEqualTo(450);
    }

    [Test]
    public async Task File_WithCaption_InAThread()
    {
        using var context = new MatrixTestContext();
        _ = new FakeMediaServer(context);

        await context.Room().SendFileAsync(new MemoryStream([1]), "application/pdf", "invoice.pdf", caption: "The invoice",
            threadRootId: "$root");

        var content = SentEvent(context);
        await Assert.That(content.GetProperty("msgtype").GetString()).IsEqualTo("m.file");
        await Assert.That(content.GetProperty("body").GetString()).IsEqualTo("The invoice");
        await Assert.That(content.GetProperty("filename").GetString()).IsEqualTo("invoice.pdf");
        var relation = content.GetProperty("m.relates_to");
        await Assert.That(relation.GetProperty("rel_type").GetString()).IsEqualTo("m.thread");
        await Assert.That(relation.GetProperty("event_id").GetString()).IsEqualTo("$root");
        await Assert.That(relation.GetProperty("m.in_reply_to").GetProperty("event_id").GetString()).IsEqualTo("$root");
    }

    [Test]
    public async Task OverTheServerLimit_IsRefusedBeforeUploading()
    {
        using var context = new MatrixTestContext();
        _ = new FakeMediaServer(context);
        context.Client.MaxUploadSize = 4;

        var error = await Assert.ThrowsAsync<MatrixResponseException>(
            () => context.Room().SendImageAsync(new MemoryStream(new byte[5]), "image/png", "big.png"));

        await Assert.That(error!.ErrorCode).IsEqualTo("M_TOO_LARGE");
        await Assert.That(context.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RateLimitedUpload_StartsOver_AlsoForStreamsThatCantSeek()
    {
        using var context = new MatrixTestContext();
        var server = new FakeMediaServer(context) { RateLimitedUploads = 1 };
        using var source = new ForwardOnlyStream([1, 2, 3]);

        await context.Room().SendFileAsync(source, "application/octet-stream", "data.bin");

        await Assert.That(server.Uploads.Count).IsEqualTo(2);
        await Assert.That(server.Uploads[0].Content).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(server.Uploads[1].Content).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(SentEvent(context).GetProperty("info").GetProperty("size").GetInt64()).IsEqualTo(3);
    }

    [Test]
    public async Task EncryptedUpload_HidesNameTypeAndContent_AndDecryptsWithItsFileObject()
    {
        using var context = new MatrixTestContext();
        var server = new FakeMediaServer(context) { RateLimitedUploads = 1 };
        var plaintext = new byte[200_000];
        Random.Shared.NextBytes(plaintext);

        var (file, size) = await MediaHelper.UploadAsync(context.Client.HttpClientParameters, new MemoryStream(plaintext), "image/png",
            "secret.png", encrypt: true, maxSize: null, CancellationToken.None);

        await Assert.That(size).IsEqualTo(plaintext.Length);
        // The retry after the rate limit sends the same bytes, so the hash fits whichever attempt the server kept.
        await Assert.That(server.Uploads[1].Content).IsEquivalentTo(server.Uploads[0].Content);
        var (path, contentType, ciphertext) = server.Uploads[^1];
        await Assert.That(path).IsEqualTo(Upload);
        await Assert.That(contentType).IsEqualTo("application/octet-stream");
        await Assert.That(ciphertext.Length).IsEqualTo(plaintext.Length);
        await Assert.That(ciphertext.SequenceEqual(plaintext)).IsFalse();

        // What a receiver reads from the event decrypts the uploaded bytes.
        var json = JsonSerializer.Serialize(file.ToEncryptedFileContent());
        var received = MediaSource.FromEncryptedFile(JsonSerializer.Deserialize<EncryptedFileContent>(json))!;
        await Assert.That(received.Encryption!.Iv.AsSpan(8).ToArray()).IsEquivalentTo(new byte[8]);
        context.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ciphertext) });
        var (decrypted, _) = await MediaHelper.DownloadAsync(context.Client.HttpClientParameters, received, CancellationToken.None);
        await Assert.That(decrypted).IsEquivalentTo(plaintext);
    }

    [Test]
    public async Task SendImage_RejectsNonPositiveDimensions_AndInvalidThumbnails()
    {
        using var context = new MatrixTestContext();
        var room = context.Room();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png", width: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png", width: -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png", height: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png", height: -5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png",
            thumbnail: new ThumbnailUpload([1], "image/jpeg", 0, 100)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png",
            thumbnail: new ThumbnailUpload([1], "image/jpeg", 100, -1)));
        await Assert.ThrowsAsync<ArgumentException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png",
            thumbnail: new ThumbnailUpload(null!, "image/jpeg", 100, 100)));
        await Assert.ThrowsAsync<ArgumentException>(() => room.SendImageAsync(new MemoryStream([1]), "image/png", "a.png",
            thumbnail: new ThumbnailUpload([1], "", 100, 100)));
        await Assert.That(context.Requests).IsEmpty();
    }

    private sealed class ForwardOnlyStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
