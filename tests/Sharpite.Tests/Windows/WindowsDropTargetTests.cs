using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;
using Windows.Win32.System.Memory;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises OLE registration without altering any desktop window.</summary>
public sealed class WindowsDropTargetTests
{
    /// <summary>Temporary windows exercise registration, delivery and revocation on the OLE thread.</summary>
    [Fact]
    public void RegistersAndRevokesOnOleThread()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
            try { Run(); } catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("OLE test failed.", failure);
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void Run()
    {
        var hr = PInvoke.OleInitialize();
        Assert.True(hr.Succeeded);
        try
        {
            var window = PInvoke.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, HWND.HWND_MESSAGE, null, null, null);
            Assert.False(window.IsNull);
            try
            {
                Assert.True(WindowsDropTarget.Set(1, window, true));
                Assert.True(WindowsDropTarget.Set(1, window, true));
                Assert.True(WindowsDropTarget.Set(1, window, false));
                Assert.True(WindowsDropTarget.Set(1, window, false));
                Assert.True(WindowsDropTarget.Set(1, window, true));
                Assert.True(WindowsDropTarget.Set(1, window, false));
                VerifyDrop(window);
            }
            finally { WindowsDropTarget.Set(1, window, false); PInvoke.DestroyWindow(window); }
            VerifyDragPhases();
        }
        finally { PInvoke.OleUninitialize(); }
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void VerifyDrop(HWND window)
    {
        var paths = new List<string>();
        Assert.True(WindowsDropTarget.Set(42, window, true, (id, path) =>
        {
            if (id == 42) paths.Add(path);
            WindowsDropTarget.Set(id, window, false);
        }));
        var target = (IDropTarget*)WindowsDropTarget.Find(window);
        Assert.True(target != null);
        var dataTable = DataVtable();
        var ownerTable = OwnerVtable();
        var fixture = new FixtureData(&dataTable, &ownerTable);
        try
        {
            var data = (IDataObject*)&fixture;
            DROPEFFECT effect = (DROPEFFECT)1;
            target->DragEnter(data, 0, default, &effect);
            Assert.Equal(1u, (uint)effect);
            fixture.RequireTransfers(0);
            target->Drop(data, 0, default, &effect);
            Assert.Equal(1u, (uint)effect);
            Assert.Equal([@"C:\first.txt"], paths);
            fixture.RequireTransfers(1);
            Assert.Equal(0, WindowsDropTarget.Find(window));
        }
        finally { fixture.FreeIfOutstanding(); }
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void VerifyDragPhases()
    {
        var window = PInvoke.CreateWindowEx(0, "STATIC", "", 0, 100, 200, 320, 240, default, null, null, null);
        Assert.False(window.IsNull);
        var dataTable = DataVtable();
        var ownerTable = OwnerVtable();
        var fixture = new FixtureData(&dataTable, &ownerTable);
        try
        {
            var origin = new Point(0, 0);
            Assert.True(PInvoke.ClientToScreen(window, ref origin));
            Assert.NotEqual(Point.Empty, origin);
            POINTL enter = new() { x = origin.X + 11, y = origin.Y + 12 };
            POINTL over = new() { x = origin.X + 23, y = origin.Y + 24 };
            POINTL drop = new() { x = origin.X + 35, y = origin.Y + 36 };

            var phases = new List<(int Id, WindowsDropTarget.DragEvent Event)>();
            var paths = new List<string>();
            bool revokeOnOver = false;
            bool revoked = false;
            bool replaced = false;
            Assert.True(WindowsDropTarget.Set(42, window, true, (_, path) => paths.Add(path), (id, value) =>
            {
                phases.Add((id, value));
                if (!revokeOnOver || value.Phase != WindowsDropTarget.DragPhase.Over) return;
                revoked = WindowsDropTarget.Set(id, window, false);
                replaced = WindowsDropTarget.Set(43, window, true);
            }));

            var target = (IDropTarget*)WindowsDropTarget.Find(window);
            var data = (IDataObject*)&fixture;

            DROPEFFECT effect = (DROPEFFECT)1;
            target->DragEnter(null, 0, enter, &effect);
            Assert.Equal(0u, (uint)effect);
            target->DragLeave();
            Assert.Empty(phases);
            fixture.RequireTransfers(0);

            effect = (DROPEFFECT)1;
            target->DragEnter(data, 0, enter, &effect);
            Assert.Equal(1u, (uint)effect);
            var entered = Assert.Single(phases);
            Assert.Equal(42, entered.Id);
            Assert.Equal(WindowsDropTarget.DragPhase.Enter, entered.Event.Phase);
            Assert.Equal((11, 12), (entered.Event.X, entered.Event.Y));
            Assert.Equal([@"C:\first.txt", @"C:\second.txt"], entered.Event.Paths);
            fixture.RequireTransfers(1);

            target->DragOver(0, over, &effect);
            Assert.Equal(1u, (uint)effect);
            Assert.Equal((42, new WindowsDropTarget.DragEvent(WindowsDropTarget.DragPhase.Over, 23, 24, null)), phases[1]);
            target->DragLeave();
            target->DragLeave();
            Assert.Equal(3, phases.Count);
            Assert.Equal((42, new WindowsDropTarget.DragEvent(WindowsDropTarget.DragPhase.Leave, null, null, null)), phases[2]);
            Assert.Empty(paths);

            target->DragEnter(data, 0, enter, &effect);
            target->Drop(data, 0, drop, &effect);
            target->DragLeave();
            Assert.Equal(1u, (uint)effect);
            Assert.Equal(5, phases.Count);
            Assert.Equal(WindowsDropTarget.DragPhase.Drop, phases[4].Event.Phase);
            Assert.Equal((35, 36), (phases[4].Event.X, phases[4].Event.Y));
            Assert.Equal([@"C:\first.txt", @"C:\second.txt"], phases[4].Event.Paths);
            Assert.Equal([@"C:\first.txt", @"C:\second.txt"], paths);
            fixture.RequireTransfers(3);

            target->DragEnter(data, 0, enter, &effect);
            effect = (DROPEFFECT)2;
            target->Drop(data, 0, drop, &effect);
            Assert.Equal(0u, (uint)effect);
            Assert.Equal(7, phases.Count);
            Assert.Equal(WindowsDropTarget.DragPhase.Leave, phases[6].Event.Phase);
            Assert.Equal(2, paths.Count);
            fixture.RequireTransfers(4);

            effect = (DROPEFFECT)1;
            target->DragEnter(data, 0, enter, &effect);
            revokeOnOver = true;
            target->DragOver(0, over, &effect);
            Assert.True(revoked);
            Assert.True(replaced);
            Assert.Equal(0u, (uint)effect);
            Assert.NotEqual((nint)target, WindowsDropTarget.Find(window));
            fixture.RequireTransfers(5);
        }
        finally
        {
            fixture.FreeIfOutstanding();
            WindowsDropTarget.Set(0, window, false);
            PInvoke.DestroyWindow(window);
        }
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe IDataObject.Vtbl DataVtable() => new()
    {
        QueryGetData_6 = &QueryData,
        GetData_4 = &GetData
    };

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe IUnknown.Vtbl OwnerVtable() => new()
    {
        QueryInterface_1 = &QueryOwner,
        AddRef_2 = &AddRefOwner,
        Release_3 = &ReleaseOwner
    };

    // Both COM objects live on the calling STA's stack through their synchronous callbacks.
    [SupportedOSPlatform("windows10.0.14393")]
    private unsafe struct FixtureData(IDataObject.Vtbl* table, IUnknown.Vtbl* ownerTable)
    {
        internal IDataObject.Vtbl* Vtable = table;
        internal MediumOwner Owner = new() { Vtable = ownerTable };
        internal int Acquisitions;

        internal readonly void RequireTransfers(int expected)
        {
            Assert.Equal(expected, Acquisitions);
            Assert.Equal(expected, Owner.ReleaseCalls);
            Assert.Equal(0, Owner.References);
            Assert.True(Owner.Memory.IsNull, "The medium owner did not free its HGLOBAL.");
        }

        internal void FreeIfOutstanding()
        {
            if (!Owner.Memory.IsNull) Owner.Memory = PInvoke.GlobalFree(Owner.Memory);
        }
    }

    private unsafe struct MediumOwner
    {
        internal IUnknown.Vtbl* Vtable;
        internal HGLOBAL Memory;
        internal int References, ReleaseCalls;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe HRESULT QueryOwner(IUnknown* self, Guid* iid, void** output)
    {
        if (output == null) return (HRESULT)unchecked((int)0x80004003);
        *output = null;
        if (iid == null || *iid != IUnknown.IID_Guid) return (HRESULT)unchecked((int)0x80004002);
        *output = self;
        ((MediumOwner*)self)->References++;
        return (HRESULT)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint AddRefOwner(IUnknown* self) => (uint)++((MediumOwner*)self)->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe uint ReleaseOwner(IUnknown* self)
    {
        var owner = (MediumOwner*)self;
        owner->ReleaseCalls++;
        if (owner->References == 0) return 0;
        if (--owner->References == 0)
            owner->Memory = PInvoke.GlobalFree(owner->Memory);
        return (uint)owner->References;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe HRESULT QueryData(IDataObject* self, FORMATETC* format) =>
        (HRESULT)(format != null && format->cfFormat == 15 && format->tymed == 1 ? 0 : 1);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe HRESULT GetData(IDataObject* self, FORMATETC* format, STGMEDIUM* medium)
    {
        var data = (FixtureData*)self;
        if (data->Owner.References != 0 || !data->Owner.Memory.IsNull)
            return (HRESULT)unchecked((int)0x8000ffff);
        const string paths = "relative.txt\0C:\\first.txt\0C:\\second.txt\0\0";
        var size = (nuint)(20 + paths.Length * sizeof(char));
        var memory = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, size);
        if (memory.IsNull) return (HRESULT)unchecked((int)0x8007000e);
        var bytes = (byte*)PInvoke.GlobalLock(memory);
        if (bytes == null) { PInvoke.GlobalFree(memory); return (HRESULT)unchecked((int)0x8007000e); }
        new Span<byte>(bytes, (int)size).Clear();
        *(uint*)bytes = 20;
        *(int*)(bytes + 16) = 1;
        paths.AsSpan().CopyTo(new Span<char>(bytes + 20, paths.Length));
        PInvoke.GlobalUnlock(memory);
        *medium = default;
        medium->tymed = TYMED.TYMED_HGLOBAL;
        medium->u.hGlobal = memory;
        // Observe native ReleaseStgMedium through COM while this owner still holds the allocation.
        medium->pUnkForRelease = (IUnknown*)&data->Owner;
        data->Owner.Memory = memory;
        data->Owner.References = 1;
        data->Acquisitions++;
        return (HRESULT)0;
    }
}
