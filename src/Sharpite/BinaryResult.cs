namespace Sharpite;

/// <summary>Returns bytes to JavaScript as an ArrayBuffer from a binding or stream.</summary>
/// <param name="Bytes">The bytes to deliver. Sharpite takes a snapshot before sending them.</param>
public readonly record struct BinaryResult(ReadOnlyMemory<byte> Bytes);
