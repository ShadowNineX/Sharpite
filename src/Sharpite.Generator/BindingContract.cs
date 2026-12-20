using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal sealed record BindingContract(
    IAssemblySymbol Framework,
    INamedTypeSymbol? RequestType,
    IReadOnlyList<ExportedMethod> Methods,
    IReadOnlyCollection<INamedTypeSymbol> Messages);

internal sealed record ExportedError(INamedTypeSymbol Exception, ITypeSymbol? Details)
{
    internal string Name => Exception.Name;
}

internal sealed record ExportedMethod(IMethodSymbol Method, INamedTypeSymbol? Service, string Name, bool Explicit,
    IReadOnlyList<ExportedError> Errors)
{
    // Cancellation comes from the host. It cannot consume a JavaScript argument.
    internal static bool IsCancellationToken(IParameterSymbol parameter) =>
        parameter.Type.ToDisplayString() == "System.Threading.CancellationToken";

    internal IParameterSymbol[] Parameters { get; } = Method.Parameters.Where(p => !IsCancellationToken(p)).ToArray();

    internal static bool IsBinaryInput(IParameterSymbol parameter) =>
        parameter.Type.ToDisplayString() == "Sharpite.BinaryInput";

    internal int BinaryIndex => Array.FindIndex(Parameters, IsBinaryInput);

    internal int RequiredCount => Array.FindLastIndex(Parameters, p => !p.IsOptional) + 1;

    internal bool IsAsync { get; } = Method.ReturnType is INamedTypeSymbol type &&
        type.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && type.Name is "Task" or "ValueTask";

    internal ITypeSymbol? Result => IsAsync
        ? ((INamedTypeSymbol)Method.ReturnType).TypeArguments.FirstOrDefault()
        : Method.ReturnsVoid ? null : Method.ReturnType;

    internal ITypeSymbol? StreamItem => Result is INamedTypeSymbol type &&
        type.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IAsyncEnumerable<T>"
        ? type.TypeArguments[0] : null;

    internal bool IsBinary => (StreamItem ?? Result)?.ToDisplayString() == "Sharpite.BinaryResult";
}
