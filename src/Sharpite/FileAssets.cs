using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace Sharpite;

// Each document owns its file asset URLs. Paths are revalidated when a URL is read.
internal sealed class FileAssets
{
    internal const string HttpsOrigin = "https://sharpite-assets.localhost";
    internal const string SchemeOrigin = "sharpite-asset://localhost";
    private static readonly Uri HttpsUri = new(HttpsOrigin);
    private static readonly Uri SchemeUri = new(SchemeOrigin);
    private const int MaxUrls = 256;
    private const int MaxRangeBytes = 1000 * 1024;
    private const int MaxRanges = 16;
    private sealed record Scope(FileRoot Root, string Path) : IDisposable
    {
        internal CancellationTokenSource Revoked { get; } = new();

        public void Dispose()
        {
            Revoked.Cancel();
            Revoked.Dispose();
        }
    }

    private readonly Dictionary<string, Scope> urls = new(StringComparer.Ordinal);

    internal static bool Matches(Uri uri) => WebOrigin.Matches(uri, HttpsUri) || WebOrigin.Matches(uri, SchemeUri);

    internal static string? Token(Uri uri)
    {
        if (uri.Query.Length != 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath is not { Length: 33 } path) return null;
        var id = path[1..];
        return id.All(char.IsAsciiHexDigit) ? id : null;
    }

    internal string Create(FileRoot root, string path)
    {
        foreach (var existing in urls)
            if (ReferenceEquals(existing.Value.Root, root) && existing.Value.Path == path) return existing.Key;
        if (urls.Count >= MaxUrls) throw new FileRootLimitException();
        var id = Guid.NewGuid().ToString("N");
        urls.Add(id, new(root, path));
        return id;
    }

    internal bool Remove(string token)
    {
        if (!urls.Remove(token, out var item)) return false;
        item.Dispose();
        return true;
    }

    internal void Revoke(FileRoot root)
    {
        foreach (var entry in urls.Where(entry => ReferenceEquals(entry.Value.Root, root)).ToArray())
            Remove(entry.Key);
    }

    internal void Clear()
    {
        foreach (var item in urls.Values) item.Dispose();
        urls.Clear();
    }

