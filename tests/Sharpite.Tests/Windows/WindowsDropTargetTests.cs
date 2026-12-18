using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;
using Windows.Win32.System.Memory;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises OLE registration without altering any desktop window.</summary>
public sealed class WindowsDropTargetTests
{
    /// <summary>A temporary message-only window can register and revoke repeatedly.</summary>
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

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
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
        }
        finally { PInvoke.OleUninitialize(); }
    }

    private static HGLOBAL lastMedium;

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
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
        IDataObject.Vtbl vtable = default;
        vtable.QueryGetData_6 = &QueryData;
        vtable.GetData_4 = &GetData;
        // A COM interface is a pointer to a vtable pointer.
        IDataObject.Vtbl* table = &vtable;
        var data = (IDataObject*)&table;
        DROPEFFECT effect = (DROPEFFECT)1;
        target->DragEnter(data, 0, default, &effect);
        Assert.Equal(1u, (uint)effect);
        target->Drop(data, 0, default, &effect);
        Assert.Equal(1u, (uint)effect);
        Assert.Equal([@"C:\first.txt"], paths);
        Assert.Equal((nuint)0, PInvoke.GlobalSize(lastMedium));
        Assert.Equal(0, WindowsDropTarget.Find(window));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe HRESULT QueryData(IDataObject* self, FORMATETC* format) =>
        (HRESULT)(format != null && format->cfFormat == 15 && format->tymed == 1 ? 0 : 1);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    private static unsafe HRESULT GetData(IDataObject* self, FORMATETC* format, STGMEDIUM* medium)
    {
        const string paths = "C:\\first.txt\0C:\\second.txt\0\0";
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
        lastMedium = memory;
        return (HRESULT)0;
    }
}
