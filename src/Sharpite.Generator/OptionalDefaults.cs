using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sharpite.Generator;

// Keep defaults in C# so callers get the contract's exact enum, decimal and 64-bit values.
internal static class OptionalDefaults
{
    internal static string Expression(IParameterSymbol parameter, string type)
    {
        if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue is null)
            return $"default({type})!";

        var literal = parameter.ExplicitDefaultValue switch
        {
            double.NaN => "double.NaN",
            double.PositiveInfinity => "double.PositiveInfinity",
            double.NegativeInfinity => "double.NegativeInfinity",
            float.NaN => "float.NaN",
            float.PositiveInfinity => "float.PositiveInfinity",
            float.NegativeInfinity => "float.NegativeInfinity",
            float value => SyntaxFactory.Literal(value).Text,
            double value => SyntaxFactory.Literal(value).Text,
            decimal value => SyntaxFactory.Literal(value).Text,
            long value => SyntaxFactory.Literal(value).Text,
            ulong value => SyntaxFactory.Literal(value).Text,
            uint value => SyntaxFactory.Literal(value).Text,
            DateTime value => $"new global::System.DateTime({value.Ticks}L)",
            var value => SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)
        };
        return $"({type})({literal})";
    }
}
