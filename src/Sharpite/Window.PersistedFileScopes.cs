using System.Text.Json;

namespace Sharpite;

public sealed partial class Window
{
    private readonly SemaphoreSlim pickedScopeGate = new(1, 1);

    private PersistedFileScopes SelectionStore() => new(SettingsStore.AppDirectory(app.Info.Id), Name);

    private Export? ResolvePersistedScopes(DesktopMethod method, Document sender)
    {
        if (!IsLocalDesktopPage || !Options.PickedScopesPersist) return null;
        return new(null, true, (_, args, token) => Invoke(args, null, token))
        {
            InvokeOptional = (_, args, omitted, token) => Invoke(args, omitted, token)
        };

        async ValueTask<JsonElement> Invoke(JsonElement args, string? omitted, CancellationToken token)
        {
            method.SuppliedCount(args.GetArrayLength(), omitted);
            await pickedScopeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await app.DispatchAsync(CheckDocument).ConfigureAwait(false);
                var store = SelectionStore();
                if (method.Name == DesktopMethod.ForgetSelection)
                {
                    var id = Text(args[0]);
                    var removed = store.Forget(id, token);
                    var revocation = await app.OnUiAsync(() =>
                    {
                        CheckDocument();
                        return sender.PickedFiles.Revoke(id, sender.FileAssets.Revoke);
                    }).ConfigureAwait(false);
                    await revocation.ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(removed, DesktopJson.Default.Boolean);
                }

                var records = store.Read(token).Select(entry =>
                {
                    token.ThrowIfCancellationRequested();
                    return (entry.Key, entry.Value, Prepared: PickedFileScopes.Restore(entry.Value, Options));
                }).ToArray();
                var selections = await app.OnUiAsync(() =>
                {
                    CheckDocument();
                    return records.Select(record => new RememberedSelection(record.Key,
                        PickedFileScopes.DisplayName(record.Value.AbsolutePath),
                        record.Value.Kind == FileSelectionKind.Folder ? "directory" : "file",
                        record.Prepared is { } prepared ? sender.PickedFiles.Add(prepared, record.Key) : null)).ToArray();
                }).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(selections, DesktopJson.Default.RememberedSelectionArray);
            }
            finally { pickedScopeGate.Release(); }

            void CheckDocument()
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !IsLocalDesktopPage || !Options.PickedScopesPersist)
                    throw new OperationCanceledException();
            }
        }
    }
}
