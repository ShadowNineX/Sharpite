using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Sharpite.Generator.SymbolMetadata;
using static Sharpite.Generator.JavaScriptNames;

namespace Sharpite.Generator;

internal static class ContractReader
{
    internal static BindingContract Read(CSharpCompilation compilation)
    {
        var framework = compilation.SourceModule.ReferencedAssemblySymbols
            .SingleOrDefault(assembly => assembly.Identity.Name == "Sharpite")
            ?? throw new InvalidOperationException("The Sharpite framework reference is required.");
        var builderType = framework.GetTypeByMetadataName("Sharpite.SharpiteBuilder")
            ?? throw new InvalidOperationException("The Sharpite builder type is missing.");
        var eventType = framework.GetTypeByMetadataName("Sharpite.IEvent");
        var eventAttribute = framework.GetTypeByMetadataName("Sharpite.JsEventAttribute`1");
        var requestType = framework.GetTypeByMetadataName("Sharpite.IRequest`1");
        var throwsAttribute = framework.GetTypeByMetadataName("Sharpite.JsThrowsAttribute`1");
        var exceptionType = framework.GetTypeByMetadataName("Sharpite.JsException");
        var detailedExceptionType = framework.GetTypeByMetadataName("Sharpite.JsException`1");
        var methods = new List<ExportedMethod>();
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var messages = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass is not { } applied || eventAttribute is null ||
                !SymbolEqualityComparer.Default.Equals(applied.OriginalDefinition, eventAttribute)) continue;
            if (applied.TypeArguments[0] is not INamedTypeSymbol type || !IsPublic(type) ||
                !type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, eventType)))
                throw new InvalidOperationException("JsEvent requires a public IEvent message type.");
            messages.Add(type);
        }

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                if (model.GetDeclaredSymbol(declaration) is INamedTypeSymbol type &&
                    type.DeclaredAccessibility == Accessibility.Public &&
                    type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, eventType) ||
                        SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, requestType)))
                {
                    messages.Add(type);
                }
            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol method ||
                    method.Name != "Expose" || method.Arity is not (1 or 2) ||
                    !SymbolEqualityComparer.Default.Equals(method.ContainingType, builderType) ||
                    method.TypeArguments[0] is not INamedTypeSymbol type || !seen.Add(type))
                {
                    continue;
                }

                var prefix = GetAttribute(type, "JsNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string
                    ?? Camel(type.Name.StartsWith('I') && type.Name.Length > 1 && char.IsUpper(type.Name[1])
                        ? type.Name[1..] : type.Name);
                foreach (var member in ExposedMethods(type))
                {
                    AddMethod(member, type, prefix + "." + ExportName(member), false);
                }
            }
            foreach (var decl in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                if (model.GetDeclaredSymbol(decl) is IMethodSymbol m && Has(m, "JsFunctionAttribute"))
                    AddMethod(m, m.IsStatic ? null : m.ContainingType, ExportName(m), true);
        }

        return new(framework, requestType, methods, messages);

        void AddMethod(IMethodSymbol method, INamedTypeSymbol? service, string name, bool explicitExport)
        {
            var binaryInputs = method.Parameters.Where(ExportedMethod.IsBinaryInput).ToArray();
            if (binaryInputs.Length > 1 || binaryInputs.Any(p => p.IsOptional || p.RefKind != RefKind.None))
                throw new InvalidOperationException($"{method} can export at most one required BinaryInput parameter passed by value.");
            var errors = new List<ExportedError>();
            foreach (var attribute in method.GetAttributes())
            {
                if (attribute.AttributeClass is not { } applied ||
                    !SymbolEqualityComparer.Default.Equals(applied.OriginalDefinition, throwsAttribute))
                    continue;

                if (applied.TypeArguments[0] is not INamedTypeSymbol exception)
                    throw new InvalidOperationException($"JsThrows on {method} requires a public sealed JsException.");
                if (!errors.Any(error => SymbolEqualityComparer.Default.Equals(error.Exception, exception)))
                    errors.Add(ReadError(method, exception, exceptionType, detailedExceptionType));
            }
            methods.Add(new(method, service, name, explicitExport, errors));
        }
    }

    private static ExportedError ReadError(IMethodSymbol method, INamedTypeSymbol exception,
        INamedTypeSymbol? exceptionType, INamedTypeSymbol? detailedExceptionType)
    {
        if (exception.IsSealed && !exception.IsGenericType && IsPublic(exception))
        {
            for (var current = exception.BaseType; current is not null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, detailedExceptionType))
                    return new(exception, current.TypeArguments[0]);
                if (SymbolEqualityComparer.Default.Equals(current, exceptionType))
                    return new(exception, null);
            }
        }

        throw new InvalidOperationException($"JsThrows on {method} requires a public sealed, non-generic JsException subclass: {exception}.");
    }

    private static bool IsPublic(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility != Accessibility.Public) return false;
        return true;
    }

    private static IEnumerable<IMethodSymbol> ExposedMethods(INamedTypeSymbol type)
    {
        var candidates = new List<IMethodSymbol>();
        if (type.TypeKind == TypeKind.Interface)
        {
            candidates.AddRange(type.GetMembers().OfType<IMethodSymbol>());
            candidates.AddRange(type.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()));
        }
        else
        {
            var hiddenNames = new HashSet<string>(StringComparer.Ordinal);
            for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                var members = current.GetMembers().OfType<IMethodSymbol>().ToArray();
                candidates.AddRange(members.Where(member => !hiddenNames.Contains(member.Name)));
                hiddenNames.UnionWith(current.GetMembers().Select(member => member.Name));
            }
        }

        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        return candidates.Where(method => seen.Add(method) && method.MethodKind == MethodKind.Ordinary &&
            method.DeclaredAccessibility == Accessibility.Public && !method.IsStatic && !Has(method, "JsIgnoreAttribute"));
    }

    private static string ExportName(IMethodSymbol method)
    {
        var attribute = GetAttribute(method, "JsNameAttribute") ?? GetAttribute(method, "JsFunctionAttribute");
        return attribute?.ConstructorArguments.FirstOrDefault().Value as string
            ?? Camel(method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name);
    }
}
