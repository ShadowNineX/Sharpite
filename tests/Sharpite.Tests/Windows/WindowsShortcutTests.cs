using Xunit;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite.Tests;

/// <summary>Validates shortcut requests without changing the user's registrations.</summary>
public sealed class WindowsShortcutTests
{
    /// <summary>Invalid requests fail before reaching the operating system.</summary>
    [Fact]
    public void RejectsInvalidRequests()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Equal(0, WindowsShortcuts.Set(0, 1, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, -1, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 0xc000, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 16, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, "F25"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, "a"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, ""));
    }

    /// <summary>Registers and immediately releases an available temporary shortcut.</summary>
    [Fact]
    public unsafe void RegistersAndReleasesTemporaryShortcut()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var window = PInvoke.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, HWND.HWND_MESSAGE, null, null, null);
        Assert.False(window.IsNull);
        try
        {
            for (var n = 13; n <= 24; n++)
            {
                if (WindowsShortcuts.Set((nint)window, 1, 7, $"F{n}") == 0) continue;
                try { Assert.Equal(0, WindowsShortcuts.Set((nint)window, 2, 7, $"F{n}")); }
                finally { Assert.Equal(1, WindowsShortcuts.Set((nint)window, 1, 0, null)); }
                return;
            }
            Assert.Skip("No temporary shortcut was available.");
        }
        finally { Assert.True(PInvoke.DestroyWindow(window)); }
    }

    /// <summary>Only a message matching a current registration can sample a trigger key.</summary>
    [Fact]
    public void IgnoresMessagesThatDoNotMatchRegisteredHotkeys()
    {
        var probe = new ReleaseProbe();
        probe.Dispatch.Register(1, 2, 'A');

        probe.Press(2, 2, 'A');
        probe.Press(1, 2, 'B');
        probe.Press(1, 4, 'A');
        probe.Press(1, 0x8002, 'A');
        probe.Press(nuint.MaxValue, 2, 'A');
        probe.Dispatch.Poll();
        Assert.Empty(probe.Sampled);
        Assert.Empty(probe.Notices);

        probe.Press(1, 0x4002, 'A');
        Assert.Equal([(1, 18), (1, 25)], probe.Notices);
        Assert.Equal([(int)'A'], probe.Sampled);
        Assert.Equal(0, probe.TimerStarts);
    }

    /// <summary>The timer samples only confirmed trigger keys and stops after the last release.</summary>
    [Fact]
    public void SamplesIndependentlyHeldTriggerKeys()
    {
        var probe = new ReleaseProbe();
        probe.Dispatch.Register(1, 2, 'A');
        probe.Dispatch.Register(2, 4, 'B');
        probe.Dispatch.Register(3, 8, 'C');
        probe.Down.UnionWith(['A', 'B', 'C']);
        probe.Press(1, 2, 'A');
        probe.Press(2, 4, 'B');
        probe.Dispatch.Poll();

        Assert.Equal(1, probe.TimerStarts);
        Assert.Equal([(1, 18), (2, 18)], probe.Notices);
        Assert.DoesNotContain('C', probe.Sampled);
        probe.Down.Remove('A');
        probe.Dispatch.Poll();
        Assert.Equal((1, 25), probe.Notices[^1]);
        Assert.Equal(0, probe.TimerStops);

        probe.Sampled.Clear();
        probe.Down.Remove('B');
        probe.Dispatch.Poll();
        probe.Dispatch.Poll();
        Assert.Equal([(int)'B'], probe.Sampled);
        Assert.Equal((2, 25), probe.Notices[^1]);
        Assert.Equal(1, probe.TimerStops);
    }

    /// <summary>A second Win32 press with MOD_NOREPEAT confirms an intervening release.</summary>
    [Fact]
    public void OrdersRapidRepressBeforeTheNextTimerTick()
    {
        var probe = new ReleaseProbe();
        probe.Dispatch.Register(1, 2, 'A');
        probe.Down.Add('A');
        probe.Press(1, 2, 'A');
        probe.Press(1, 2, 'A');
        Assert.Equal([(1, 18), (1, 25), (1, 18)], probe.Notices);

        probe.Down.Clear();
        probe.Dispatch.Poll();
        Assert.Equal([(1, 18), (1, 25), (1, 18), (1, 25)], probe.Notices);
    }

    /// <summary>Unregister, session disconnect and host teardown invalidate pending releases.</summary>
    [Fact]
    public void CancelsPendingReleasesDuringCleanup()
    {
        var probe = new ReleaseProbe();
        probe.Dispatch.Register(1, 2, 'A');
        probe.Dispatch.Register(2, 4, 'B');
        probe.Down.UnionWith(['A', 'B']);
        probe.Press(1, 2, 'A');
        probe.Press(2, 4, 'B');
        probe.Dispatch.Unregister(1, true);
        probe.Dispatch.Suspend();
        probe.Down.Clear();
        probe.Sampled.Clear();
        probe.Dispatch.Poll();
        probe.Press(2, 4, 'B');
        Assert.Empty(probe.Sampled);
        Assert.Equal([(1, 18), (2, 18)], probe.Notices);
        Assert.Equal(1, probe.TimerStops);

        probe.Dispatch.Resume();
        probe.Press(1, 2, 'A');
        probe.Press(2, 4, 'B');
        Assert.Equal([(1, 18), (2, 18), (2, 18), (2, 25)], probe.Notices);

        probe.Down.Add('B');
        probe.Press(2, 4, 'B');
        probe.Dispatch.Clear();
        probe.Dispatch.Resume();
        probe.Dispatch.Poll();
        probe.Press(2, 4, 'B');
        Assert.Equal([(1, 18), (2, 18), (2, 18), (2, 25), (2, 18)], probe.Notices);
        Assert.Equal(2, probe.TimerStops);
    }

    /// <summary>Replacing a registration during its press callback cannot release the replacement.</summary>
    [Fact]
    public void CancelsQuickReleaseWhenTheCallbackReRegisters()
    {
        var probe = new ReleaseProbe();
        probe.Dispatch.Register(1, 2, 'A');
        probe.OnEvent = (id, kind) =>
        {
            if (kind != 18) return;
            probe.Dispatch.Unregister(id, true);
            probe.Dispatch.Register(id, 4, 'B');
        };

        probe.Press(1, 2, 'A');
        probe.Dispatch.Poll();
        Assert.Equal([(1, 18)], probe.Notices);
        Assert.Equal(0, probe.TimerStarts);
        Assert.True(probe.Dispatch.IsRegistered(1));
    }

    /// <summary>Unavailable timers preserve the press and never invent a release.</summary>
    [Fact]
    public void TimerFailureLeavesThePressUsable()
    {
        var probe = new ReleaseProbe { TimerAvailable = false };
        probe.Dispatch.Register(1, 2, 'A');
        probe.Down.Add('A');
        probe.Press(1, 2, 'A');
        probe.Down.Clear();
        probe.Dispatch.Poll();
        Assert.Equal([(1, 18)], probe.Notices);
        Assert.Equal([(int)'A'], probe.Sampled);

        probe.Press(1, 2, 'A');
        Assert.Equal([(1, 18), (1, 18), (1, 25)], probe.Notices);
        Assert.Equal(0, probe.TimerStops);
    }

    private sealed class ReleaseProbe
    {
        internal List<(int Index, int Kind)> Notices { get; } = [];
        internal HashSet<int> Down { get; } = [];
        internal List<int> Sampled { get; } = [];
        internal int TimerStarts { get; private set; }
        internal int TimerStops { get; private set; }
        internal bool TimerAvailable { get; init; } = true;
        internal Action<int, int>? OnEvent { get; set; }
        internal WindowsHotkeyEvents Dispatch { get; }

        internal ReleaseProbe()
        {
            Dispatch = new(key => { Sampled.Add(key); return Down.Contains(key); },
                () => { TimerStarts++; return TimerAvailable; }, () => TimerStops++,
                (index, kind) => { Notices.Add((index, kind)); OnEvent?.Invoke(index, kind); });
            Dispatch.Resume();
        }

        internal void Press(nuint index, uint modifiers, int key) => Dispatch.Press(index, ((uint)key << 16) | modifiers);
    }
}
