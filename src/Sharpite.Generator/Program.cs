using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sharpite;

try
{
    if (args.Length < 3) throw new ArgumentException("Usage: Sharpite.Generator <sources.txt> <references.txt> <output-directory> [defines]");
    var sources = File.ReadAllLines(args[0]).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    foreach (var source in sources) if (!File.Exists(source)) throw new FileNotFoundException("Source file not found", source);
    var references = File.ReadAllLines(args[1]).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    foreach (var reference in references) if (!File.Exists(reference)) throw new FileNotFoundException("Reference not found", reference);
    var parse = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: args.Length > 3 ? args[3].Split(';', StringSplitOptions.RemoveEmptyEntries) : []);
    var trees = sources.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), parse, p)).ToArray();
    var compilation = CSharpCompilation.Create("Contract", trees, references.Select(p => MetadataReference.CreateFromFile(p)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    var framework = compilation.SourceModule.ReferencedAssemblySymbols
        .SingleOrDefault(assembly => assembly.Identity.Name == "Sharpite")
        ?? throw new InvalidOperationException("The Sharpite framework reference is required.");
    var builderType = framework.GetTypeByMetadataName("Sharpite.SharpiteBuilder")
        ?? throw new InvalidOperationException("The Sharpite builder type is missing.");
    var eventType = framework.GetTypeByMetadataName("Sharpite.IEvent");
    var requestType = framework.GetTypeByMetadataName("Sharpite.IRequest`1");
    var methods = new List<(IMethodSymbol Method, INamedTypeSymbol? Service, string Name, bool Explicit)>();
    var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
    var messages = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
    foreach (var tree in trees)
    {
        var model = compilation.GetSemanticModel(tree);
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            if (model.GetDeclaredSymbol(declaration) is INamedTypeSymbol type &&
                type.DeclaredAccessibility == Accessibility.Public &&
                type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, eventType) ||
                    SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, requestType)))
            {
                messages.Add(type);
            }
        foreach (var inv in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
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
                methods.Add((member, type, prefix + "." + Name(member), false));
            }
        }
        foreach (var decl in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            if (model.GetDeclaredSymbol(decl) is IMethodSymbol m && Has(m, "JsFunctionAttribute"))
                methods.Add((m, m.IsStatic ? null : m.ContainingType, Name(m), true));
    }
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
            if (!global::System.Text.RegularExpressions.Regex.IsMatch(part, @"^[A-Za-z_$][A-Za-z0-9_$]*$") || part is "events" or "requests" or "__proto__")
                throw new InvalidOperationException($"Invalid or reserved JavaScript export name {item.Name}: {FormatLocation(item.Method.Locations.FirstOrDefault())}");
        }
    }
    foreach (var group in methods.GroupBy(x => x.Name).Where(g => g.Count() > 1))
        throw new InvalidOperationException($"Duplicate export '{group.Key}': {string.Join(", ", group.Select(x => FormatLocation(x.Method.Locations.FirstOrDefault())))}");
    foreach (var message in messages)
    {
        var wireName = Camel(message.Name);
        var conflictingMethod = methods.FirstOrDefault(method => method.Name == wireName);
        if (conflictingMethod.Method is not null)
        {
            throw new InvalidOperationException(
                $"Duplicate wire name '{wireName}': {FormatLocation(conflictingMethod.Method.Locations.FirstOrDefault())}, {FormatLocation(message.Locations.FirstOrDefault())}");
        }
    }
    var cs = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
    var body = new StringBuilder();
    var types = new HashSet<string> { "global::System.Object" };
    var js = new StringBuilder();
    var ts = new StringBuilder();
    foreach (var model in new[] { "WindowState", "AppInfo", "DesktopPaths", "DisplayInfo" })
    {
        var type = framework.GetTypeByMetadataName($"Sharpite.{model}")
            ?? throw new InvalidOperationException($"Missing Sharpite.{model}. Rebuild the desktop host and generator together.");
        ts.Append($"export type {model} = {Ts(type)};\n");
    }
    ts.Append("""
        export type SystemTheme = 'light' | 'dark' | 'unknown';
        export type WindowBackdrop = 'none' | 'blur' | 'mica' | 'acrylic';
        export type NotificationResult = 'submitted' | 'bannerMayBeHidden' | 'unavailable';
        export type MenuItem = { separator: true } | { label: string; children: readonly MenuItem[] }
          | { label: string; disabled: true } | { label: string; id: string; checked?: boolean };

        """);
    // Keep an app's existing export named desktop intact.
    var desktopName = "desktop";
    var appExports = methods.Select(method => method.Name.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
    if (appExports.Contains(desktopName)) desktopName = "sharpiteDesktop";
    while (appExports.Contains(desktopName)) desktopName += "_";
    ts.Append($"/** Native capabilities granted to this local window by AllowDesktop. */\nexport const {desktopName}: {{\n");
    js.Append($"export const {desktopName} = {{\n");
    foreach (var group in DesktopMethod.All.GroupBy(method => method.Group))
    {
        ts.Append($"  readonly {group.Key}: {{\n");
        js.Append($"  {group.Key}: {{\n");
        foreach (var method in group)
        {
            var member = method.Name[(group.Key.Length + 1)..];
            ts.Append($"    {member}({method.Parameters}): Promise<{method.Result}>;\n");
            js.Append($"    {member}: (...args) => globalThis.__sharpite.invoke('{method.WireName}', args),\n");
        }
        foreach (var (eventName, callback, type) in DesktopMethod.Events)
        {
            if (!eventName.StartsWith(group.Key + ".", StringComparison.Ordinal)) continue;
            ts.Append($"    {callback}(callback: (state: {type}) => void): () => void;\n");
            js.Append($"    {callback}: callback => globalThis.__sharpite.on('{DesktopMethod.Prefix}{eventName}', callback),\n");
        }
        ts.Append("  };\n");
        js.Append("  },\n");
    }
    ts.Append("};\n");
    js.Append("};\n");
    foreach (var (method, service, name, explicitExport) in methods)
    {
        if (method.IsGenericMethod || method.DeclaredAccessibility != Accessibility.Public || method.ContainingType.IsGenericType || method.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams)) throw new InvalidOperationException($"Unsupported signature: {method.ToDisplayString()}");
        var parameters = method.Parameters.Where(p => p.Type.ToDisplayString() != "System.Threading.CancellationToken").ToArray();
        string Type(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var p in parameters) types.Add(Type(p.Type));
        var returnType = method.ReturnType;
        bool task = returnType is INamedTypeSymbol n && n.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && n.Name is "Task" or "ValueTask";
        ITypeSymbol? result = task ? (returnType as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() : method.ReturnsVoid ? null : returnType;
        if (result != null) types.Add(Type(result));
        string target = service == null ? Type(method.ContainingType) : $"(({Type(service)})(services.GetService(typeof({Type(service)})) ?? throw new global::System.InvalidOperationException(\"Missing service\")))";
        var arguments = method.Parameters.Select(p => p.Type.ToDisplayString() == "System.Threading.CancellationToken" ? "ct" : $"global::System.Text.Json.JsonSerializer.Deserialize(args[{Array.IndexOf(parameters, p)}], SharpiteJsonContext.Default.Options.GetTypeInfo<{Type(p.Type)}>())!");
        string call = $"{target}.@{method.Name}({string.Join(", ", arguments)})";
        body.Append($"global::Sharpite.GeneratedBindings.Method({JsonSerializer.Serialize(name)}, {(service == null ? "null" : $"typeof({Type(service)})")}, {explicitExport.ToString().ToLowerInvariant()}, async (services, args, ct) => {{ if (args.ValueKind != global::System.Text.Json.JsonValueKind.Array || args.GetArrayLength() != {parameters.Length}) throw new global::System.ArgumentException(\"Invalid argument count\"); ");
        if (result == null) body.Append($"{(task ? "await " : "")}{call}; return global::System.Text.Json.JsonElement.Parse(\"null\");");
        else body.Append($"var value = {(task ? "await " : "")}{call}; return global::System.Text.Json.JsonSerializer.SerializeToElement(value!, SharpiteJsonContext.Default.Options.GetTypeInfo<{Type(result)}>());");
        body.Append(" });\n");
        var pieces = name.Split('.');
        if (pieces.Length == 1)
        {
            js.Append($"export const {name} = (...args) => globalThis.__sharpite.invoke({JsonSerializer.Serialize(name)}, args);\n");
            ts.Append(JsDoc(method, parameters, ""));
            ts.Append($"export function {name}({TsParameters(parameters)}): Promise<{TsResult(method)}>;\n");
        }
    }
    foreach (var group in methods.Where(m => m.Name.Contains('.')).GroupBy(m => m.Name.Split('.')[0]))
    {
        js.Append($"export const {group.Key} = {{\n");
        ts.Append($"export const {group.Key}: {{\n");
        foreach (var (method, _, name, _) in group)
        {
            var member = name.Split('.')[1];
            var parameters = method.Parameters.Where(p => p.Type.ToDisplayString() != "System.Threading.CancellationToken").ToArray();
            js.Append($"  {member}: (...args) => globalThis.__sharpite.invoke({JsonSerializer.Serialize(name)}, args),\n");
            ts.Append(JsDoc(method, parameters, "  "));
            ts.Append($"  {member}({TsParameters(parameters)}): Promise<{TsResult(method)}>;\n");
        }
        js.Append("};\n");
        ts.Append("};\n");
    }
    foreach (var group in messages.GroupBy(t => Camel(t.Name)).Where(g => g.Count() > 1))
        throw new InvalidOperationException($"Duplicate event or request name {group.Key}: {string.Join(", ", group.Select(t => FormatLocation(t.Locations.FirstOrDefault())))}");
    var eventJs = new StringBuilder();
    var eventTs = new StringBuilder();
    var requestJs = new StringBuilder();
    var requestTs = new StringBuilder();
    foreach (var message in messages)
    {
        var request = message.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, requestType));
        if (message.IsGenericType || message.IsAbstract) throw new InvalidOperationException($"Unsupported event or request type: {message}");
        var messageType = message.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var name = Camel(message.Name);
        types.Add(messageType);
        if (request == null)
        {
            body.Append($"global::Sharpite.GeneratedBindings.Event<{messageType}>({JsonSerializer.Serialize(name)}, SharpiteJsonContext.Default.Options.GetTypeInfo<{messageType}>());\n");
            eventJs.Append($"  {name}: {{ on: callback => globalThis.__sharpite.on({JsonSerializer.Serialize(name)}, callback) }},\n");
            eventTs.Append($"  {name}: {{ on(callback: (value: {Ts(message)}) => void): () => void }};\n");
        }
        else
        {
            var result = request.TypeArguments[0];
            var resultType = result.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            types.Add(resultType);
            body.Append($"global::Sharpite.GeneratedBindings.Request<{messageType}, {resultType}>({JsonSerializer.Serialize(name)}, SharpiteJsonContext.Default.Options.GetTypeInfo<{messageType}>(), SharpiteJsonContext.Default.Options.GetTypeInfo<{resultType}>());\n");
            requestJs.Append($"  {name}: {{ handle: callback => globalThis.__sharpite.handle({JsonSerializer.Serialize(name)}, callback) }},\n");
            requestTs.Append($"  {name}: {{ handle(callback: (value: {Ts(message)}) => {Ts(result)} | Promise<{Ts(result)}>): () => void }};\n");
        }
    }
    js.Append("export const events = {\n").Append(eventJs).Append("};\nexport const requests = {\n").Append(requestJs).Append("};\n");
    ts.Append("export const events: {\n").Append(eventTs).Append("};\nexport const requests: {\n").Append(requestTs).Append("};\n");
    foreach (var type in types) cs.Append($"[global::System.Text.Json.Serialization.JsonSerializable(typeof({type}))]\n");
    cs.Append("[global::System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = global::System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, Converters = new[] { typeof(SharpiteInt64Converter), typeof(SharpiteUInt64Converter), typeof(SharpiteDecimalConverter) })]\ninternal partial class SharpiteJsonContext : global::System.Text.Json.Serialization.JsonSerializerContext {}\ninternal static class SharpiteGeneratedRegistration { [global::System.Runtime.CompilerServices.ModuleInitializer] internal static void Register() {\n").Append(body).Append("} }\n");
    foreach (var (type, converter) in new[] { ("long", "SharpiteInt64Converter"), ("ulong", "SharpiteUInt64Converter"), ("decimal", "SharpiteDecimalConverter") })
        cs.Append($"internal sealed class {converter} : global::System.Text.Json.Serialization.JsonConverter<{type}> {{ public override {type} Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options) => {type}.Parse(reader.GetString()!, global::System.Globalization.CultureInfo.InvariantCulture); public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {type} value, global::System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue(value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)); }}\n");
    Directory.CreateDirectory(args[2]);
    Write("Bindings.g.cs", cs.ToString()); Write("bindings.js", js.ToString()); Write("bindings.d.ts", ts.ToString());
    void Write(string file, string content) { var path = Path.Combine(args[2], file); if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content); }
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine("Sharpite generator: " + ex.Message); return 1; }
static AttributeData? GetAttribute(ISymbol symbol, string name)
{
    var assemblyName = name.StartsWith("Json", StringComparison.Ordinal) ? "System.Text.Json" : "Sharpite";
    var namespaceName = assemblyName == "Sharpite" ? "Sharpite" : "System.Text.Json.Serialization";
    return symbol.GetAttributes().FirstOrDefault(attribute =>
        attribute.AttributeClass?.Name == name &&
        attribute.AttributeClass.ContainingNamespace.ToDisplayString() == namespaceName &&
        attribute.AttributeClass.ContainingAssembly.Identity.Name == assemblyName);
}

