using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace Sharpite.Generator;

internal sealed class ClientEmitter
{
    private readonly StringBuilder javascript = new();
    private readonly StringBuilder declarations = new();
    private readonly StringBuilder module = new("""
        declare const globalThis: {
          readonly Error: ErrorConstructor;
          readonly __sharpite: {
            invoke<T>(name: string, args: readonly unknown[]): Promise<T>;
            isBindingError(error: unknown): error is { name: string; message: string; code: string; details: unknown };
            on<T>(name: string, callback: (value: T) => void): () => void;
            once<T>(name: string, callback: (value: T) => void): () => void;
            handle<T, R>(name: string, callback: (value: T) => R): () => void;
          };
        };

        """);
    private readonly StringBuilder eventJs = new();
    private readonly StringBuilder eventTs = new();
    private readonly StringBuilder requestJs = new();
    private readonly StringBuilder requestTs = new();

    internal string JavaScript => javascript.ToString();
    internal string Declarations => declarations.ToString();
    internal string TypeScript => module.ToString();

    // The .ts implementation gets the same public signatures and docs as
    // the .d.ts client. Contextual typing also checks every bridge forwarding call.
    private void WriteObject(string name, StringBuilder types, StringBuilder members, string docs = "",
        StringBuilder? typedMembers = null)
    {
        var signature = $"{docs}export const {name}: {{\n{types}}}";
        var value = $"{{\n{members}}}";
        javascript.Append($"export const {name} = {value};\n");
        declarations.Append($"{signature};\n");
        module.Append($"{signature} = {{\n{typedMembers ?? members}}};\n");
    }

