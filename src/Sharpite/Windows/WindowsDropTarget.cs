using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;
using Windows.Win32.System.SystemServices;
using Windows.Win32.UI.Shell;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
// OLE owns a COM reference while registered. All registration and delivery run on the UI STA.
internal static unsafe class WindowsDropTarget // sonda-ignore: cs/unsafe-code
{
    internal enum DragPhase { Enter, Over, Drop, Leave }
    internal readonly record struct DragEvent(DragPhase Phase, int? X, int? Y, IReadOnlyList<string>? Paths);

    private struct Target
    {
        internal IDropTarget.Vtbl* Vtable;
        internal int References, Id, Active, Acceptable;
        // Reading IDataObject can pump the STA and dispatch another drag phase before returning.
        internal uint DragRevision;
        internal bool DragReported;
        internal nint Owner;
    }
    private static readonly Dictionary<nint, (nint Pointer, Action<int, string> Deliver, Action<int, DragEvent>? Drag)> Targets = [];
    internal static nint Find(HWND hwnd) => Targets.GetValueOrDefault((nint)hwnd).Pointer;
    private static readonly IDropTarget.Vtbl* Vtable = CreateVtable();
    private static readonly Guid UnknownId = new("00000000-0000-0000-c000-000000000046");

    private static IDropTarget.Vtbl* CreateVtable()
    {
        var table = (IDropTarget.Vtbl*)NativeMemory.AllocZeroed((nuint)sizeof(IDropTarget.Vtbl));
        table->QueryInterface_1 = &QueryInterface;
        table->AddRef_2 = &AddRef;
        table->Release_3 = &Release;
        table->DragEnter_4 = &DragEnter;
        table->DragOver_5 = &DragOver;
        table->DragLeave_6 = &DragLeave;
        table->Drop_7 = &Drop;
        return table;
    }