static bool Has(ISymbol symbol, string name) => GetAttribute(symbol, name) is not null;

static bool HasJsonConverter(ISymbol symbol) => symbol.GetAttributes().Any(attribute =>
{
    for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
        if (type.Name == "JsonConverterAttribute" && type.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization" &&
            type.ContainingAssembly.Identity.Name == "System.Text.Json") return true;
    return false;
});

static void RejectNumberHandling(ISymbol symbol)
{
    var attribute = GetAttribute(symbol, "JsonNumberHandlingAttribute");
    if (attribute is not null && attribute.ConstructorArguments.FirstOrDefault().Value is int handling && handling != 0)
        throw new InvalidOperationException($"Unsupported JsonNumberHandling on {symbol}; use strict number handling.");
}

static IEnumerable<IMethodSymbol> ExposedMethods(INamedTypeSymbol type)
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

static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

static bool IsReserved(string name) => name is
    "await" or "break" or "case" or "catch" or "class" or "const" or "continue" or "debugger" or
    "default" or "delete" or "do" or "else" or "enum" or "export" or "extends" or "false" or
    "finally" or "for" or "function" or "if" or "implements" or "import" or "in" or "instanceof" or
    "interface" or "let" or "new" or "null" or "package" or "private" or "protected" or "public" or
    "return" or "static" or "super" or "switch" or "this" or "throw" or "true" or "try" or "typeof" or
    "var" or "void" or "while" or "with" or "yield" or "eval" or "arguments";

