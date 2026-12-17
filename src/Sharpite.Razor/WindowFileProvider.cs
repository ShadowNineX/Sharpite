using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Sharpite;

/// <summary>Exposes the window's frontend assets to Blazor as read-only files.</summary>
internal sealed class WindowFileProvider(Window window) : IFileProvider
{
    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    public IFileInfo GetFileInfo(string subpath)
    {
        var path = subpath.TrimStart('/');
        var bytes = window.ReadAsset(path);
        return bytes is null ? new NotFoundFileInfo(path) : new MemoryFileInfo(path, bytes);
    }
}

internal sealed class MemoryFileInfo(string name, byte[] bytes) : IFileInfo
{
    public bool Exists => true;
    public long Length => bytes.Length;
    public string? PhysicalPath => null;
    public string Name => name;
    public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
    public bool IsDirectory => false;
    public Stream CreateReadStream() => new MemoryStream(bytes, writable: false);
}
