using System.Text.Json.Serialization;

namespace StarterNamespace.Components;

internal sealed record CounterProps(int Value);

[JsonSerializable(typeof(CounterProps))]
internal sealed partial class CounterJson : JsonSerializerContext;
