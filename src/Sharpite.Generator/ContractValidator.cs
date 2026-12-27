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
                if (!IsIdentifier(part)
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

    internal static IReadOnlyCollection<ExportedError> ValidateErrors(IReadOnlyList<ExportedMethod> methods)
    {
        var methodExports = methods.Select(method => method.Name.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        var errors = new Dictionary<string, ExportedError>(StringComparer.Ordinal);
        foreach (var error in methods.SelectMany(method => method.Errors))
        {
            var name = error.Name;
            var location = FormatLocation(error.Exception.Locations.FirstOrDefault());
            if (!IsIdentifier(name) || IsReserved(name) || IsReservedErrorName(name))
                throw new InvalidOperationException($"Invalid or reserved JavaScript error name '{name}': {location}");
            if (methodExports.Contains(name))
                throw new InvalidOperationException($"JavaScript error name '{name}' conflicts with a method or service export: {location}");
            if (errors.TryGetValue(name, out var previous) &&
                !SymbolEqualityComparer.Default.Equals(previous.Exception, error.Exception))
            {
                var previousLocation = FormatLocation(previous.Exception.Locations.FirstOrDefault());
                throw new InvalidOperationException($"Duplicate JavaScript error name '{name}': {previousLocation}, {location}");
            }
            errors.TryAdd(name, error);
        }
        return errors.Values;
    }

    private static bool IsIdentifier(string name) =>
        Regex.IsMatch(name, @"\A[A-Za-z_$][A-Za-z0-9_$]*\z", RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));

    private static bool IsReservedErrorName(string name) =>
        name is "Error" or "AggregateError" or "EvalError" or "RangeError" or "ReferenceError" or "SyntaxError" or
            "TypeError" or "URIError" or "ErrorConstructor" or "Array" or "Promise" or "Record" or
            "any" or "bigint" or "boolean" or "never" or "number" or "object" or "string" or "symbol" or "undefined" or "unknown" or
            "globalThis" or "then" or "__proto__" or "events" or "requests" or "desktop" or
            "WindowState" or "AppInfo" or "DesktopPaths" or "DisplayInfo" or
            "SystemTheme" or "TitleBarTheme" or "TaskbarProgressState" or "SettingValue" or
            "WindowBackdrop" or "NotificationResult" or "MenuItem" or
            "FileDialogFilter" or "FileDialogOptions" or "FolderDialogOptions" ||
        name.TrimEnd('_') == "sharpiteDesktop";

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
