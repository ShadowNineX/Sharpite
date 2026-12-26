using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

public static partial class GeneratedBindings
{
    /// <summary>Registers a generated invoker with one binary argument and a JSON result.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="binaryIndex">Position of the binary argument in the JavaScript signature.</param>
    /// <param name="invoke">Generated invocation and serialization delegate.</param>
    public static void Method(string name, Type? service, bool explicitExport, int binaryIndex,
        Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<JsonElement>> invoke) =>
        Register(Methods, name, new(service, explicitExport, static (_, _, _) => throw new InvalidOperationException("Expected a binary input."))
        {
            BinaryIndex = binaryIndex,
            InvokeInput = invoke
        });

    /// <summary>Registers a generated invoker with one binary argument and a binary result.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="binaryIndex">Position of the binary argument in the JavaScript signature.</param>
    /// <param name="invoke">Generated invocation delegate.</param>
    public static void Binary(string name, Type? service, bool explicitExport, int binaryIndex,
        Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<BinaryResult>> invoke) =>
        Register(Methods, name, new(service, explicitExport, static (_, _, _) => throw new InvalidOperationException("Expected a binary input."))
        {
            BinaryIndex = binaryIndex,
            InvokeBinary = invoke
        });

    /// <summary>Registers a generated invoker with one binary argument and a JSON sequence.</summary>
    /// <typeparam name="T">Stream item type.</typeparam>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="binaryIndex">Position of the binary argument in the JavaScript signature.</param>
    /// <param name="invoke">Generated invocation delegate.</param>
    /// <param name="item">JSON metadata for each streamed value.</param>
    public static void Stream<T>(string name, Type? service, bool explicitExport, int binaryIndex,
        Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<IAsyncEnumerable<T>>> invoke,
        JsonTypeInfo<T> item) => RegisterStream(name, service, explicitExport, binaryIndex, invoke,
            value => new(JsonSerializer.SerializeToElement(value, item)));

    /// <summary>Registers a generated invoker with one binary argument and a binary sequence.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="binaryIndex">Position of the binary argument in the JavaScript signature.</param>
    /// <param name="invoke">Generated invocation delegate.</param>
    public static void BinaryStream(string name, Type? service, bool explicitExport, int binaryIndex,
        Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<IAsyncEnumerable<BinaryResult>>> invoke) =>
        RegisterStream(name, service, explicitExport, binaryIndex, invoke, static value => new(default, value));
}
