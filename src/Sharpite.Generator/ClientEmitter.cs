using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal sealed class ClientEmitter
{
    private readonly StringBuilder js = new();
    private readonly StringBuilder ts = new();
    private readonly StringBuilder eventJs = new();
    private readonly StringBuilder eventTs = new();
    private readonly StringBuilder requestJs = new();
    private readonly StringBuilder requestTs = new();

    internal string JavaScript => js.ToString();
    internal string TypeScript => ts.ToString();

    internal void WriteDesktop(IAssemblySymbol framework, IEnumerable<ExportedMethod> methods)
    {
        foreach (var model in new[] { "WindowState", "AppInfo", "DesktopPaths", "DisplayInfo" })
        {
            var type = framework.GetTypeByMetadataName($"Sharpite.{model}")
                ?? throw new InvalidOperationException($"Missing Sharpite.{model}. Rebuild the desktop host and generator together.");
            ts.Append($"export type {model} = {TypeScriptTypes.Format(type)};\n");
        }
        ts.Append("""
            export type SystemTheme = 'light' | 'dark' | 'unknown';
            export type TitleBarTheme = 'system' | 'light' | 'dark';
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
    }

    internal void WriteFunction(ExportedMethod export)
    {
        var name = export.Name;
        js.Append($"export const {name} = (...args) => globalThis.__sharpite.invoke({JsonSerializer.Serialize(name)}, args);\n");
        ts.Append(JsDocumentation.Format(export.Method, export.Parameters, ""));
        ts.Append($"export function {name}{Signature(export)};\n");
    }

    internal void WriteServices(IEnumerable<ExportedMethod> methods)
    {
        foreach (var group in methods.Where(m => m.Name.Contains('.')).GroupBy(m => m.Name.Split('.')[0]))
        {
            js.Append($"export const {group.Key} = {{\n");
            ts.Append($"export const {group.Key}: {{\n");
            foreach (var export in group)
            {
                var name = export.Name;
                var member = name.Split('.')[1];
                js.Append($"  {member}: (...args) => globalThis.__sharpite.invoke({JsonSerializer.Serialize(name)}, args),\n");
                ts.Append(JsDocumentation.Format(export.Method, export.Parameters, "  "));
                ts.Append($"  {member}{Signature(export)};\n");
            }
            js.Append("};\n");
            ts.Append("};\n");
        }
    }

    private static string Signature(ExportedMethod export)
    {
        var parameters = JavaScriptNames.ParameterNames(export.Parameters)
            .Select(item => item.Name + ": " + TypeScriptTypes.Format(item.Parameter.Type));
        var arguments = string.Join(", ", parameters);
        var result = export.Result is { } type ? TypeScriptTypes.Format(type) : "void";
        return $"({arguments}): Promise<{result}>";
    }

    internal void WriteEvent(string name, INamedTypeSymbol message)
    {
        var wireName = JsonSerializer.Serialize(name);
        var signature = $"(callback: (value: {TypeScriptTypes.Format(message)}) => void): () => void";
        eventJs.Append($"  {name}: {{\n");
        eventJs.Append($"    on: callback => globalThis.__sharpite.on({wireName}, callback),\n");
        eventJs.Append($"    once: callback => globalThis.__sharpite.once({wireName}, callback),\n");
        eventJs.Append("  },\n");
        eventTs.Append($"  {name}: {{\n");
        eventTs.Append($"    on{signature};\n");
        eventTs.Append("    /** Listen for the next event. Call the returned function to cancel. */\n");
        eventTs.Append($"    once{signature};\n");
        eventTs.Append("  };\n");
    }

    internal void WriteRequest(string name, INamedTypeSymbol message, ITypeSymbol result)
    {
        requestJs.Append($"  {name}: {{ handle: callback => globalThis.__sharpite.handle({JsonSerializer.Serialize(name)}, callback) }},\n");
        var payloadType = TypeScriptTypes.Format(message);
        var resultType = TypeScriptTypes.Format(result);
        requestTs.Append($"  {name}: {{ handle(callback: (value: {payloadType}) => {resultType} | Promise<{resultType}>): () => void }};\n");
    }

    internal void CompleteMessages()
    {
        js.Append("export const events = {\n").Append(eventJs).Append("};\nexport const requests = {\n").Append(requestJs).Append("};\n");
        ts.Append("export const events: {\n").Append(eventTs).Append("};\nexport const requests: {\n").Append(requestTs).Append("};\n");
    }
}
