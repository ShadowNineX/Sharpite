using System.Runtime.Versioning;
using Windows.Win32.Foundation;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the cursor lease with a simulated desktop and never calls ClipCursor.</summary>
public sealed class WindowsCursorConfinementTests
{
    private static readonly RECT Desktop = new() { left = -1200, top = -20, right = 1440, bottom = 900 };
    private static readonly RECT Client = new() { left = -675, top = 45, right = -100, bottom = 500 };
    private static readonly RECT Moved = new() { left = -700, top = 35, right = -150, bottom = 600 };
    private static readonly RECT Foreign = new() { left = 20, top = 40, right = 300, bottom = 400 };

    /// <summary>A known external clip is never overwritten or released.</summary>
    [Fact]
    public void RefusesAClipAlreadyOwnedElsewhere()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture { Current = Foreign };
        Assert.False(fixture.Lease.Acquire(fixture.Owner));
        Assert.True(fixture.Lease.Release(fixture.Owner));
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Empty(fixture.Writes);
        Assert.Equal(0, fixture.TimerStarts);
    }

    /// <summary>A move updates an owned clip, and a focus loss releases it without later reacquisition.</summary>
    [Fact]
    public void FollowsValidGeometryAndReleasesWhenFocusIsLost()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        Assert.True(fixture.Lease.IsHeld(fixture.Owner));
        Assert.False(fixture.Lease.Acquire(fixture.Other));
        Assert.False(fixture.Lease.Release(fixture.Other));
        var replacement = new WindowsFrame(1, false, false, TitleBarTheme.System) { Handle = fixture.Owner.Handle };
        Assert.False(fixture.Lease.IsHeld(replacement));
        Assert.False(fixture.Lease.Release(replacement));
        fixture.Desired = Moved;
        Assert.True(fixture.Lease.Refresh(fixture.Owner));
        fixture.Focused = null;
        fixture.Lease.Poll();
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Equal<RECT?>([Client, Moved, null], fixture.Writes);

        fixture.Focused = fixture.Owner;
        fixture.Lease.Poll();
        Assert.Equal(3, fixture.Writes.Count);
        Assert.Equal(1, fixture.TimerStarts);
        Assert.Equal(1, fixture.TimerStops);
    }

    /// <summary>Observing a different shared clip revokes the lease without a write.</summary>
    [Fact]
    public void DoesNotClearOrRecaptureAfterAnotherProcessChangesTheClip()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.Current = Foreign;
        fixture.Desired = Moved;
        fixture.Lease.Poll();
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.True(fixture.Lease.Release(fixture.Owner));
        Assert.Equal<RECT?>([Client], fixture.Writes);
        Assert.Equal(1, fixture.TimerStops);
    }

    /// <summary>An unavailable input desktop defers release and prevents acquires until safe cleanup.</summary>
    [Fact]
    public void KeepsOnlyPendingCleanupAcrossDesktopSwitch()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.InputDesktop = false;
        Assert.False(fixture.Lease.Release());
        Assert.True(fixture.Lease.IsHeld(fixture.Owner));
        Assert.False(fixture.Lease.Acquire(fixture.Owner));
        Assert.False(fixture.Lease.Acquire(fixture.Other));
        fixture.Lease.Poll();
        Assert.Equal<RECT?>([Client], fixture.Writes);

        fixture.InputDesktop = true;
        fixture.Lease.Poll();
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Equal<RECT?>([Client, null], fixture.Writes);
        Assert.Equal(1, fixture.TimerStops);
    }

    /// <summary>A held Escape key releases the active lease through the scoped watchdog.</summary>
    [Fact]
    public void ReleasesOnEscapeAndDoesNotPollKeysWithoutAnActiveTarget()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture { EscapeDown = true };
        fixture.Lease.Poll();
        Assert.Equal(0, fixture.EscapeReads);
        Assert.False(fixture.Lease.Acquire(fixture.Owner));
        Assert.Empty(fixture.Writes);

        fixture.EscapeDown = false;
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.EscapeDown = true;
        fixture.Lease.Poll();
        int reads = fixture.EscapeReads;
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        fixture.Lease.Poll();
        Assert.Equal(reads, fixture.EscapeReads);
        Assert.Equal<RECT?>([Client, null], fixture.Writes);

        fixture.EscapeDown = false;
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.Focused = fixture.Other;
        reads = fixture.EscapeReads;
        fixture.Lease.Poll();
        Assert.Equal(reads, fixture.EscapeReads);
        Assert.Equal<RECT?>([Client, null, Client, null], fixture.Writes);
    }

    /// <summary>A failed write, failed watchdog or unreadable native state keeps other owners safe.</summary>
    [Fact]
    public void HandlesUnconfirmedAcquisitionAndRelease()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture { TimerAvailable = false };
        Assert.False(fixture.Lease.Acquire(fixture.Owner));
        Assert.Empty(fixture.Writes);

        fixture.TimerAvailable = true;
        fixture.WriteAvailable = false;
        Assert.False(fixture.Lease.Acquire(fixture.Owner));
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        fixture.WriteAvailable = true;
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.ReadAvailable = false;
        Assert.False(fixture.Lease.Release(fixture.Owner));
        Assert.True(fixture.Lease.IsHeld(fixture.Owner));
        fixture.ReadAvailable = true;
        fixture.Current = Foreign;
        fixture.Lease.Poll();
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Equal<RECT?>([Client, Client], fixture.Writes);
    }

    /// <summary>A client covering every desktop coordinate requires no clip or timer.</summary>
    [Fact]
    public void FullDesktopClientNeedsNoSharedStateChange()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture { Desired = Desktop };
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Empty(fixture.Writes);
        Assert.Equal(0, fixture.TimerStarts);
    }

    /// <summary>A fresh explicit request can finish cleanup left by an earlier host shutdown.</summary>
    [Fact]
    public void FreshRequestCanRetireAnOldPendingRelease()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.InputDesktop = false;
        Assert.False(fixture.Lease.Release());
        fixture.InputDesktop = true;
        fixture.Focused = fixture.Other;
        fixture.Desired = Moved;
        Assert.True(fixture.Lease.Acquire(fixture.Other));
        Assert.True(fixture.Lease.IsHeld(fixture.Other));
        Assert.False(fixture.Lease.IsHeld(fixture.Owner));
        Assert.Equal<RECT?>([Client, null, Moved], fixture.Writes);
    }

    /// <summary>A frame replaced during a foreground hit test cannot rewrite its replacement's clip.</summary>
    [Fact]
    public void RechecksOwnershipAfterAReentrantWindowMessage()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Lease.Acquire(fixture.Owner));
        fixture.Desired = Moved;
        fixture.DuringTargetSnapshot = () =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
            Assert.True(fixture.Lease.Release(fixture.Owner));
            fixture.Focused = fixture.Other;
            fixture.Desired = Foreign;
            Assert.True(fixture.Lease.Acquire(fixture.Other));
        };
        Assert.False(fixture.Lease.Refresh(fixture.Owner));
        Assert.True(fixture.Lease.IsHeld(fixture.Other));
        Assert.Equal<RECT?>([Client, null, Foreign], fixture.Writes);
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private sealed class Fixture
    {
        internal readonly WindowsFrame Owner = new(1, false, false, TitleBarTheme.System) { Handle = (HWND)(nint)1 };
        internal readonly WindowsFrame Other = new(2, false, false, TitleBarTheme.System) { Handle = (HWND)(nint)2 };
        internal readonly List<RECT?> Writes = [];
        internal readonly WindowsCursorLease Lease;
        internal WindowsFrame? Focused;
        internal RECT Current = Desktop;
        internal RECT? Desired = Client;
        internal bool InputDesktop = true, TimerAvailable = true, WriteAvailable = true, ReadAvailable = true;
        internal bool EscapeDown;
        internal int TimerStarts, TimerStops, EscapeReads;
        internal Action? DuringTargetSnapshot;

        internal Fixture()
        {
            Focused = Owner;
            Lease = new(() => InputDesktop, TargetClip,
                () => ReadAvailable ? Current : null, () => Desktop, Write,
                () => { EscapeReads++; return EscapeDown; },
                () => { TimerStarts++; return TimerAvailable; }, () => TimerStops++);
        }

        private RECT? TargetClip(WindowsFrame frame)
        {
            RECT? result = ReferenceEquals(frame, Focused) ? Desired : null;
            var callback = DuringTargetSnapshot;
            DuringTargetSnapshot = null;
            callback?.Invoke();
            return result;
        }

        private bool Write(RECT? clip)
        {
            Assert.True(InputDesktop);
            Writes.Add(clip);
            if (!WriteAvailable) return false;
            Current = clip ?? Desktop;
            return true;
        }
    }
}
