namespace Sharpite;

internal enum WindowsFrameColorPart { Caption, Text, Border }

internal sealed class WindowsFrameColorState
{
    internal const uint SystemDefault = uint.MaxValue;
    private readonly uint[] applied = [SystemDefault, SystemDefault, SystemDefault];

    internal bool HasOverrides => applied[0] != SystemDefault || applied[1] != SystemDefault || applied[2] != SystemDefault;

    internal bool Apply(WindowsFrameColors? colors, Func<WindowsFrameColorPart, uint, bool> write, bool verifyAll = false)
    {
        ReadOnlySpan<uint> desired = [
            colors?.Caption?.ColorRef ?? SystemDefault,
            colors?.Text?.ColorRef ?? SystemDefault,
            colors?.Border?.ColorRef ?? SystemDefault
        ];
        Span<uint> previous = stackalloc uint[3];
        applied.AsSpan().CopyTo(previous);
        for (int index = 0; index < desired.Length; index++)
        {
            if (!verifyAll && desired[index] == applied[index]) continue;
            if (!write((WindowsFrameColorPart)index, desired[index]))
            {
                for (int changed = index - 1; changed >= 0; changed--)
                {
                    if (applied[changed] != previous[changed] && write((WindowsFrameColorPart)changed, previous[changed]))
                        applied[changed] = previous[changed];
                }
                return false;
            }
            applied[index] = desired[index];
        }
        return true;
    }
}