static string FormatLocation(Location? location)
{
    if (location is null || !location.IsInSource) return location?.ToString() ?? "unknown location";
    var span = location.GetLineSpan();
    return $"{span.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}";
}

static IEnumerable<(IParameterSymbol Parameter, string Name)> TsParameterNames(IEnumerable<IParameterSymbol> parameters)
{
    var used = new HashSet<string>(StringComparer.Ordinal);
    foreach (var parameter in parameters)
    {
        var name = IsReserved(parameter.Name) ? "_" + parameter.Name : parameter.Name;
        while (!used.Add(name)) name = "_" + name;
        yield return (parameter, name);
    }
}

static string TsParameters(IEnumerable<IParameterSymbol> parameters) =>
    string.Join(", ", TsParameterNames(parameters).Select(item => item.Name + ": " + Ts(item.Parameter.Type)));

static string JsDoc(IMethodSymbol method, IReadOnlyList<IParameterSymbol> parameters, string indent)
{
    var xml = method.GetDocumentationCommentXml();
    if (string.IsNullOrWhiteSpace(xml)) return "";
    XElement? root;
    try { root = XDocument.Parse(xml).Root; }
    catch (XmlException) { return ""; }
    if (root is null) return "";

    var lines = new List<string>();
    var summary = DocumentationText(root.Element("summary"));
    if (summary.Length != 0) lines.Add(summary);
    foreach (var (parameter, name) in TsParameterNames(parameters))
    {
        var element = root.Elements("param").FirstOrDefault(p => (string?)p.Attribute("name") == parameter.Name);
        var description = DocumentationText(element);
        if (description.Length != 0) lines.Add($"@param {name} {description}");
    }
    var returns = DocumentationText(root.Element("returns"));
    if (returns.Length != 0) lines.Add("@returns " + returns);
    if (lines.Count == 0) return "";
    return indent + "/**\n" + string.Concat(lines.Select(line => indent + " * " + line + "\n")) + indent + " */\n";
}

