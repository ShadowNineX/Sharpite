using System.Text.Json;

namespace Sharpite;

public sealed partial class Window
{
    private Export ResolveUpdater(DesktopMethod method, Document sender)
    {
        var updater = app.Updater;
        var session = updater is null ? null : sender.UpdateSession ??= new();
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            token.ThrowIfCancellationRequested();
            if (method.Name == "updater.isAvailable")
                return JsonSerializer.SerializeToElement(updater is not null, BridgeJson.Default.Boolean);
            if (updater is null || session is null)
                throw new PlatformNotSupportedException("No update feed is available for this application package.");
            if (method.Name == "updater.check")
            {
                var release = await session.CheckAsync(updater, token, Interlocked.Exchange(ref Options.InitialUpdate, null))
                    .ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(release, DesktopJson.Default.DesktopUpdateRelease!);
            }

            var id = args[0].GetString() ?? throw new ArgumentException("Expected an update ID.");
            switch (method.Name)
            {
                case DesktopMethod.UpdateDownload:
                    using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, app.Stopping))
                        await session.DownloadAsync(updater, id, progress => app.Post(() =>
                        {
                            if (document == sender && !token.IsCancellationRequested)
                                sender.DesktopEvent(DesktopMethod.UpdateProgress, progress);
                        }), lifetime.Token).ConfigureAwait(false);
                    break;
                case "updater.discard":
                    await session.DiscardAsync(id, token).ConfigureAwait(false);
                    break;
                case "updater.install":
                    await session.InstallAsync(id, app.DispatchAsync, prepared =>
                    {
                        if (document != sender || !Permits(DesktopAccess.UpdaterInstall)) throw new OperationCanceledException();
                        app.SchedulePreparedUpdate(prepared);
                    }, token).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("Unknown updater operation.");
            }
            return JsonElement.Parse("null");
        }
    }
}
