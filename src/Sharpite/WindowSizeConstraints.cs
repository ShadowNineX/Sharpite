namespace Sharpite;

/// <summary>Independent constraints on a window's content area in logical pixels.</summary>
/// <param name="MinWidth">Minimum width, or null for the system default.</param>
/// <param name="MinHeight">Minimum height, or null for the system default.</param>
/// <param name="MaxWidth">Maximum width, or null for the system default.</param>
/// <param name="MaxHeight">Maximum height, or null for the system default.</param>
public readonly record struct WindowSizeConstraints(int? MinWidth = null, int? MinHeight = null,
    int? MaxWidth = null, int? MaxHeight = null)
{
    internal void Validate()
    {
        if (MinWidth is <= 0 || MinHeight is <= 0 || MaxWidth is <= 0 || MaxHeight is <= 0)
            throw new ArgumentOutOfRangeException(nameof(WindowSizeConstraints), "Size constraints must be positive.");
        if (MinWidth > MaxWidth || MinHeight > MaxHeight)
            throw new ArgumentException("The minimum window size cannot exceed the maximum size.");
    }

    internal WindowSizeConstraints WithPair(bool minimum, int width, int height) => minimum
        ? this with { MinWidth = width == 0 ? null : width, MinHeight = height == 0 ? null : height }
        : this with { MaxWidth = width == 0 ? null : width, MaxHeight = height == 0 ? null : height };
}
