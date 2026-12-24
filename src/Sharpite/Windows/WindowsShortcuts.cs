using System.Globalization;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal static class WindowsShortcuts
{
    internal const nuint ReleaseTimer = 43;
    private static nint dispatcher;
    private static bool sessionNotifications;
    private static readonly WindowsHotkeyEvents events = new(
        key => PInvoke.GetAsyncKeyState(key) < 0,
        StartTimer,
        () => PInvoke.KillTimer((HWND)dispatcher, ReleaseTimer),
        (index, kind) => SharpiteApp.WindowsEvent(0, kind, index.ToString(CultureInfo.InvariantCulture)));

    internal static int Set(int index, int modifiers, string? key) => Set(dispatcher, index, modifiers, key);

    internal static int Set(nint owner, int index, int modifiers, string? key)
    {
        if (owner == 0 || index is < 0 or > 0xbfff) return 0;
        bool tracked = owner == dispatcher;
        if (key is null)
        {
            bool removed = PInvoke.UnregisterHotKey((HWND)owner, index);
            if (tracked) events.Unregister(index, removed);
            return removed ? 1 : 0;
        }
        if ((modifiers & ~15) != 0) return 0;
        int vk = KeyCode(key);
        if (vk == 0 || (tracked && events.IsRegistered(index)) ||
            !PInvoke.RegisterHotKey((HWND)owner, index, (HOT_KEY_MODIFIERS)modifiers | HOT_KEY_MODIFIERS.MOD_NOREPEAT, (uint)vk)) return 0;
        if (tracked) events.Register(index, modifiers, vk);
        return 1;
    }

    internal static void Attach(nint owner)
    {
        dispatcher = owner;
        events.Resume();
        sessionNotifications = PInvoke.WTSRegisterSessionNotification((HWND)owner, PInvoke.NOTIFY_FOR_THIS_SESSION);
    }

    internal static void Detach()
    {
        if (dispatcher == 0) return;
        events.Clear();
        if (sessionNotifications) PInvoke.WTSUnRegisterSessionNotification((HWND)dispatcher);
        sessionNotifications = false;
        dispatcher = 0;
    }

    internal static void Press(WPARAM index, LPARAM data) => events.Press((nuint)index, unchecked((uint)(nint)data));

    internal static void Poll() => events.Poll();

    internal static void SessionChanged(WPARAM change)
    {
        switch ((nuint)change)
        {
            case PInvoke.WTS_CONSOLE_DISCONNECT:
            case PInvoke.WTS_REMOTE_DISCONNECT:
            case PInvoke.WTS_SESSION_LOCK:
            case PInvoke.WTS_SESSION_LOGOFF:
                events.Suspend();
                break;
            case PInvoke.WTS_CONSOLE_CONNECT:
            case PInvoke.WTS_REMOTE_CONNECT:
            case PInvoke.WTS_SESSION_UNLOCK:
            case PInvoke.WTS_SESSION_LOGON:
                events.Resume();
                break;
        }
    }

    // Win32 timer ABI takes a null callback pointer for message-based dispatch.
    private static unsafe bool StartTimer() => PInvoke.SetTimer((HWND)dispatcher, ReleaseTimer, 16, null) != 0; // sonda-ignore: cs/unsafe-code

    internal static int KeyCode(string key)
    {
        if (key.Length == 1 && (char.IsAsciiLetterUpper(key[0]) || char.IsAsciiDigit(key[0]))) return key[0];
        return key.Length is 2 or 3 && key[0] == 'F' &&
            int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24
            ? (int)VIRTUAL_KEY.VK_F1 + n - 1 : 0;
    }
}

internal sealed class WindowsHotkeyEvents(Func<int, bool> keyDown, Func<bool> startTimer, Action stopTimer, Action<int, int> emit)
{
    private const int PressEvent = 18;
    private const int ReleaseEvent = 25;
    private const uint NoRepeat = 0x4000;
    private sealed record Registration(int Modifiers, int VirtualKey);
    private sealed record Pressed(int Index, int VirtualKey, bool WaitForUp);
    private readonly Dictionary<int, Registration> registrations = [];
    private readonly Dictionary<int, Pressed> presses = [];
    private int held;
    private uint inputGeneration;
    private bool acceptingInput;

    internal bool IsRegistered(int index) => registrations.ContainsKey(index);

    internal void Register(int index, int modifiers, int key) => registrations.Add(index, new(modifiers, key));

    internal void Unregister(int index, bool removed)
    {
        if (removed) registrations.Remove(index);
        ForgetPress(index);
    }

    internal void Press(nuint nativeIndex, uint data)
    {
        if (!acceptingInput || nativeIndex > 0xbfff) return;
        int index = (int)nativeIndex;
        if (!registrations.TryGetValue(index, out var registration) || data >> 16 != registration.VirtualKey ||
            (data & 0xffff & ~NoRepeat) != registration.Modifiers) return;

        // MOD_NOREPEAT means another native notification already implies an up transition.
        if (presses.TryGetValue(index, out var previous))
        {
            uint generation = inputGeneration;
            Release(previous);
            if (generation != inputGeneration || !ReferenceEquals(registrations.GetValueOrDefault(index), registration) ||
                presses.ContainsKey(index)) return;
        }

        bool down = keyDown(registration.VirtualKey);
        if (down && held == 0 && !startTimer())
        {
            emit(index, PressEvent);
            return;
        }

        var press = new Pressed(index, registration.VirtualKey, down);
        presses.Add(index, press);
        if (down) held++;
        emit(index, PressEvent);
        if (!down) Release(press);
    }

    internal void Poll()
    {
        if (held == 0) return;
        List<Pressed>? released = null;
        foreach (var press in presses.Values)
            if (press.WaitForUp && !keyDown(press.VirtualKey)) (released ??= []).Add(press);
        if (released is null) return;
        foreach (var press in released) Release(press);
    }

    internal void Suspend()
    {
        acceptingInput = false;
        inputGeneration++;
        presses.Clear();
        if (held == 0) return;
        held = 0;
        stopTimer();
    }

    internal void Resume() => acceptingInput = true;

    internal void Clear()
    {
        Suspend();
        registrations.Clear();
    }

    private void Release(Pressed press)
    {
        if (!ReferenceEquals(presses.GetValueOrDefault(press.Index), press)) return;
        ForgetPress(press.Index);
        emit(press.Index, ReleaseEvent);
    }

    private void ForgetPress(int index)
    {
        if (presses.Remove(index, out var press) && press.WaitForUp && --held == 0) stopTimer();
    }
}
