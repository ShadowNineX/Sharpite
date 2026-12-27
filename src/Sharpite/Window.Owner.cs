namespace Sharpite;

public sealed partial class WindowOptions
{
    internal string? OwnerName { get; private set; }

    /// <summary>Makes this top-level window a nonmodal companion to another window in the same application.</summary>
    /// <param name="name">Name of an already open window or an earlier window definition.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Each window has its own document and permissions. When an owner closes, Sharpite
    /// detaches its companions and requests a normal, cancellable close for each one.</remarks>
    public WindowOptions OwnedBy(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name == Name) throw new ArgumentException("A window cannot own itself.", nameof(name));
        if (NativeChild is not null) throw new InvalidOperationException("A child window cannot also have an owner.");
        if (NativeOwnerHandle != 0) throw new InvalidOperationException("Choose either a Sharpite owner or a native owner.");
        OwnerName = name;
        return this;
    }

    internal WindowOptions WithoutOwner()
    {
        var copy = (WindowOptions)MemberwiseClone();
        copy.OwnerName = null;
        return copy;
    }
}

public sealed partial class Window
{
    /// <summary>Gets the current native owner, or <see langword="null"/> for an independent window.</summary>
    public Window? Owner { get; internal set; }

    internal bool ReleasingChildren { get; set; }
}

public sealed partial class SharpiteApp
{
    private bool ReleaseOwnedWindows(Window owner)
    {
        // Win32 would destroy owned HWNDs before Chromium detaches and before a
        // companion can cancel its own close. Use normal close requests instead.
        owner.ReleasingChildren = true;
        foreach (var child in windows.Values)
        {
            if (child.Owner != owner) continue;
            if (Native.sp_extra(child.Id, Feature.Owner, 0, "") == 0)
            {
                owner.ReleasingChildren = false;
                Report(new("native", "Could not detach the owned window.", child.Name));
                return false;
            }
            child.Owner = null;
            child.Close();
        }
        return true;
    }
}
