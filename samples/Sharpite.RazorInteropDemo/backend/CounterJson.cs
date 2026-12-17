using System.Text.Json.Serialization;

namespace Sharpite.RazorInteropDemo.backend;

internal sealed record CounterProps(int Value);

[JsonSerializable(typeof(CounterProps))]
internal sealed partial class CounterJson : JsonSerializerContext;
