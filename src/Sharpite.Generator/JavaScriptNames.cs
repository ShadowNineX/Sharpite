using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal static class JavaScriptNames
{
    internal static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

    internal static bool IsReserved(string name) => name is
        "await" or "break" or "case" or "catch" or "class" or "const" or "continue" or "debugger" or
        "default" or "delete" or "do" or "else" or "enum" or "export" or "extends" or "false" or
        "finally" or "for" or "function" or "if" or "implements" or "import" or "in" or "instanceof" or
        "interface" or "let" or "new" or "null" or "package" or "private" or "protected" or "public" or
        "return" or "static" or "super" or "switch" or "this" or "throw" or "true" or "try" or "typeof" or
        "var" or "void" or "while" or "with" or "yield" or "eval" or "arguments";

    internal static IEnumerable<(IParameterSymbol Parameter, string Name)> ParameterNames(IEnumerable<IParameterSymbol> parameters)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            var name = IsReserved(parameter.Name) ? "_" + parameter.Name : parameter.Name;
            while (!used.Add(name)) name = "_" + name;
            yield return (parameter, name);
        }
    }
}
