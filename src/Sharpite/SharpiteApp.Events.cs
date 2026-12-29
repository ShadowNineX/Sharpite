namespace Sharpite;

public sealed partial class SharpiteApp
{
    private MenuBuilder? CurrentMenu(int id) => id == 0 ? builder.Tray?.Items : windows.GetValueOrDefault(id)?.Options.Items;

    internal void InvokeMenu(int id, MenuBuilder menu, int index)
    {
        // A replacement may have run since the native click was queued.
        if (!ReferenceEquals(menu, CurrentMenu(id))) return;
        menu.Click(index, this, () =>
        {
            if (id == 0 && builder.Tray is { } tray)
                trayActive = Native.sp_tray(tray.Tip, tray.IconPath, menu.Labels) == TrayStatus.Active;
            else if (windows.ContainsKey(id)) Native.sp_menu(id, menu.Labels);
        }, role => InvokeApplicationRole(id, role), metadata => InvokeConfiguredAbout(id, metadata));
    }

    internal void InvokeConfiguredAbout(int sourceId, AboutMetadata metadata)
    {
        if (sourceId != 0 && !windows.ContainsKey(sourceId)) return;
        if (OperatingSystem.IsMacOS()) Native.ShowMacAbout(metadata);
        else InvokeApplicationRole(sourceId, ApplicationMenuRole.About, metadata);
    }