    internal Asset Serve(string? token, string method, string? range, string? origin)
    {
        if (token is null || !urls.TryGetValue(token, out var item)) return Response(404, origin: origin);
        if (method == "OPTIONS") return Response(204, origin: origin);
        if (method is not ("GET" or "HEAD")) return Response(405, origin: origin, extra: "Allow: GET, HEAD, OPTIONS\r\n");

        FileStream? file = null;
        try
        {
            var path = item.Root.Resolve(item.Path);
            file = FileRoot.OpenFile(path, FileAccess.Read, FileCreateMode.Existing);
            var size = file.Length;
            var mime = Asset.ContentType(path.Absolute);
            if (method == "HEAD") return Response(200, mime, origin: origin, length: size);
            if (!string.IsNullOrEmpty(range))
            {
                if (range.Length > 4096 || !RangeHeaderValue.TryParse(range, out var requested))
                    return Unsatisfiable(size, origin);
                if (requested.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase))
                    return ReadRanges(file, requested, size, mime, origin);
            }
            var response = Response(200, mime, origin: origin, length: size);
            if (size == 0) return response;
            var body = new FileAssetBody(file, size, item.Revoked.Token);
            file = null;
            return response with { Body = body };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileRootAccessException or OpenerAccessException)
        {
            return Response(404, origin: origin);
        }
        finally { file?.Dispose(); }
    }

    private static Asset ReadRanges(FileStream file, RangeHeaderValue request, long size, string mime, string? origin)
    {
        if (request.Ranges.Count > MaxRanges) return Unsatisfiable(size, origin);
        var ranges = new List<(long Start, long End)>();
        foreach (var item in request.Ranges)
        {
            var start = item.From ?? Math.Max(0, size - item.To!.Value);
            if (start >= size) continue;
            var end = item.From.HasValue ? Math.Min(item.To ?? size - 1, size - 1) : size - 1;
            if (end < start) continue;
            end = start + Math.Min(end - start, MaxRangeBytes - 1);
            ranges.Add((start, end));
        }
        if (ranges.Count == 0) return Unsatisfiable(size, origin);
        if (ranges.Count == 1)
        {
            var range = ranges[0];
            var bytes = new byte[checked((int)(range.End - range.Start + 1))];
            ReadRange(file, range.Start, bytes);
            return Response(206, mime, bytes, origin, extra: RangeHeader(range, size));
        }

        var boundary = Guid.NewGuid().ToString("N");
        using var buffer = new MemoryStream();
        foreach (var range in ranges)
        {
            buffer.Write(Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Type: {mime}\r\n{RangeHeader(range, size)}\r\n"));
            int count = checked((int)(range.End - range.Start + 1));
            int start = (int)buffer.Position;
            buffer.SetLength(start + count);
            ReadRange(file, range.Start, buffer.GetBuffer().AsSpan(start, count));
            buffer.Position += count;
            buffer.Write("\r\n"u8);
        }
        buffer.Write(Encoding.ASCII.GetBytes($"--{boundary}--\r\n"));
        return Response(206, "multipart/byteranges; boundary=" + boundary, buffer.ToArray(), origin);
    }

    internal static void ReadRange(FileStream file, long start, Span<byte> bytes)
    {
        file.Position = start;
        // FileRoot wraps an existing POSIX descriptor. Synchronize its offset
        // before reading through FileStream's positional wrapper.
        if (!OperatingSystem.IsWindows()) _ = file.SafeFileHandle;
        file.ReadExactly(bytes);
    }

    private static string RangeHeader((long Start, long End) range, long size) =>
        string.Create(CultureInfo.InvariantCulture, $"Content-Range: bytes {range.Start}-{range.End}/{size}\r\n");

    private static Asset Unsatisfiable(long size, string? origin) =>
        Response(416, origin: origin, extra: string.Create(CultureInfo.InvariantCulture, $"Content-Range: bytes */{size}\r\n"));

    internal static Asset Response(int status, string mime = "application/octet-stream", byte[]? bytes = null,
        string? origin = null, long? length = null, string? extra = null)
    {
        bytes ??= [];
        var headers = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" +
            "Content-Security-Policy: sandbox; default-src 'none'; frame-ancestors 'none'\r\n" +
            "Accept-Ranges: bytes\r\n";
        if (status != 204)
            headers += string.Create(CultureInfo.InvariantCulture, $"Content-Length: {length ?? bytes.Length}\r\n");
        if (origin is not null)
            headers += $"Access-Control-Allow-Origin: {origin}\r\nVary: Origin\r\n" +
                "Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\nAccess-Control-Allow-Headers: Range\r\n" +
                "Access-Control-Expose-Headers: Accept-Ranges, Content-Range\r\n";
        return new(status, mime, bytes) { Headers = headers + extra };
    }
}

internal sealed class FileAssetBody : AssetBody
{
    private readonly Lock gate = new();
    private readonly CancellationToken revoked;
    private readonly CancellationTokenRegistration registration;
    private FileStream? file;

    internal override long Length { get; }

    internal FileAssetBody(FileStream file, long length, CancellationToken revoked)
    {
        this.file = file;
        Length = length;
        this.revoked = revoked;
        // A document can be retired on the UI thread during a disk read.
        registration = revoked.UnsafeRegister(static (state, _) =>
            ThreadPool.UnsafeQueueUserWorkItem(static (FileAssetBody body) => body.CloseFile(),
                (FileAssetBody)state!, preferLocal: false), this);
    }

    internal override int Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || revoked.IsCancellationRequested) return -1;
        if (offset >= Length) return 0;
        int count = (int)Math.Min(Math.Min(buffer.Length, MaxChunk), Length - offset);
        lock (gate)
        {
            if (file is null || revoked.IsCancellationRequested) return -1;
            try
            {
                FileAssets.ReadRange(file, offset, buffer[..count]);
                return revoked.IsCancellationRequested ? -1 : count;
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
        }
    }

    private void CloseFile()
    {
        lock (gate)
        {
            file?.Dispose();
            file = null;
        }
    }

    public override void Dispose()
    {
        registration.Dispose();
        CloseFile();
    }
}