    internal void WriteDesktop(IAssemblySymbol framework, IEnumerable<ExportedMethod> methods)
    {
        var ts = new StringBuilder();
        var js = new StringBuilder();
        foreach (var model in new[] { "WindowState", "AppInfo", "DesktopPaths", "DisplayInfo" })
        {
            var type = framework.GetTypeByMetadataName($"Sharpite.{model}")
                ?? throw new InvalidOperationException($"Missing Sharpite.{model}. Rebuild the desktop host and generator together.");
            ts.Append($"export type {model} = {TypeScriptTypes.Format(type)};\n");
        }
        ts.Append("""
            export type SystemTheme = 'light' | 'dark' | 'unknown';
            export type TitleBarTheme = 'system' | 'light' | 'dark';
            export type TaskbarProgressState = 'normal' | 'paused' | 'error';
            export type SettingValue = null | boolean | number | string | readonly SettingValue[] | { readonly [key: string]: SettingValue };
            export type WindowBackdrop = 'none' | 'blur' | 'mica' | 'acrylic';
            export type NotificationResult = 'submitted' | 'bannerMayBeHidden' | 'unavailable';
            export type FolderDialogOptions = { title?: string; initialDirectory?: string | null };
            export type FileDialogOptions = FolderDialogOptions & { extensions?: readonly string[] };
            export type MenuItem = { separator: true } | { label: string; children: readonly MenuItem[] }
              | { label: string; disabled: true } | { label: string; id: string; checked?: boolean };

            """);
        // Keep an app's existing export named desktop intact.
        var desktopName = "desktop";
        var appExports = methods.Select(method => method.Name.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        if (appExports.Contains(desktopName)) desktopName = "sharpiteDesktop";
        while (appExports.Contains(desktopName)) desktopName += "_";
        declarations.Append(ts);
        module.Append(ts);
        ts.Clear();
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
        WriteObject(desktopName, ts, js, "/** Native capabilities granted to this local window by AllowDesktop. */\n");
    }

    internal void WriteError(ExportedError error)
    {
        var (exception, details) = error;
        var name = exception.Name;
        var detailsType = details is null ? "null" : TypeScriptTypes.Format(details);
        var parameters = details is null ? "message, code" : "message, code, details";
        var typedParameters = details is null ? "message: string, code: string" : $"message: string, code: string, details: {detailsType}";
        var header = $"export class {name} extends globalThis.Error {{\n";
        var properties = $"  readonly code: string;\n  readonly details: {detailsType};\n";
        var implementation = $$"""
            {
                super(message);
                this.name = {{JsonSerializer.Serialize(name)}};
                this.code = code;
                this.details = {{(details is null ? "null" : "details")}};
              }
            }

            """;

        javascript.Append($"{header}  constructor({parameters}) {implementation}");
        declarations.Append($"export declare class {name} extends globalThis.Error {{\n{properties}  constructor({typedParameters});\n}}\n");
        module.Append($"{header}{properties}  constructor({typedParameters}) {implementation}");
    }

    internal void WriteFunction(ExportedMethod export)
    {
        var name = export.Name;
        var docs = JsDocumentation.Format(export, "");
        javascript.Append($"export const {name} = {FunctionBody(export, typed: false, "")};\n");
        declarations.Append($"{docs}export function {name}{Signature(export)};\n");
        module.Append($"{docs}export const {name}: {Signature(export, " => ")} = {FunctionBody(export, typed: true, "")};\n");
    }

    internal void WriteServices(IEnumerable<ExportedMethod> methods)
    {
        foreach (var group in methods.Where(m => m.Name.Contains('.')).GroupBy(m => m.Name.Split('.')[0]))
        {
            var js = new StringBuilder();
            var ts = new StringBuilder();
            var typedMembers = new StringBuilder();
            foreach (var export in group)
            {
                var member = export.Name.Split('.')[1];
                js.Append($"  {member}: {FunctionBody(export, typed: false, "  ")},\n");
                typedMembers.Append($"  {member}: {FunctionBody(export, typed: true, "  ")},\n");
                ts.Append(JsDocumentation.Format(export, "  "));
                ts.Append($"  {member}{Signature(export)};\n");
            }
            WriteObject(group.Key, ts, js, typedMembers: typedMembers);
        }
    }

    private static string FunctionBody(ExportedMethod export, bool typed, string indent)
    {
        var wireName = JsonSerializer.Serialize(export.Name);
        if (export.Errors.Count == 0) return $"(...args) => globalThis.__sharpite.invoke({wireName}, args)";

        var resultType = typed ? $"<{ResultType(export)}>" : "";
        var reason = "error";
        while (export.Errors.Any(error => error.Name == reason)) reason = "_" + reason;
        var catchParameter = typed ? $"({reason}: unknown)" : reason;
        var arguments = "args";
        while (export.Errors.Any(error => error.Name == arguments)) arguments = "_" + arguments;
        var invoke = $"(...{arguments}) => globalThis.__sharpite.invoke{resultType}({wireName}, {arguments})";
        var cases = new StringBuilder();
        foreach (var error in export.Errors)
        {
            var details = error.Details is null ? "" :
                $", {reason}.details" + (typed ? $" as {error.Name}['details']" : "");
            cases.Append($"{indent}      case {JsonSerializer.Serialize(error.Name)}: throw new {error.Name}({reason}.message, {reason}.code{details});\n");
        }
        return $$"""
            {{invoke}}.catch({{catchParameter}} => {
            {{indent}}  if (globalThis.__sharpite.isBindingError({{reason}})) {
            {{indent}}    switch ({{reason}}.name) {
            {{cases}}{{indent}}    }
            {{indent}}  }
            {{indent}}  throw {{reason}};
            {{indent}}})
            """;
    }

    private static string ResultType(ExportedMethod export) =>
        export.Result is { } type ? TypeScriptTypes.Format(type) : "void";

    private static string Signature(ExportedMethod export, string separator = ": ")
    {
        var parameters = JavaScriptNames.ParameterNames(export.Parameters)
            .Select((item, index) => item.Name + (index >= export.RequiredCount ? "?: " : ": ") +
                TypeScriptTypes.Format(item.Parameter.Type));
        var arguments = string.Join(", ", parameters);
        return $"({arguments}){separator}Promise<{ResultType(export)}>";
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
        WriteObject("events", eventTs, eventJs);
        WriteObject("requests", requestTs, requestJs);
    }
}