    internal void InvokeApplicationRole(int sourceId, ApplicationMenuRole role, AboutMetadata? metadata = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            InvokeWindowsApplicationRole(sourceId, role, metadata);
            return;
        }
        if (role != ApplicationMenuRole.About || !Native.GtkAboutAvailable) return;
        if (sourceId != 0 && !windows.ContainsKey(sourceId)) return;
        var ownerId = sourceId == 0 && TryGetWindow("main", out var main) ? main.Id : sourceId;
        if (!Native.ShowGtkAbout(ownerId, allowOwnerless: sourceId == 0, Info, metadata))
            throw new InvalidOperationException("The desktop operation failed.");
    }

    private void InvokeWindowsApplicationRole(int sourceId, ApplicationMenuRole role, AboutMetadata? metadata)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Window? owner;
        if (sourceId == 0) TryGetWindow("main", out owner);
        else if (!windows.TryGetValue(sourceId, out owner)) return;

        if (role == ApplicationMenuRole.Hide)
            owner?.Hide();
        else if (role == ApplicationMenuRole.About)
        {
            nint hwnd = owner is not null ? Native.sp_win32_window(owner.Id) : 0;
            if (hwnd != 0 || sourceId == 0) WindowsDialogs.ShowAbout(hwnd, Info, metadata);
        }
    }

    internal int HandleEvent(int id, int kind, string value, string source)
    {
        if (kind == 1)
        {
            while (running && !quitting && queue.TryDequeue(out var work))
            {
                try { work(); }
                catch (Exception ex) { Report(new("callback", ex.Message, Exception: ex)); }
            }
            return 0;
        }
        if (kind == 10)
        {
            trayActive = builder.Tray is not null;
            return 0;
        }
        if (kind == 9)
        {
            trayActive = false;
            if (builder.Tray is not null) Post(RestoreMainWindow);
            return 0;
        }
        if (kind == 7 && int.TryParse(value, out var index))
        {
            if (CurrentMenu(id) is { } menu) Post(() => InvokeMenu(id, menu, index));
            return 0;
        }
        if (kind == Native.TrayActivatedEvent && id == 0)
        {
            if (trayActive && builder.Tray?.Activated is { } callback)
            {
                var input = value switch
                {
                    "pointer" => TrayActivationSource.Pointer,
                    "keyboard" => TrayActivationSource.Keyboard,
                    _ => TrayActivationSource.Unknown
                };
                Post(() => { if (trayActive && builder.Tray?.Activated == callback) callback(this, input); });
            }
            return 0;
        }
        if (kind == 21) return ReceiveOpenUrl(value) ? 1 : 0;
        if (kind == 22 && id == 0) { Post(() => InvokeAppAction(value)); return 0; }
        if (kind == 16 && value is "dark" or "light")
        {
            Broadcast("theme.changed", value);
            ThemeChanged?.Invoke(value == "dark" ? SystemTheme.Dark : SystemTheme.Light);
            return 0;
        }
        if (id == 0 && (kind is 18 or 25 or 26 or 27) && int.TryParse(value, out var hotkey))
        {
            if (kind is 26 or 27) ReceivePortalShortcut(kind, hotkey, source);
            else if (shortcuts.TryGetValue(hotkey, out var shortcut))
            {
                if (usesHotkeyPortal)
                {
                    // A portal binding can activate before the rest of its batch is confirmed.
                    if (kind == 25 && !shortcut.PortalPressObserved) return 0;
                    shortcut.PortalPressObserved = kind == 18;
                }
                var callback = kind == 18 ? shortcut.Pressed : shortcut.Released;
                if (callback is not null)
                    Post(() =>
                    {
                        if (ReferenceEquals(shortcut, shortcuts.GetValueOrDefault(hotkey))) callback();
                    });
            }
            return 0;
        }
        if (kind == 28)
        {
            if (quitting || !windows.TryGetValue(id, out var active))
                return value == "enabled" ? 0 : (int)WebViewPermissionDecision.Deny;
            return active.BrowserPermission(value, source);
        }
        if (!windows.TryGetValue(id, out var window)) return kind == 2 ? 1 : 0;
        switch (kind)
        {
            case Native.DocumentTitleChangedEvent:
                if (DocumentTitleChanged is not null)
                    Post(() =>
                    {
                        if (ReferenceEquals(window, windows.GetValueOrDefault(id)))
                            DocumentTitleChanged?.Invoke(window, value);
                    });
                break;
            case 2: return window.CanNavigate(value) ? 0 : 1;
            case 11: window.Committed(value); break;
            case 14: window.MaximizeHover(value); break;
            case 15:
                Chromium?.Resize(id);
                window.QueueStateChange();
                if (OperatingSystem.IsLinux() && value == Window.LinuxX11ConfigureNotification) window.QueueLinuxX11Move();
                break;
            case 24: Chromium?.Input(id, value); break;
            case 17: window.FileDrop(value); break;
            case Native.FileDragChangedEvent: window.ReceiveNativeFileDrag(value); break;
            case 19: RendererLost(window, value); break;
            case 20 when int.TryParse(value, out var item): window.ContextSelected(item); break;
            case 23: window.RestoreTaskbar(); break;
            case 12 or 13:
                Report(new("navigation", value, window.Name));
                window.NavigationFailed(provisional: kind == 13);
                if (window.LoadFailed) Post(() => { if (window.LoadFailed) Native.sp_close(id); });
                break;
            case 3: window.Loaded(value); break;
            case 4: window.Receive(value, source); break;
            case 5:
                if (quitting || Chromium?.IsDetached(id) == true) break;
                if (Chromium?.DeferClose(id) == true) return 1;
                var canCancel = !restarting.Contains(id) && !window.LoadFailed;
                if (canCancel && window.CancelClose()) return 1;
                window.PersistOnClose();
                if (!quitting && canCancel && window.Name == "main" && trayActive && builder.Tray!.CloseToTray)
                {
                    window.Hide();
                    return 1;
                }
                if (!ReleaseOwnedWindows(window)) return 1;
                if (Chromium?.BeginClose(id) == true) return 1;
                break;
            case 6:
                CancelAssetRequests(id);
                Chromium?.Close(id);
                windows.TryRemove(id, out _);
                var wasDetached = window.Owner is null && window.Options.OwnerName is not null;
                window.Owner = null;
                window.EndDocument();
                try { window.RaiseClosed(); }
                finally
                {
                    if (restarting.Remove(id)) Post(() => Recreate(wasDetached ? window.Options.WithoutOwner() : window.Options));
                    else if (windows.IsEmpty && !quitting)
                    {
                        if (window.LoadFailed)
                        {
                            Environment.ExitCode = 1;
                            ForceQuit();
                        }
                        else if (!runWithoutWindows)
                        {
                            // A window can be opened or recreated before the queued shutdown runs.
                            Post(() =>
                            {
                                if (windows.IsEmpty && restarting.Count == 0) ForceQuit();
                            });
                        }
                    }
                }
                break;
            case 8:
                window.EndDocument();
                Report(new("native", value, window.Name));
                Environment.ExitCode = 1;
                ForceQuit();
                break;
        }
        return 0;
    }
}
