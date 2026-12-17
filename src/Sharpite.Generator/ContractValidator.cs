using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using static Sharpite.Generator.JavaScriptNames;

namespace Sharpite.Generator;

internal static class ContractValidator
{
    internal static void ValidateExports(BindingContract contract)
    {
        var methods = contract.Methods;
        var topLevelFunctions = methods.Where(item => !item.Name.Contains('.')).Select(item => item.Name).ToHashSet();
        foreach (var item in methods)
        {
            var path = item.Name.Split('.');
            if (path.Length > 2 || IsReserved(path[0]))
                throw new InvalidOperationException($"Invalid JavaScript export '{item.Name}' at {FormatLocation(item.Method.Locations.FirstOrDefault())}.");
            if (path.Length == 2 && topLevelFunctions.Contains(path[0]))
            {
                var other = methods.First(method => method.Name == path[0]);
                throw new InvalidOperationException($"Conflicting JavaScript exports '{other.Name}' and '{item.Name}': " +
                    $"{FormatLocation(other.Method.Locations.FirstOrDefault())}, {FormatLocation(item.Method.Locations.FirstOrDefault())}");
            }
            foreach (var part in path)
            {
                if (!Regex.IsMatch(part, @"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1))
                    || part is "events" or "requests" or "__proto__")
                    throw new InvalidOperationException($"Invalid or reserved JavaScript export name {item.Name}: {FormatLocation(item.Method.Locations.FirstOrDefault())}");
            }
        }
        foreach (var group in methods.GroupBy(x => x.Name).Where(g => g.Count() > 1))
            throw new InvalidOperationException($"Duplicate export '{group.Key}': {string.Join(", ", group.Select(x => FormatLocation(x.Method.Locations.FirstOrDefault())))}");
        foreach (var message in contract.Messages)
        {
            var wireName = Camel(message.Name);
            var conflictingMethod = methods.FirstOrDefault(method => method.Name == wireName);
            if (conflictingMethod is not null)
            {
                throw new InvalidOperationException(
                    $"Duplicate wire name '{wireName}': {FormatLocation(conflictingMethod.Method.Locations.FirstOrDefault())}, {FormatLocation(message.Locations.FirstOrDefault())}");
            }
        }
    }

    internal static void ValidateSignature(IMethodSymbol method)
    {
        if (method.IsGenericMethod || method.DeclaredAccessibility != Accessibility.Public ||
            method.ContainingType.IsGenericType || method.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams))
            throw new InvalidOperationException($"Unsupported signature: {method.ToDisplayString()}");
    }

    internal static void ValidateMessageNames(IEnumerable<INamedTypeSymbol> messages)
    {
        foreach (var group in messages.GroupBy(t => Camel(t.Name)).Where(g => g.Count() > 1))
            throw new InvalidOperationException($"Duplicate event or request name {group.Key}: {string.Join(", ", group.Select(t => FormatLocation(t.Locations.FirstOrDefault())))}");
    }

    private static string FormatLocation(Location? location)
    {
        if (location is null || !location.IsInSource) return location?.ToString() ?? "unknown location";
        var span = location.GetLineSpan();
        return $"{span.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}";
    }
}