static string DocumentationText(XElement? element)
{
    if (element is null) return "";
    var text = new StringBuilder();
    void Append(XNode node)
    {
        if (node is XText value) text.Append(value.Value);
        else if (node is XElement child)
        {
            if (child.Name.LocalName is "see" or "seealso" or "paramref" or "typeparamref")
            {
                var name = (string?)child.Attribute("langword") ?? (string?)child.Attribute("name") ??
                    (string?)child.Attribute("cref") ?? child.Value;
                text.Append(name.Length > 2 && name[1] == ':' ? name[2..] : name);
            }
            else foreach (var nested in child.Nodes()) Append(nested);
        }
    }
    foreach (var node in element.Nodes()) Append(node);
    // Keep source comments inside JSDoc and prevent injected JSDoc directives.
    return string.Join(" ", text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Replace("*/", "* /", StringComparison.Ordinal)
        .Replace("@", "&#64;", StringComparison.Ordinal);
}

static string Name(IMethodSymbol method)
{
    var attribute = GetAttribute(method, "JsNameAttribute") ?? GetAttribute(method, "JsFunctionAttribute");
    return attribute?.ConstructorArguments.FirstOrDefault().Value as string
        ?? Camel(method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name);
}
static string Ts(ITypeSymbol t) => TsCore(t, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
static string TsCore(ITypeSymbol t, HashSet<ITypeSymbol> stack)
{
    if (t.TypeKind is TypeKind.TypeParameter or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Error or TypeKind.Dynamic)
        throw new InvalidOperationException($"Unsupported contract type {t}.");
    if (t.NullableAnnotation == NullableAnnotation.Annotated) return TsCore(t.WithNullableAnnotation(NullableAnnotation.NotAnnotated), stack) + " | null";
    if (t is IArrayTypeSymbol array)
    {
        if (array.Rank != 1) throw new InvalidOperationException($"Unsupported multidimensional array {t}.");
        return array.ElementType.SpecialType == SpecialType.System_Byte
            ? "string" : "Array<" + TsCore(array.ElementType, stack) + ">";
    }
    if (t is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return TsCore(n.TypeArguments[0], stack) + " | null";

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
    if (t.SpecialType == SpecialType.System_Object) return "unknown";
    if (t.TypeKind == TypeKind.Enum)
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
    if (t is not INamedTypeSymbol || t.SpecialType != SpecialType.None)
        throw new InvalidOperationException($"Unsupported contract type {t}.");
    if (HasJsonConverter(t) || Has(t, "JsonPolymorphicAttribute") || Has(t, "JsonDerivedTypeAttribute"))
        throw new InvalidOperationException($"Custom JSON handling on {t} is not supported.");
    RejectNumberHandling(t);
    if (!stack.Add(t)) throw new InvalidOperationException($"Recursive DTO {t} is not supported.");
    try
    {
        if (t is INamedTypeSymbol named)
        {
            var contracts = named.AllInterfaces.Prepend(named);
            var dictionary = contracts.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() is
                "System.Collections.Generic.IDictionary<TKey, TValue>" or
                "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>");
            if (dictionary is not null)
            {
                if (dictionary.TypeArguments[0].SpecialType != SpecialType.System_String)
                    throw new InvalidOperationException($"Use string keys for the dictionary {t}.");
                return "Record<string, " + TsCore(dictionary.TypeArguments[1], stack) + ">";
            }
            var collection = contracts.FirstOrDefault(i =>
                i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
            if (collection is not null) return "Array<" + TsCore(collection.TypeArguments[0], stack) + ">";
            var namespaceName = named.ContainingNamespace.ToDisplayString();
            if (namespaceName == "System" || namespaceName.StartsWith("System.", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unsupported framework contract type {t}.");
        }
        var properties = new List<IPropertySymbol>();
        var memberNames = new HashSet<string>(StringComparer.Ordinal);
        var type = (INamedTypeSymbol)t;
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
                throw new InvalidOperationException($"Included fields on {t} are not supported.");
        }

        var fields = new List<string>();
        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            if (Has(property, "JsonExtensionDataAttribute") || HasJsonConverter(property))
                throw new InvalidOperationException($"Custom JSON handling on {property} is not supported.");
            var ignore = GetAttribute(property, "JsonIgnoreAttribute");
            var condition = ignore?.NamedArguments.FirstOrDefault(p => p.Key == "Condition").Value.Value as int?;
            if (ignore is not null && (condition is null || condition == 1)) continue;
            RejectNumberHandling(property);
            if (condition is not (null or 0 or 2 or 3))
                throw new InvalidOperationException($"Unsupported JSON ignore condition on {property}.");
            var name = GetAttribute(property, "JsonPropertyNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? Camel(property.Name);
            if (!jsonNames.Add(name)) throw new InvalidOperationException($"Conflicting JSON property name '{name}' on {t}.");
            var optional = condition is 2 or 3 ? "?" : "";
            fields.Add(JsonSerializer.Serialize(name) + optional + ": " + TsCore(property.Type, stack));
        }
        return "{ " + string.Join("; ", fields) + " }";
    }
    finally { stack.Remove(t); }
}
static string TsResult(IMethodSymbol method)
{
    if (method.ReturnsVoid) return "void";
    if (method.ReturnType is INamedTypeSymbol n && n.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" && n.Name is "Task" or "ValueTask") return n.TypeArguments.Length == 0 ? "void" : Ts(n.TypeArguments[0]);
    return Ts(method.ReturnType);
}
