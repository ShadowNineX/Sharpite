using System.ComponentModel;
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
}
internal sealed record Contract(string Name, JsonTypeInfo Payload, JsonTypeInfo? Result);

/// <summary>Registration surface used by the generated module initializer.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class GeneratedBindings
{
    private static readonly Dictionary<string, Export> Methods = new(StringComparer.Ordinal);
    private static readonly Dictionary<Type, Contract> Contracts = [];
    private static readonly HashSet<string> EventNames = new(StringComparer.Ordinal);

    /// <summary>Registers a generated method invoker. This API is intended for generated code.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">Declaring service type, or <see langword="null"/> for an explicit export.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Generated invocation and serialization delegate.</param>
    public static void Method(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, CancellationToken, ValueTask<JsonElement>> invoke) =>
        Methods.Add(name, new(service, explicitExport, invoke));

    /// <summary>Registers a generated invoker that distinguishes skipped JavaScript arguments from explicit nulls.</summary>
    /// <param name="name">Wire name of the method.</param>
    /// <param name="service">The exposed service type, if any.</param>
    /// <param name="explicitExport">Whether the method is exported independently of service exposure.</param>
    /// <param name="invoke">Receives the services, argument array, optional omission mask and cancellation token.</param>
    public static void Method(string name, Type? service, bool explicitExport,
        Func<IServiceProvider, JsonElement, string?, CancellationToken, ValueTask<JsonElement>> invoke) =>
        Methods.Add(name, new(service, explicitExport, (services, args, ct) => invoke(services, args, null, ct))
        {
            InvokeOptional = invoke
        });

    /// <summary>Registers a generated event contract.</summary>
    /// <typeparam name="T">Event payload type.</typeparam>
    /// <param name="name">Wire name of the event.</param>
    /// <param name="payload">JSON metadata for the payload.</param>
    public static void Event<T>(string name, JsonTypeInfo<T> payload)
    {
        Contracts.Add(typeof(T), new(name, payload, null));
        EventNames.Add(name);
    }

    /// <summary>Registers a generated frontend request contract.</summary>
    /// <typeparam name="T">Request payload type.</typeparam>
    /// <typeparam name="TResult">Frontend response type.</typeparam>
    /// <param name="name">Wire name of the request.</param>
    /// <param name="payload">JSON metadata for the request.</param>
    /// <param name="result">JSON metadata for the response.</param>
    public static void Request<T, TResult>(string name, JsonTypeInfo<T> payload, JsonTypeInfo<TResult> result)
        => Contracts.Add(typeof(T), new(name, payload, result));

    internal static bool IsEvent(string name) => EventNames.Contains(name);
    internal static Contract Get(Type type) => Contracts.TryGetValue(type, out var item) ? item
        : throw new InvalidOperationException($"No generated contract for {type.Name}. Rebuild the app with Sharpite targets.");
    internal static Export? Find(string name, IReadOnlySet<Type> active) =>
        Methods.TryGetValue(name, out var method) && (method.Explicit ||
            method.Service is not null && active.Contains(method.Service)) ? method : null;
}
