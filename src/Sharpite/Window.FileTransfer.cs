using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Sharpite;

public sealed partial class Window
{
    private bool PermitsTransfer(FileTransferAccess direction) =>
        PermitsHttp && PermitsFiles && (Options.TransferAccess & direction) == direction;

    private Export? ResolveFileTransfer(DesktopMethod method, Document sender)
    {
        var upload = method.Name == DesktopMethod.FileUpload;
        var direction = upload ? FileTransferAccess.Upload : FileTransferAccess.Download;
        if (!PermitsTransfer(direction)) return null;
        return new(null, true, (_, _, _) => throw new ArgumentException("File transfers use the streaming bridge."))
        {
            InvokeStream = (_, args, omitted, _, token) => TransferFile(method, sender, args, omitted, direction, token)
        };
    }

    private async IAsyncEnumerable<BindingValue> TransferFile(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, FileTransferAccess direction, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var upload = direction == FileTransferAccess.Upload;
        var name = Text(args[0]);
        var relative = Text(args[1]);
        var options = args[2].Deserialize(DesktopJson.Default.DesktopFileTransferOptions)
            ?? throw new ArgumentException("Expected file transfer options.");
        var verb = upload ? DesktopHttp.Method(options.Method ?? "POST") : options.Body is null ? "GET" : "POST";
        if (upload ? verb is not ("POST" or "PUT" or "PATCH") || options.Body is not null : options.Method is not null)
            throw new ArgumentException("Invalid file transfer method or request body.");
        if (options.Body is { } body && Encoding.UTF8.GetByteCount(body) > BinaryAssets.MaxInline)
            throw new BinaryLimitException();
        var request = new DesktopHttpRequest(options.Url, verb, options.Headers, upload || options.Body is not null, options.Redirect);

        var rules = await app.OnUiAsync(() =>
        {
            CheckFileSender(sender, token);
            if (!PermitsTransfer(direction)) throw new HttpScopeDeniedException();
            return Options.HttpRules.ToArray();
        }).ConfigureAwait(false);
        DesktopHttp.ValidateRequest(request, rules);
        var access = upload ? FileRootAccess.Read : FileRootAccess.Write;
        var root = await FileRootFor(sender, name, access, token).ConfigureAwait(false);
        var path = root.Resolve(relative);
        if (upload) path.RequireFile();
        else
        {
            FileRoot.CheckWriteTarget(path, options.Replace);
            if (!Directory.Exists(Path.GetDirectoryName(path.Absolute))) throw new DirectoryNotFoundException();
        }
        token.ThrowIfCancellationRequested();

        var channel = Channel.CreateBounded<BindingValue>(new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var worker = TransferAsync(lifetime.Token);
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(token).ConfigureAwait(false)) yield return item;
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(false);
        }

        async Task TransferAsync(CancellationToken stopping)
        {
            try
            {
                if (upload) await DesktopFileTransfer.Upload(request, rules, path, channel.Writer, stopping).ConfigureAwait(false);
                else await DesktopFileTransfer.Download(request, rules, options.Body, Commit, channel.Writer, stopping).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception exception) { channel.Writer.TryComplete(exception); }
        }

        async Task Commit(Stream content, CancellationToken stopping)
        {
            await app.FileMutations.WaitAsync(stopping).ConfigureAwait(false);
            try
            {
                var current = await FileRootFor(sender, name, FileRootAccess.Write, stopping).ConfigureAwait(false);
                await FileRoot.WriteStream(current.Resolve(relative), content, options.Replace, stopping).ConfigureAwait(false);
            }
            finally { app.FileMutations.Release(); }
        }
    }
}
