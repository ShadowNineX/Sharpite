namespace Sharpite;

/// <summary>Receives one binary argument from a JavaScript binding call.</summary>
/// <param name="Bytes">The bytes supplied by the calling document.</param>
public readonly record struct BinaryInput(ReadOnlyMemory<byte> Bytes);
