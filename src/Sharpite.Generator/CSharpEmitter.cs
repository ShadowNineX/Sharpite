using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal sealed class CSharpEmitter
{
    private readonly StringBuilder body = new();
    private readonly HashSet<string> types = ["global::System.Object"];

    private static string Type(ITypeSymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    private static readonly SymbolDisplayFormat NullableTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal void WriteMethod(ExportedMethod export)
    {
        var (method, service, name, explicitExport, errors) = export;
        var parameters = export.Parameters;
        foreach (var p in parameters)
            if (!ExportedMethod.IsBinaryInput(p)) types.Add(Type(p.Type));
        var task = export.IsAsync;
        var result = export.Result;
        var streamItem = export.StreamItem;
        var binary = export.IsBinary;
        if (!binary && (streamItem ?? result) is { } serialized) types.Add(Type(serialized));

        var target = service == null ? Type(method.ContainingType)
            : $"(({Type(service)})(services.GetService(typeof({Type(service)})) ?? throw new global::System.InvalidOperationException(\"Missing service\")))";
        var required = export.RequiredCount;
        var optional = required != parameters.Length;
        var arguments = method.Parameters.Select(p => ExportedMethod.IsCancellationToken(p) ? "ct"
            : ExportedMethod.IsBinaryInput(p) ? "input" : Argument(p, Array.IndexOf(parameters, p), required));
        var call = $"{target}.@{method.Name}({string.Join(", ", arguments)})";
        var serviceType = service == null ? "null" : $"typeof({Type(service)})";
        var itemType = streamItem?.ToDisplayString(NullableTypeFormat);
        var registration = itemType is null ? (binary ? "Binary" : "Method") : (binary ? "BinaryStream" : $"Stream<{itemType}>");
        var asyncDelegate = !binary && itemType is null || task ? "async " : "";
        var binaryIndex = export.BinaryIndex;
        var inputArgument = binaryIndex >= 0 ? $"{binaryIndex}, " : "";
        var inputParameter = binaryIndex >= 0 ? "input, " : "";
        var omission = optional || itemType is not null || binary || binaryIndex >= 0 ? "omitted, " : "";
        body.Append($"global::Sharpite.GeneratedBindings.{registration}({JsonSerializer.Serialize(name)}, {serviceType}, ")
            .Append($"{explicitExport.ToString().ToLowerInvariant()}, {inputArgument}{asyncDelegate}(services, args, {omission}{inputParameter}ct) => {{ ")
            .Append("if (args.ValueKind != global::System.Text.Json.JsonValueKind.Array || ")
            .Append(optional
                ? $"args.GetArrayLength() is < {required} or > {parameters.Length}) "
                : $"args.GetArrayLength() != {parameters.Length}) ")
            .Append("throw new global::System.ArgumentException(\"Invalid argument count\"); ");
        if (itemType is not null)
        {
            body.Append(task ? $"return await {call};"
                : $"return global::System.Threading.Tasks.ValueTask.FromResult<global::System.Collections.Generic.IAsyncEnumerable<{itemType}>>({call});");
            if (binary) body.Append(" });\n");
            else body.Append($" }}, SharpiteJsonContext.Default.Options.GetTypeInfo<{itemType}>());\n");
        }
        else if (binary)
        {
            body.Append(task ? $"return await {call};" : $"return global::System.Threading.Tasks.ValueTask.FromResult({call});");
            body.Append(" });\n");
        }
        else
        {
            if (result == null) body.Append($"{(task ? "await " : "")}{call}; return global::System.Text.Json.JsonElement.Parse(\"null\");");
            else body.Append($"var value = {(task ? "await " : "")}{call}; return global::System.Text.Json.JsonSerializer.SerializeToElement(value!, SharpiteJsonContext.Default.Options.GetTypeInfo<{Type(result)}>());");
            body.Append(" });\n");
        }
        foreach (var error in errors)
        {
            var exception = Type(error.Exception);
            var argumentsPrefix = $"{JsonSerializer.Serialize(name)}, {JsonSerializer.Serialize(error.Name)}";
            if (error.Details is { } details)
            {
                var detailsType = details.ToDisplayString(NullableTypeFormat);
                types.Add(Type(details));
                body.Append($"global::Sharpite.GeneratedBindings.Error<{exception}, {detailsType}>({argumentsPrefix}, SharpiteJsonContext.Default.Options.GetTypeInfo<{detailsType}>());\n");
            }
            else body.Append($"global::Sharpite.GeneratedBindings.Error<{exception}>({argumentsPrefix});\n");
        }
    }

    private static string Argument(IParameterSymbol parameter, int index, int required)
    {
        var type = Type(parameter.Type);
        var read = $"global::System.Text.Json.JsonSerializer.Deserialize(args[{index}], SharpiteJsonContext.Default.Options.GetTypeInfo<{type}>())!";
        if (index < required) return read;
        var fallback = OptionalDefaults.Expression(parameter, type);
        return $"(args.GetArrayLength() <= {index} || omitted?[{index}] == '1' ? {fallback} : {read})";
    }

    internal void WriteEvent(string name, INamedTypeSymbol message)
    {
        var messageType = Type(message);
        types.Add(messageType);
        body.Append($"global::Sharpite.GeneratedBindings.Event<{messageType}>({JsonSerializer.Serialize(name)}, SharpiteJsonContext.Default.Options.GetTypeInfo<{messageType}>());\n");
    }

    internal void WriteRequest(string name, INamedTypeSymbol message, ITypeSymbol result)
    {
        var messageType = Type(message);
        types.Add(messageType);
        var resultType = Type(result);
        types.Add(resultType);
        body.Append($"global::Sharpite.GeneratedBindings.Request<{messageType}, {resultType}>({JsonSerializer.Serialize(name)}, SharpiteJsonContext.Default.Options.GetTypeInfo<{messageType}>(), SharpiteJsonContext.Default.Options.GetTypeInfo<{resultType}>());\n");
    }

    internal string Build()
    {
        var cs = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
        // Distinct DTOs can have the same simple name. Keep the framework's built-in
        // names because its source generator also uses them to look up converters.
        var index = 0;
        foreach (var type in types.Order(StringComparer.Ordinal))
        {
            cs.Append($"[global::System.Text.Json.Serialization.JsonSerializable(typeof({type})");
            if (type.StartsWith("global::", StringComparison.Ordinal) && !type.StartsWith("global::System.", StringComparison.Ordinal))
                cs.Append($", TypeInfoPropertyName = \"Contract{index++}\"");
            cs.Append(")]\n");
        }
        cs.Append("[global::System.Text.Json.Serialization.JsonSourceGenerationOptions(")
            .Append("PropertyNamingPolicy = global::System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase, ")
            .Append("UseStringEnumConverter = true, Converters = new[] { typeof(SharpiteInt64Converter), ")
            .Append("typeof(SharpiteUInt64Converter), typeof(SharpiteDecimalConverter) })]\n")
            .Append("internal partial class SharpiteJsonContext : global::System.Text.Json.Serialization.JsonSerializerContext {}\n")
            .Append("internal static class SharpiteGeneratedRegistration { [global::System.Runtime.CompilerServices.ModuleInitializer] ")
            .Append("internal static void Register() {\n").Append(body).Append("} }\n");

        WriteConverter(cs, "long", "SharpiteInt64Converter");
        WriteConverter(cs, "ulong", "SharpiteUInt64Converter");
        WriteConverter(cs, "decimal", "SharpiteDecimalConverter");
        return cs.ToString();
    }

    private static void WriteConverter(StringBuilder cs, string type, string converter)
    {
        cs.Append($"internal sealed class {converter} : global::System.Text.Json.Serialization.JsonConverter<{type}> {{ ")
            .Append($"public override {type} Read(ref global::System.Text.Json.Utf8JsonReader reader, ")
            .Append("global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options) => ")
            .Append($"{type}.Parse(reader.GetString()!, global::System.Globalization.CultureInfo.InvariantCulture); ")
            .Append($"public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {type} value, ")
            .Append("global::System.Text.Json.JsonSerializerOptions options) => ")
            .Append("writer.WriteStringValue(value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)); }\n");
    }
}
