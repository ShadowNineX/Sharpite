using System.Text.Json;
using Microsoft.CodeAnalysis;
using static Sharpite.Generator.SymbolMetadata;

namespace Sharpite.Generator;

internal static class TypeScriptTypes
{
    internal static string Format(ITypeSymbol type) => Format(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    private static string Format(ITypeSymbol t, HashSet<ITypeSymbol> stack)
    {
        if (t.TypeKind is TypeKind.TypeParameter or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Error or TypeKind.Dynamic)
            throw new InvalidOperationException($"Unsupported contract type {t}.");
        if (t is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return Format(n.TypeArguments[0], stack) + " | null";
        if (t.NullableAnnotation == NullableAnnotation.Annotated) return Format(t.WithNullableAnnotation(NullableAnnotation.NotAnnotated), stack) + " | null";
        if (t is IArrayTypeSymbol array)
        {
            if (array.Rank != 1) throw new InvalidOperationException($"Unsupported multidimensional array {t}.");
            return array.ElementType.SpecialType == SpecialType.System_Byte
                ? "string" : "Array<" + Format(array.ElementType, stack) + ">";
        }
        var primitive = t.SpecialType switch
        {
            SpecialType.System_String or SpecialType.System_Char or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Decimal => "string",
            SpecialType.System_Boolean => "boolean",
            SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Single or SpecialType.System_Double => "number",
            _ => null
        };
        if (primitive != null) return primitive;
        if (t.ToDisplayString() is "System.Guid" or "System.DateTimeOffset" or "System.DateTime" or
            "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan" or "System.Uri") return "string";
        if (t.SpecialType == SpecialType.System_Object || t.ToDisplayString() == "System.Text.Json.JsonElement") return "unknown";
        if (t.TypeKind == TypeKind.Enum) return FormatEnum(t);
        if (t is not INamedTypeSymbol named || t.SpecialType != SpecialType.None)
            throw new InvalidOperationException($"Unsupported contract type {t}.");
        if (HasJsonConverter(t) || Has(t, "JsonPolymorphicAttribute") || Has(t, "JsonDerivedTypeAttribute"))
            throw new InvalidOperationException($"Custom JSON handling on {t} is not supported.");
        RejectNumberHandling(t);
        if (!stack.Add(t)) throw new InvalidOperationException($"Recursive DTO {t} is not supported.");
        try
        {
            return FormatNamed(named, stack);
        }
        finally { stack.Remove(t); }
    }

    private static string FormatEnum(ITypeSymbol t)
    {
        if (HasJsonConverter(t))
            throw new InvalidOperationException($"Custom JSON converter on enum {t} is not supported.");
        if (t.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute"))
            throw new InvalidOperationException($"Flags enum {t} is not supported in a contract.");
        var members = t.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToArray();
        if (members.Length == 0) throw new InvalidOperationException($"Enum {t} has no named values.");
        return string.Join(" | ", members.Select(f => JsonSerializer.Serialize(
            GetAttribute(f, "JsonStringEnumMemberNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? f.Name)));
    }

    private static string FormatNamed(INamedTypeSymbol named, HashSet<ITypeSymbol> stack)
    {
        var contracts = named.AllInterfaces.Prepend(named);
        var dictionary = contracts.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() is
            "System.Collections.Generic.IDictionary<TKey, TValue>" or
            "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>");
        if (dictionary is not null)
        {
            if (dictionary.TypeArguments[0].SpecialType != SpecialType.System_String)
                throw new InvalidOperationException($"Use string keys for the dictionary {named}.");
            return "Record<string, " + Format(dictionary.TypeArguments[1], stack) + ">";
        }
        var collection = contracts.FirstOrDefault(i =>
            i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
        if (collection is not null) return "Array<" + Format(collection.TypeArguments[0], stack) + ">";
        var namespaceName = named.ContainingNamespace.ToDisplayString();
        if (namespaceName == "System" || namespaceName.StartsWith("System.", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported framework contract type {named}.");
        return FormatProperties(named, stack);
    }

    private static List<IPropertySymbol> CollectProperties(INamedTypeSymbol type)
    {
        var properties = new List<IPropertySymbol>();
        var memberNames = new HashSet<string>(StringComparer.Ordinal);
        var hierarchy = new List<INamedTypeSymbol>();
        if (type.TypeKind == TypeKind.Interface)
        {
            hierarchy.Add(type);
            hierarchy.AddRange(type.AllInterfaces);
        }
        else
        {
            for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
                hierarchy.Add(current);
        }
        foreach (var current in hierarchy)
        {
            RejectNumberHandling(current);
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (Has(property, "JsonIncludeAttribute"))
                    throw new InvalidOperationException($"JsonInclude on {property} is not supported.");
                if (property.DeclaredAccessibility != Accessibility.Public || property.IsStatic || property.IsIndexer ||
                    !memberNames.Add(property.Name) || property.GetMethod?.DeclaredAccessibility != Accessibility.Public)
                    continue;
                properties.Add(property);
            }
            if (current.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && Has(f, "JsonIncludeAttribute")))
                throw new InvalidOperationException($"Included fields on {type} are not supported.");
        }

        return properties;
    }

    // Keep older structural values (including mocks) assignable when adding fields to a desktop response.
    internal static string FormatExtensibleModel(INamedTypeSymbol type, params string[] requiredFields) =>
        FormatProperties(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type },
            new HashSet<string>(requiredFields, StringComparer.Ordinal));

    private static string FormatProperties(INamedTypeSymbol type, HashSet<ITypeSymbol> stack,
        HashSet<string>? requiredFields = null)
    {
        var fields = new List<string>();
        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in CollectProperties(type))
        {
            if (Has(property, "JsonExtensionDataAttribute") || HasJsonConverter(property))
                throw new InvalidOperationException($"Custom JSON handling on {property} is not supported.");
            var ignore = GetAttribute(property, "JsonIgnoreAttribute");
            var condition = ignore?.NamedArguments.FirstOrDefault(p => p.Key == "Condition").Value.Value as int?;
            if (ignore is not null && (condition is null || condition == 1)) continue;
            RejectNumberHandling(property);
            if (condition is not (null or 0 or 2 or 3))
                throw new InvalidOperationException($"Unsupported JSON ignore condition on {property}.");
            var name = GetAttribute(property, "JsonPropertyNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? JavaScriptNames.Camel(property.Name);
            if (!jsonNames.Add(name)) throw new InvalidOperationException($"Conflicting JSON property name '{name}' on {type}.");
            var optional = condition is 2 or 3 || requiredFields?.Contains(name) == false ? "?" : "";
            fields.Add(JsonSerializer.Serialize(name) + optional + ": " + Format(property.Type, stack));
        }
        return "{ " + string.Join("; ", fields) + " }";
    }
}
