using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the life cycle and HTTP semantics of local file asset URLs.</summary>
public sealed class FileAssetTests
{
    /// <summary>A document owns the token. Revocation and path revalidation prevent subsequent use.</summary>
    [Fact]
    public void TokensBelongToTheirIssuingDocumentAndPath()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-assets-");
        try
        {
            var file = Path.Combine(fixture.FullName, "view.txt");
            File.WriteAllText(file, "original");
            var root = ScopedDirectory(fixture);
            var document = new FileAssets();
            var token = document.Create(root, "view.txt");
            Assert.Equal(token, document.Create(root, "view.txt"));
            Assert.Equal(404, new FileAssets().Serve(token, "GET", null, null).Status);
            using var body = Assert.IsType<FileAssetBody>(document.Serve(token, "GET", null, null).Body);
            var bytes = new byte[8];
            Assert.Equal(8, body.Read(0, bytes));
            Assert.Equal("original", Encoding.UTF8.GetString(bytes));
            Assert.False(document.Remove("unknown"));
            Assert.True(document.Remove(token));
            Assert.Equal(404, document.Serve(token, "GET", null, null).Status);
            Assert.Equal(-1, body.Read(0, bytes));

            var next = document.Create(root, "view.txt");
            Assert.NotEqual(token, next);
            File.Delete(file);
            Assert.Equal(404, document.Serve(next, "GET", null, null).Status);
            Directory.CreateDirectory(file);
            Assert.Equal(404, document.Serve(next, "GET", null, null).Status);
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Webviews can read subsets, combined ranges and metadata from a scoped file.</summary>
    [Fact]
    public void ReadsHeadSingleAndMultipartRanges()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-assets-");
        try
        {
            File.WriteAllText(Path.Combine(fixture.FullName, "view.txt"), "abcdefghij");
            var document = new FileAssets();
            var token = document.Create(ScopedDirectory(fixture), "view.txt");
            var head = document.Serve(token, "HEAD", "bytes=0-5", null);
            Assert.Equal(200, head.Status);
            Assert.Empty(head.Bytes);
            Assert.Contains("Content-Length: 10\r\n", head.Headers);
            Assert.Contains("Accept-Ranges: bytes\r\n", head.Headers);

            var partial = document.Serve(token, "GET", "bytes=2-5", "https://sharpite.localhost");
            Assert.Equal(206, partial.Status);
            Assert.Equal("cdef", Encoding.UTF8.GetString(partial.Bytes));
            Assert.Contains("Content-Range: bytes 2-5/10\r\n", partial.Headers);
            Assert.Contains("Access-Control-Allow-Origin: https://sharpite.localhost\r\n", partial.Headers);
            Assert.Equal("ij", Encoding.UTF8.GetString(document.Serve(token, "GET", "bytes=-2", null).Bytes));

            var multipart = document.Serve(token, "GET", "bytes=0-1,8-", null);
            Assert.Equal(206, multipart.Status);
            Assert.StartsWith("multipart/byteranges; boundary=", multipart.Mime);
            var body = Encoding.UTF8.GetString(multipart.Bytes);
            Assert.Contains("Content-Range: bytes 0-1/10\r\n\r\nab\r\n", body);
            Assert.Contains("Content-Range: bytes 8-9/10\r\n\r\nij\r\n", body);

            var invalid = document.Serve(token, "GET", "bytes=10-", null);
            Assert.Equal(416, invalid.Status);
            Assert.Contains("Content-Range: bytes */10\r\n", invalid.Headers);
            Assert.Equal(405, document.Serve(token, "POST", null, null).Status);
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>A large file can be streamed or read by range beyond the native message budget.</summary>
    [Fact]
    public void LargeAssetStreamsWithoutBufferingTheWholeFile()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-assets-");
        try
        {
            using (var file = File.Create(Path.Combine(fixture.FullName, "large.bin")))
            {
                file.Position = BrowserPacket.MaxAsset + 1;
                file.Write("tail"u8);
            }
            var document = new FileAssets();
            var token = document.Create(ScopedDirectory(fixture), "large.bin");
            var response = document.Serve(token, "GET", null, null);
            Assert.Equal(200, response.Status);
            Assert.Empty(response.Bytes);
            using var body = Assert.IsType<FileAssetBody>(response.Body);
            Assert.Equal(BrowserPacket.MaxAsset + 5, body.Length);
            Assert.Contains($"Content-Length: {body.Length}\r\n", response.Headers);
            var chunk = new byte[2 * FileAssetBody.MaxChunk];
            Assert.Equal(FileAssetBody.MaxChunk, body.Read(0, chunk));
            Assert.Equal(4, body.Read(body.Length - 4, chunk));
            Assert.Equal("tail", Encoding.UTF8.GetString(chunk, 0, 4));
            Assert.Equal(0, body.Read(body.Length, chunk));
            var tail = document.Serve(token, "GET", "bytes=-4", null);
            Assert.Equal(206, tail.Status);
            Assert.Equal("tail", Encoding.UTF8.GetString(tail.Bytes));
            document.Clear();
            Assert.Equal(-1, body.Read(0, chunk));
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static FileRoot ScopedDirectory(DirectoryInfo directory) =>
        new(DesktopOpener.ConfiguredPath(DesktopOpener.Normalize(directory.FullName)));
}
