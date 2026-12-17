using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal static class SymbolMetadata
{
    internal static AttributeData? GetAttribute(ISymbol symbol, string name)
    {
        var assemblyName = name.StartsWith("Json", StringComparison.Ordinal) ? "System.Text.Json" : "Sharpite";
        var namespaceName = assemblyName == "Sharpite" ? "Sharpite" : "System.Text.Json.Serialization";
        return symbol.GetAttributes().FirstOrDefault(attribute =>
            attribute.AttributeClass?.Name == name &&
            attribute.AttributeClass.ContainingNamespace.ToDisplayString() == namespaceName &&
            attribute.AttributeClass.ContainingAssembly.Identity.Name == assemblyName);
    }

    internal static bool Has(ISymbol symbol, string name) => GetAttribute(symbol, name) is not null;

    internal static bool HasJsonConverter(ISymbol symbol) => symbol.GetAttributes().Any(attribute =>
    {
        for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
            if (type.Name == "JsonConverterAttribute" && type.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization" &&
                type.ContainingAssembly.Identity.Name == "System.Text.Json") return true;
        return false;
    });

    internal static void RejectNumberHandling(ISymbol symbol)
    {
        var attribute = GetAttribute(symbol, "JsonNumberHandlingAttribute");
        if (attribute is not null && attribute.ConstructorArguments.FirstOrDefault().Value is int handling && handling != 0)
            throw new InvalidOperationException($"Unsupported JsonNumberHandling on {symbol}; use strict number handling.");
    }
}
