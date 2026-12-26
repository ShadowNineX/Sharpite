using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>Explicitly exports a method to JavaScript without exporting its containing service type.</summary>
/// <param name="name">Optional JavaScript name; otherwise the generator derives one from the method.</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class JsFunctionAttribute(string? name = null) : Attribute
{
    /// <summary>Gets the optional JavaScript name.</summary>
    public string? Name { get; } = name;
}

/// <summary>Overrides the generated JavaScript name of a service or method.</summary>
/// <param name="name">The name to expose.</param>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Interface)]
public sealed class JsNameAttribute(string name) : Attribute
{
    /// <summary>Gets the configured JavaScript name.</summary>
    public string Name { get; } = name;
}

/// <summary>Excludes a method from generated JavaScript bindings.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class JsIgnoreAttribute : Attribute;

/// <summary>Marks a payload that the host can emit to subscribed frontend documents.</summary>
public interface IEvent;
/// <summary>Marks a request handled by frontend code.</summary>
/// <typeparam name="TResult">The response type returned by the frontend handler.</typeparam>
public interface IRequest<TResult>;

internal sealed record Export(Type? Service, bool Explicit,
    Func<IServiceProvider, JsonElement, CancellationToken, ValueTask<JsonElement>> Invoke)
{
    internal Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<JsonElement>>? InvokeOptional { get; init; }
    internal Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<BinaryResult>>? InvokeBinary { get; init; }
    internal Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, IAsyncEnumerable<BindingValue>>? InvokeStream { get; init; }
    internal Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<JsonElement>>? InvokeInput { get; init; }
    internal int BinaryIndex { get; init; } = -1;
}
internal readonly record struct BindingValue(JsonElement Json, BinaryResult? Binary = null);
internal sealed record Contract(string Name, JsonTypeInfo Payload, JsonTypeInfo? Result);

/// <summary>Registration surface used by the generated module initializer.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class GeneratedBindings
{
    // Independent assembly initializers can run concurrently, even after the host starts.
    private static readonly ConcurrentDictionary<string, Export> Methods = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, Contract> Contracts = new();
    private static readonly ConcurrentDictionary<string, byte> EventNames = new(StringComparer.Ordinal);

    private static void Register<TKey, TValue>(ConcurrentDictionary<TKey, TValue> registry, TKey key, TValue value)
        where TKey : notnull
    {
        if (!registry.TryAdd(key, value))
            throw new ArgumentException($"A binding for '{key}' has already been registered.");
    }

    /// <summary>Registers a generated method invoker. This API is intended for generated code.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">Declaring service type, or <see langword="null"/> for an explicit export.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Generated invocation and serialization delegate.</param>
    public static void Method(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, CancellationToken, ValueTask<JsonElement>> invoke) =>
        Register(Methods, name, new(service, explicitExport, invoke));

    /// <summary>Registers a generated invoker that distinguishes skipped JavaScript arguments from explicit nulls.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Receives the services, argument array, optional omission mask and cancellation token.</param>
    public static void Method(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<JsonElement>> invoke) =>
        Register(Methods, name, new(service, explicitExport, (services, args, ct) => invoke(services, args, null, ct))
        {
            InvokeOptional = invoke
        });

    /// <summary>Registers a generated invoker that produces a sequence of typed values.</summary>
    /// <typeparam name="T">Stream item type.</typeparam>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Creates the sequence from the calling document's services and arguments.</param>
    /// <param name="item">JSON metadata for each streamed value.</param>
    public static void Stream<T>(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<IAsyncEnumerable<T>>> invoke,
        JsonTypeInfo<T> item) => RegisterStream(name, service, explicitExport, -1,
            (services, args, omitted, _, token) => invoke(services, args, omitted, token),
            value => new(JsonSerializer.SerializeToElement(value, item)));

    /// <summary>Registers a generated invoker that returns binary data.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Creates the binary result from the calling document's services and arguments.</param>
    public static void Binary(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<BinaryResult>> invoke) =>
        Register(Methods, name, new(service, explicitExport, static (_, _, _) => throw new InvalidOperationException("Expected a binary response."))
        {
            InvokeBinary = (services, args, omitted, _, token) => invoke(services, args, omitted, token)
        });

    /// <summary>Registers a generated invoker that streams binary data.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Creates the sequence from the calling document's services and arguments.</param>
    public static void BinaryStream(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<IAsyncEnumerable<BinaryResult>>> invoke) =>
        RegisterStream(name, service, explicitExport, -1,
            (services, args, omitted, _, token) => invoke(services, args, omitted, token),
            static value => new(default, value));

    private static void RegisterStream<T>(string name, Type? service, bool explicitExport, int binaryIndex,
        Func<IServiceProvider, JsonElement, string?, BinaryInput, CancellationToken, ValueTask<IAsyncEnumerable<T>>> invoke,
        Func<T, BindingValue> encode)
    {
        Register(Methods, name, new(service, explicitExport, static (_, _, _) => throw new InvalidOperationException("Expected a stream."))
        {
            InvokeStream = Enumerate,
            BinaryIndex = binaryIndex
        });

        async IAsyncEnumerable<BindingValue> Enumerate(IServiceProvider services, JsonElement args, string? omitted, BinaryInput input,
            [EnumeratorCancellation] CancellationToken token)
        {
            var source = await invoke(services, args, omitted, input, token).ConfigureAwait(false);
            await foreach (var value in source.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return encode(value);
            }
        }
    }

    /// <summary>Registers a generated event contract.</summary>
    /// <typeparam name="T">Event payload type.</typeparam>
    /// <param name="name">Wire name of the event.</param>
    /// <param name="payload">JSON metadata for the payload.</param>
    public static void Event<T>(string name, JsonTypeInfo<T> payload)
    {
        Register(Contracts, typeof(T), new(name, payload, null));
        EventNames.TryAdd(name, 0);
    }

    /// <summary>Registers a generated frontend request contract.</summary>
    /// <typeparam name="T">Request payload type.</typeparam>
    /// <typeparam name="TResult">Frontend response type.</typeparam>
    /// <param name="name">Wire name of the request.</param>
    /// <param name="payload">JSON metadata for the request.</param>
    /// <param name="result">JSON metadata for the response.</param>
    public static void Request<T, TResult>(string name, JsonTypeInfo<T> payload, JsonTypeInfo<TResult> result)
        => Register(Contracts, typeof(T), new(name, payload, result));

    internal static bool IsEvent(string name) => EventNames.ContainsKey(name);
    internal static bool HasEvent(Type type) => Contracts.TryGetValue(type, out var item) && item.Result is null;
    internal static Contract Get(Type type) => Contracts.TryGetValue(type, out var item) ? item
        : throw new InvalidOperationException($"No generated contract for {type.Name}. Rebuild the app with Sharpite targets.");
    internal static Export? Find(string name, IReadOnlySet<Type> active) =>
        Methods.TryGetValue(name, out var method) && (method.Explicit ||
            method.Service is not null && active.Contains(method.Service)) ? method : null;
}