    internal static bool Set(int id, HWND hwnd, bool enable, Action<int, string>? deliver = null, Action<int, DragEvent>? drag = null)
    {
        if (hwnd.IsNull) return false;
        var key = (nint)hwnd;
        if (enable)
        {
            if (Targets.ContainsKey(key)) return true;
            var target = (Target*)NativeMemory.AllocZeroed((nuint)sizeof(Target));
            target->Vtable = Vtable;
            target->References = 1;
            target->Id = id;
            target->Owner = key;
            target->Active = 1;
            if (!PInvoke.RegisterDragDrop(hwnd, (IDropTarget*)target).Succeeded) { NativeMemory.Free(target); return false; }
            Targets.Add(key, ((nint)target, deliver ?? Deliver, drag));
            return true;
        }
        if (!Targets.TryGetValue(key, out var value)) return true;
        var existing = (Target*)value.Pointer;
        existing->Active = 0;
        if (!PInvoke.RevokeDragDrop(hwnd).Succeeded) { existing->Active = 1; return false; }
        Targets.Remove(key);
        ReleaseCore(existing);
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT QueryInterface(IDropTarget* self, Guid* iid, void** output)
    {
        if (output == null) return (HRESULT)unchecked((int)0x80004003);
        *output = null;
        if (iid == null || (*iid != IDropTarget.IID_Guid && *iid != UnknownId))
            return (HRESULT)unchecked((int)0x80004002);
        *output = self;
        Interlocked.Increment(ref ((Target*)self)->References);
        return (HRESULT)0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRef(IDropTarget* self) => (uint)Interlocked.Increment(ref ((Target*)self)->References);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(IDropTarget* self) => ReleaseCore((Target*)self);
    private static uint ReleaseCore(Target* target)
    {
        var refs = Interlocked.Decrement(ref target->References);
        if (refs == 0) NativeMemory.Free(target);
        return (uint)refs;
    }
    private static void Deliver(int id, string path) => WindowsHost.Emit(id, 17, path);

    private static FORMATETC Format() => new() { cfFormat = 15, dwAspect = 1, lindex = -1, tymed = 1 };
    private static bool Supports(IDataObject* data)
    {
        if (data == null) return false;
        var format = Format();
        return data->QueryGetData(&format).Value == 0;
    }

    private static bool IsCurrent(Target* target, uint revision) => target->Active != 0 && target->DragRevision == revision;

    private static bool TryClientPoint(Target* target, POINTL screen, out Point client)
    {
        client = new(screen.x, screen.y);
        return PInvoke.ScreenToClient((HWND)target->Owner, ref client);
    }

    private static void ReportDrag(Target* target, DragEvent value)
    {
        // A subscriber can revoke or replace the registration, or throw into this COM callback.
        if (target->Active == 0) return;
        try { Targets[target->Owner].Drag?.Invoke(target->Id, value); }
        catch { }
    }

    private static List<string> ReadPaths(IDataObject* data)
    {
        List<string> paths = [];
        var format = Format();
        STGMEDIUM medium = default;
        try { data->GetData(&format, &medium); }
        catch (COMException) { return paths; }
        try
        {
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.u.hGlobal.IsNull) return paths;
            var drop = (HDROP)(nint)medium.u.hGlobal;
            uint count = PInvoke.DragQueryFile(drop, uint.MaxValue, default(PWSTR), 0);
            for (uint i = 0; i < count; i++)
            {
                uint length = PInvoke.DragQueryFile(drop, i, default(PWSTR), 0);
                if (length is 0 or >= 32768) continue;
                var buffer = new char[length + 1];
                if (PInvoke.DragQueryFile(drop, i, buffer) == 0) continue;
                var path = new string(buffer, 0, (int)length);
                if (Path.IsPathFullyQualified(path)) paths.Add(path);
            }
        }
        finally { PInvoke.ReleaseStgMedium(&medium); }
        return paths;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT DragEnter(IDropTarget* self, IDataObject* data, MODIFIERKEYS_FLAGS keys, POINTL point, DROPEFFECT* effect)
    {
        var target = (Target*)self;
        Interlocked.Increment(ref target->References);
        try
        {
            uint revision = ++target->DragRevision;
            target->Acceptable = 0;
            target->DragReported = false;
            bool supported = target->Active != 0 && Supports(data);
            if (IsCurrent(target, revision))
            {
                target->Acceptable = supported ? 1 : 0;
                if (supported && effect != null && ((uint)*effect & 1) != 0
                    && Targets[target->Owner].Drag is not null && TryClientPoint(target, point, out var client))
                {
                    var paths = ReadPaths(data);
                    if (paths.Count != 0 && IsCurrent(target, revision))
                    {
                        target->DragReported = true;
                        ReportDrag(target, new(DragPhase.Enter, client.X, client.Y, paths.AsReadOnly()));
                    }
                }
            }
            ApplyEffect(target, revision, effect);
        }
        catch { if (effect != null) *effect = 0; }
        finally { ReleaseCore(target); }
        return (HRESULT)0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT DragOver(IDropTarget* self, MODIFIERKEYS_FLAGS keys, POINTL point, DROPEFFECT* effect)
    {
        var target = (Target*)self;
        Interlocked.Increment(ref target->References);
        try
        {
            uint revision = target->DragRevision;
            if (target->Active != 0 && target->DragReported && TryClientPoint(target, point, out var client))
                ReportDrag(target, new(DragPhase.Over, client.X, client.Y, null));
            ApplyEffect(target, revision, effect);
        }
        finally { ReleaseCore(target); }
        return (HRESULT)0;
    }

    private static void ApplyEffect(Target* target, uint revision, DROPEFFECT* effect)
    {
        if (effect != null) *effect = IsCurrent(target, revision) && target->Acceptable != 0 && ((uint)*effect & 1) != 0 ? (DROPEFFECT)1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT DragLeave(IDropTarget* self)
    {
        var target = (Target*)self;
        Interlocked.Increment(ref target->References);
        try
        {
            target->DragRevision++;
            target->Acceptable = 0;
            var reported = target->DragReported;
            target->DragReported = false;
            if (reported) ReportDrag(target, new(DragPhase.Leave, null, null, null));
        }
        finally { ReleaseCore(target); }
        return (HRESULT)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT Drop(IDropTarget* self, IDataObject* data, MODIFIERKEYS_FLAGS keys, POINTL point, DROPEFFECT* effect)
    {
        var target = (Target*)self;
        Interlocked.Increment(ref target->References);
        uint revision = ++target->DragRevision;
        bool reportLeave = target->DragReported;
        target->DragReported = false;
        target->Acceptable = 0;
        try
        {
            if (effect == null) return (HRESULT)0;
            var allowed = (uint)*effect;
            *effect = 0;
            if (target->Active == 0 || (allowed & 1) == 0 || !Supports(data)) return (HRESULT)0;
            if (!IsCurrent(target, revision)) return (HRESULT)0;
            Point client = default;
            bool hasPoint = Targets[target->Owner].Drag is not null && TryClientPoint(target, point, out client);
            var paths = ReadPaths(data);
            if (paths.Count == 0 || !IsCurrent(target, revision)) return (HRESULT)0;
            *effect = (DROPEFFECT)1;
            if (hasPoint)
            {
                reportLeave = false;
                ReportDrag(target, new(DragPhase.Drop, client.X, client.Y, paths.AsReadOnly()));
            }
            foreach (var path in paths)
            {
                if (!IsCurrent(target, revision)) break;
                Targets[target->Owner].Deliver(target->Id, path);
            }
        }
        catch { if (effect != null) *effect = 0; }
        finally
        {
            if (reportLeave && IsCurrent(target, revision)) ReportDrag(target, new(DragPhase.Leave, null, null, null));
            ReleaseCore(target);
        }
        return (HRESULT)0;
    }
}
