using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>An incoming page message and its authenticated host context. Page data is untrusted.</summary>
/// <param name="WindowName">Configured name of the sending window.</param>
/// <param name="SourceOrigin">Committed origin as seen by the host.</param>
/// <param name="Platform">The host platform.</param>
/// <param name="Operation">The message kind, for example invoke, stream or subscribe.</param>
/// <param name="Command">The exact target name.</param>
/// <param name="Data">The page payload, if any.</param>
/// <param name="Omitted">Argument omission mask, if any.</param>
/// <param name="Binary">Binary encoding, if present. Raw uploads occur after admission.</param>
/// <param name="BinaryLength">Size declared by the sender, if present.</param>
public sealed record IpcMessage(string WindowName, string SourceOrigin, string Platform, string Operation,
    string Command, JsonElement? Data, string? Omitted, string? Binary, int? BinaryLength);

/// <summary>Decision from a trusted isolation worker. Only the JSON payload can be replaced.</summary>
public sealed class IpcDecision
{
    private IpcDecision(bool allowed, JsonElement? data) => (Allowed, Data) = (allowed, data);
    internal bool Allowed { get; }
    internal JsonElement? Data { get; }

    /// <summary>Admit the original message to the normal origin and permission checks.</summary>
    public static IpcDecision Allow { get; } = new(true, null);
    /// <summary>Reject the operation without dispatching it.</summary>
    public static IpcDecision Deny { get; } = new(false, null);

    /// <summary>Admit a message with a replacement payload to the normal permission and schema checks.</summary>
    /// <param name="data">A non-null JSON payload. Calls and streams require an argument array.</param>
    /// <returns>The decision with a private copy of the replacement payload.</returns>
    public static IpcDecision Replace(JsonElement data) =>
        data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? throw new ArgumentException("Supply a concrete JSON payload.", nameof(data)) : new(true, data.Clone());
}

public sealed partial class WindowOptions
{
    internal IsolationWorker? IpcWorker;

    /// <summary>Filters incoming bridge messages in a separate trusted process per document.</summary>
    /// <param name="executable">Absolute path to the packaged executable running <see cref="IpcIsolation.Run"/>.</param>
    /// <param name="arguments">Fixed application-owned arguments. Do not pass credentials or user input.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseIpcIsolation(string executable, params string[] arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            OperatingSystem.IsWindows() && !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use an existing, absolute executable path.", nameof(executable));
        if (arguments.Any(value => value is null || value.Contains('\0')))
            throw new ArgumentException("Invalid worker arguments.", nameof(arguments));
        IpcWorker = new(Path.GetFullPath(executable), [.. arguments]);
        return this;
    }
}

/// <summary>Entry point for a dedicated IPC filter process started by Sharpite.</summary>
public static class IpcIsolation
{
    /// <summary>Processes the private input stream until the document closes. Reserve standard input and output for Sharpite.</summary>
    /// <param name="filter">A trusted, bounded operation that inspects or replaces each page payload.</param>
    /// <returns>Zero on normal EOF, or a failure code if the channel or callback failed.</returns>
    public static int Run(Func<IpcMessage, IpcDecision> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var json = IsolationJson.Default;
            long sequence = 0;
            while (Read(input, json.IsolationRequest) is { } request)
            {
                if (request.Sequence != ++sequence) return 1;
                var decision = filter(request.Message);
                Write(output, new IsolationResponse(sequence, decision.Allowed, decision.Data), json.IsolationResponse);
            }
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return 1; }
    }

    // Escaping a UTF-16 code unit can take six ASCII bytes. Leave room for
    // the trusted context around a two-million-character page envelope.
    private const int MaxFrame = 13 * 1024 * 1024;
    internal static async Task<IsolationResponse> ExchangeAsync(Stream input, Stream output, IsolationRequest request,
        CancellationToken token)
    {
        var json = IsolationJson.Default;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, json.IsolationRequest);
        if (bytes.Length > MaxFrame) throw new InvalidDataException("Isolation message too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await input.WriteAsync(header, token).ConfigureAwait(false);
        await input.WriteAsync(bytes, token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);
        await output.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrame) throw new InvalidDataException("Invalid isolation reply size.");
        var reply = new byte[length];
        await output.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(reply, json.IsolationResponse) ?? throw new InvalidDataException("Missing isolation reply.");
    }

    internal static void Write<T>(Stream stream, T value, JsonTypeInfo<T> type)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        if (bytes.Length > MaxFrame) throw new InvalidDataException("Isolation message too large.");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        stream.Write(header);
        stream.Write(bytes);
        stream.Flush();
    }

    internal static T? Read<T>(Stream stream, JsonTypeInfo<T> type) where T : class
    {
        Span<byte> header = stackalloc byte[4];
        if (stream.Read(header[..1]) == 0) return null;
        stream.ReadExactly(header[1..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrame) throw new InvalidDataException("Invalid isolation message size.");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Missing isolation message.");
    }
}

internal sealed record IsolationWorker(string Executable, string[] Arguments);
internal sealed record IsolationRequest(long Sequence, IpcMessage Message);
internal sealed record IsolationResponse(long Sequence, bool Allowed, JsonElement? Replacement);

[JsonSourceGenerationOptions(MaxDepth = 68, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(IsolationRequest))]
[JsonSerializable(typeof(IsolationResponse))]
internal sealed partial class IsolationJson : JsonSerializerContext;
