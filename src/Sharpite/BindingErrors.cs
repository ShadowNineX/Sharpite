using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>Declares a specific application error that this method may send to the page.</summary>
/// <typeparam name="TException">A sealed error class with a public, page-safe message.</typeparam>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class JsThrowsAttribute<TException> : Attribute where TException : JsException;

/// <summary>An application error that a binding can explicitly declare for JavaScript.</summary>
/// <param name="code">Stable identifier for handling this failure in the UI.</param>
/// <param name="message">Public description safe to show to the calling page.</param>
public abstract class JsException(string code, string message) : Exception(message)
{
    internal string PublicMessage { get; } = message ?? throw new ArgumentNullException(nameof(message));

    /// <summary>Gets the application-defined error code.</summary>
    public string Code { get; } = !string.IsNullOrWhiteSpace(code) ? code
        : throw new ArgumentException("Supply an error code.", nameof(code));
}

/// <summary>An application error with a typed payload for the calling page.</summary>
/// <typeparam name="TDetails">The page-safe data contract.</typeparam>
/// <param name="code">Stable identifier for this failure.</param>
/// <param name="message">Public error message.</param>
/// <param name="details">Only include fields the page may read.</param>
public abstract class JsException<TDetails>(string code, string message, TDetails details) : JsException(code, message)
{
    /// <summary>Gets the additional data sent with a declared error.</summary>
    public TDetails Details { get; } = details;
}

internal sealed record BindingError(string Type, string Code, string Message, JsonElement Details);

public static partial class GeneratedBindings
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Method, Type Exception), Func<JsException, BindingError>> Errors = new();

    /// <summary>Registers a declared error for one generated method.</summary>
    /// <typeparam name="TException">The exact application error type.</typeparam>
    /// <param name="method">Wire name of the method.</param>
    /// <param name="name">Name of the generated JavaScript error class.</param>
    public static void Error<TException>(string method, string name) where TException : JsException =>
        Register(Errors, (method, typeof(TException)), error => new(name, error.Code, error.PublicMessage, JsonElement.Parse("null")));

    /// <summary>Registers a declared error with JSON metadata for its details.</summary>
    /// <typeparam name="TException">The exact application error type.</typeparam>
    /// <typeparam name="TDetails">The declared details payload.</typeparam>
    /// <param name="method">Wire name of the method.</param>
    /// <param name="name">Name of the generated JavaScript error class.</param>
    /// <param name="details">Source-generated metadata for the payload.</param>
    public static void Error<TException, TDetails>(string method, string name, JsonTypeInfo<TDetails> details)
        where TException : JsException<TDetails> =>
        Register(Errors, (method, typeof(TException)), error => new(name, error.Code, error.PublicMessage,
            JsonSerializer.SerializeToElement(((TException)error).Details, details)));

    internal static JsonElement? DeclaredError(string method, Exception exception)
    {
        if (exception is not JsException error || !Errors.TryGetValue((method, error.GetType()), out var encode))
            return null;
        try { return JsonSerializer.SerializeToElement(encode(error), BridgeJson.Default.BindingError); }
        catch (Exception)
        {
            // A failing details getter or serializer must still settle the pending call.
            return null;
        }
    }
}
