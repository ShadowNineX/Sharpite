using static System.Buffers.Binary.BinaryPrimitives;

namespace Sharpite;

internal static class MacMachO
{
    private const uint Magic64 = 0xfeedfacf, FatMagic = 0xcafebabe, FatMagic64 = 0xcafebabf;
    internal const uint X64 = 0x01000007, Arm64 = 0x0100000c;
    private const uint Execute = 2, Dylib = 6;
    private const uint VersionMinMacOS = 0x24, BuildVersion = 0x32, PlatformMacOS = 1;

    internal static Dictionary<uint, Version> Read(string path, bool library = false)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        file.ReadExactly(header);
        var kind = library ? Dylib : Execute;
        var magic = ReadUInt32BigEndian(header);
        if (magic is not (FatMagic or FatMagic64))
        {
            var (cpu, minimum) = ReadSlice(file, 0, file.Length, kind);
            return new() { [cpu] = minimum };
        }

        var count = ReadUInt32BigEndian(header[4..]);
        if (count is 0 or > 2) throw Invalid(file, "expected x64, ARM64 or universal x64 and ARM64");
        var wide = magic == FatMagic64;
        var stride = wide ? 32 : 20;
        var tableSize = 8 + count * stride;
        var architectures = new Dictionary<uint, Version>();
        Span<byte> entry = stackalloc byte[32];
        for (var index = 0; index < count; index++)
        {
            file.Position = 8 + index * stride;
            file.ReadExactly(entry[..stride]);
            var expected = ReadUInt32BigEndian(entry);
            var offset = wide ? ReadUInt64BigEndian(entry[8..]) : ReadUInt32BigEndian(entry[8..]);
            var size = wide ? ReadUInt64BigEndian(entry[16..]) : ReadUInt32BigEndian(entry[12..]);
            var length = (ulong)file.Length;
            if (offset < (ulong)tableSize || offset > length || size > length - offset)
                throw Invalid(file, "a universal slice lies outside the file");
            var (cpu, minimum) = ReadSlice(file, (long)offset, (long)size, kind);
            if (cpu != expected || !architectures.TryAdd(cpu, minimum))
                throw Invalid(file, "the universal table has a mismatched or duplicate architecture");
        }
        return architectures;
    }

    private static (uint Cpu, Version Minimum) ReadSlice(FileStream file, long start, long size, uint kind)
    {
        Span<byte> header = stackalloc byte[32];
        if (size < header.Length) throw Invalid(file, "the Mach-O header is truncated");
        file.Position = start;
        file.ReadExactly(header);
        var cpu = ReadUInt32LittleEndian(header[4..]);
        if (ReadUInt32LittleEndian(header) != Magic64 || cpu is not (X64 or Arm64) || ReadUInt32LittleEndian(header[12..]) != kind)
            throw Invalid(file, "expected a 64-bit x64 or ARM64 Mach-O " + (kind == Execute ? "executable" : "library"));

        var count = ReadUInt32LittleEndian(header[16..]);
        var bytes = ReadUInt32LittleEndian(header[20..]);
        if (bytes > size - header.Length || count > bytes / 8) throw Invalid(file, "the load commands are truncated");
        var end = file.Position + bytes;
        uint minimum = 0;
        Span<byte> command = stackalloc byte[8];
        for (var index = 0u; index < count; index++)
        {
            var position = file.Position;
            if (end - position < command.Length) throw Invalid(file, "a load command is truncated");
            file.ReadExactly(command);
            var type = ReadUInt32LittleEndian(command);
            var length = ReadUInt32LittleEndian(command[4..]);
            if (length < 8 || length % 8 != 0 || length > end - position)
                throw Invalid(file, "a load command has an invalid size");
            if (type is VersionMinMacOS or BuildVersion)
            {
                if (length < (type == BuildVersion ? 24 : 16)) throw Invalid(file, "the deployment target is truncated");
                file.ReadExactly(command);
                if (type == VersionMinMacOS) minimum = Math.Max(minimum, ReadUInt32LittleEndian(command));
                else if (ReadUInt32LittleEndian(command) == PlatformMacOS)
                    minimum = Math.Max(minimum, ReadUInt32LittleEndian(command[4..]));
            }
            file.Position = position + length;
        }
        if (minimum == 0) throw Invalid(file, "no macOS deployment target was found");
        return (cpu, new((int)(minimum >> 16), (int)((minimum >> 8) & 255), (int)(minimum & 255)));
    }

    private static InvalidDataException Invalid(FileStream file, string reason) => new($"Invalid macOS image '{file.Name}': {reason}.");
}
