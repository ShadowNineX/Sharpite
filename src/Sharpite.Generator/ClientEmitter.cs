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
            invoke<T>(name: string, args: readonly unknown[], binaryIndex?: number, signal?: globalThis.AbortSignal): Promise<T>;
            stream<T>(name: string, args: readonly unknown[], rethrow?: (error: unknown) => never, binaryIndex?: number): globalThis.AsyncIterableIterator<T, void>;
            httpFetch(input: string | URL | Request, init?: HttpRequestOptions): Promise<Response>;
            httpUploadFile(root: string, path: string, url: string | URL, options?: FileUploadOptions): Promise<FileUploadResult>;
            httpDownloadFile(root: string, path: string, url: string | URL, options?: FileDownloadOptions): Promise<FileTransferResult>;
            webSocketConnect(url: string | URL, options?: WebSocketOptions): Promise<HostWebSocket>;
            fileOpen(root: string, path: string, options?: FileOpenOptions): Promise<HostFileHandle>;
            shellExecute(name: string, options?: ShellOptions): Promise<ShellOutput>;
            shellSpawn(name: string, options?: ShellOptions): Promise<HostProcess>;
            clipboardReadImage(): Promise<{ readonly width: number; readonly height: number; readonly rgba: ArrayBuffer } | null>;
            clipboardWriteImage(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView): Promise<void>;
            imageFromBytes(data: ArrayBuffer | ArrayBufferView): Promise<DesktopImage>;
            imageFromFile(root: string, path: string): Promise<DesktopImage>;
            imageFromRgba(width: number, height: number, rgba: ArrayBuffer | ArrayBufferView): DesktopImage;
            fileDropTarget?(callback: (event: FileDropTargetEvent) => void): () => void;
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
            ts.Append($"export type {model} = {FormatModel(model)};\n");
        ts.Append($"export type WindowCursorIcon = {string.Join(" | ", DesktopMethod.CursorIconNames.Select(name => $"'{name}'"))};\n");
        ts.Append("""
            export type SystemTheme = 'light' | 'dark' | 'unknown';
            export type TitleBarTheme = 'system' | 'light' | 'dark';
            export type TaskbarProgressState = 'normal' | 'paused' | 'error';
            export type SettingValue = null | boolean | number | string | readonly SettingValue[] | { readonly [key: string]: SettingValue };
            export type WindowBackdrop = 'none' | 'blur' | 'mica' | 'acrylic';
            export type NotificationResult = 'submitted' | 'bannerMayBeHidden' | 'unavailable';
            export type FolderDialogOptions = { title?: string; initialDirectory?: string | null };
            export type DialogMessageKind = 'info' | 'warning' | 'error';
            export type FileDialogFilter = { name: string; extensions: readonly string[] };
            export type FileDialogOptions = FolderDialogOptions & { extensions?: readonly string[]; suggestedName?: string | null; filters?: readonly FileDialogFilter[] | null };
            export type ScopedFolderDialogOptions = FolderDialogOptions & { recursive?: boolean };
            export type PickedFile = {
              readonly root: string;
              readonly path: string;
              readonly name: string;
              readonly kind: 'file' | 'directory';
              readonly persistentId?: string;
            };
            export type RememberedSelection = {
              readonly id: string;
              readonly name: string;
              readonly kind: 'file' | 'directory';
              readonly selection: PickedFile | null;
            };
            export type FrontendLogOptions = { file?: string; line?: number; keyValues?: Readonly<Record<string, string>> };
            export type DesktopLogLevel = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'critical';
            export type DesktopUpdateRelease = { readonly id: string; readonly version: string; readonly notes: string | null; readonly size: number };
            export type DesktopUpdateProgress = { readonly id: string; readonly received: number; readonly total: number };
            export type DesktopImage = { readonly width: number; readonly height: number; readonly rgba: ArrayBuffer };
            export type FileTransferProgress = {
              readonly transferred: number;
              readonly total: number | null;
              readonly delta: number;
              readonly bytesPerSecond: number;
              readonly attempt: number;
            };
            /** Fetch options are constrained by the window's HTTP and named proxy grants. Timeouts are milliseconds. */
            export type HttpRequestOptions = RequestInit & { proxy?: string; timeoutMs?: number; connectTimeoutMs?: number; maxRedirections?: number };
            export type FileTransferOptions = {
              headers?: HeadersInit;
              redirect?: RequestRedirect;
              signal?: AbortSignal;
              onProgress?: (progress: FileTransferProgress) => void;
            };
            export type FileUploadOptions = FileTransferOptions & { method?: 'POST' | 'PUT' | 'PATCH' };
            export type FileDownloadOptions = FileTransferOptions & { body?: string; replace?: boolean };
            export type FileTransferResult = { readonly status: number; readonly url: string; readonly bytes: number };
            export type FileUploadResult = FileTransferResult & { readonly responseText: string };
            export type FileWriteMode = 'replace' | 'create' | 'append';
            export type FileOpenOptions = {
              access?: 'read' | 'write' | 'readWrite';
              create?: 'ifMissing' | 'exclusive';
              truncate?: boolean;
              append?: boolean;
            };
            export type HostFileHandle = {
              read(length: number): Promise<ArrayBuffer>;
              write(data: ArrayBuffer | ArrayBufferView): Promise<void>;
              seek(offset: number, origin?: 'start' | 'current' | 'end'): Promise<number>;
              stat(): Promise<FileRootEntry>;
              truncate(length?: number): Promise<void>;
              close(): Promise<void>;
            };
            export type FileRootEntry = {
              readonly name: string;
              readonly kind: 'file' | 'directory';
              readonly size: number;
              readonly modified: string;
              readonly accessed?: string | null;
              readonly created?: string | null;
              readonly readOnly?: boolean | null;
              readonly unixMode?: number | null;
            };
            export type FileRootChange = {
              readonly kind: 'ready' | 'created' | 'changed' | 'deleted' | 'renamed' | 'overflow';
              readonly path: string;
              readonly oldPath: string | null;
            };
            export type FileWatchOptions = { recursive?: boolean; debounceMs?: number };
            export type DesktopLogEntry = {
              readonly timestamp: string;
              readonly level: DesktopLogLevel;
              readonly category: string;
              readonly eventId: number;
              readonly eventName: string | null;
              readonly message: string;
              readonly fields: Readonly<Record<string, string | null>>;
            };
            export type WebSocketOptions = {
              headers?: HeadersInit; protocols?: readonly string[]; signal?: AbortSignal;
              maxMessageSize?: number; readBufferSize?: number; sendFragmentSize?: number; maxWriteBufferSize?: number;
              keepAliveIntervalMs?: number; keepAliveTimeoutMs?: number;
            };
            export type HostWebSocketMessage = { type: 'text'; data: string } | { type: 'binary'; data: ArrayBuffer }
              | { type: 'close'; code: number | null; reason: string };
            export type HostWebSocket = {
              readonly protocol: string;
              readonly messages: globalThis.AsyncIterableIterator<HostWebSocketMessage, void>;
              send(data: string | ArrayBuffer | ArrayBufferView): Promise<void>;
              close(code?: number, reason?: string): Promise<void>;
              abort(): void;
            };
            export type ShellOptions = { args?: readonly string[]; signal?: AbortSignal; profile?: string };
            export type DatabaseValue = boolean | number | string | null;
            export type DatabaseRow = Readonly<Record<string, DatabaseValue>>;
            export type DatabaseExecuteResult = { readonly rowsAffected: number; readonly lastInsertId: string | null };
            export type ShellEvent = { type: 'stdout' | 'stderr'; data: Uint8Array<ArrayBuffer> }
              | { type: 'exit'; code: number };
            export type ShellOutput = { code: number; stdout: Uint8Array<ArrayBuffer>; stderr: Uint8Array<ArrayBuffer> };
            export type HostProcess = {
              readonly pid: number;
              readonly events: globalThis.AsyncIterableIterator<ShellEvent, void>;
              write(data: string | ArrayBuffer | ArrayBufferView): Promise<void>;
              closeInput(): Promise<void>;
              kill(): Promise<void>;
              abort(): void;
            };
            export type WindowSizeConstraints = { minWidth?: number; minHeight?: number; maxWidth?: number; maxHeight?: number };
            export type MenuItem = { separator: true } | { label: string; children: readonly MenuItem[] }
              | { label: string; sectionHeader: true } | { label: string; disabled: true }
              | { label: string; id: string; checked?: boolean };
            export type FileDragEvent =
              | { readonly phase: 'enter' | 'drop'; readonly x: number; readonly y: number; readonly paths: readonly string[] }
              | { readonly phase: 'over'; readonly x: number; readonly y: number }
              | { readonly phase: 'leave' };
            export type FileDropTargetEvent = { readonly x: number; readonly y: number; readonly paths: readonly string[];
              readonly target: { readonly id: string; readonly classes: readonly string[] } };

            """);
        // Keep an app's existing export named desktop intact.
        var desktopName = "desktop";
        var appExports = methods.Select(method => method.Name.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        if (appExports.Contains(desktopName)) desktopName = "sharpiteDesktop";
        while (appExports.Contains(desktopName)) desktopName += "_";
        declarations.Append(ts);
        module.Append(ts);
        ts.Clear();
        foreach (var group in DesktopMethod.All.Where(method => method.ClientVisible).GroupBy(method => method.Group))
        {
            ts.Append($"  readonly {group.Key}: {{\n");
            js.Append($"  {group.Key}: {{\n");
            foreach (var method in group)
            {
                var member = method.Name[(group.Key.Length + 1)..];
                var result = method.Result == "OsInfo" ? FormatModel(method.Result) : method.Result;
                var returnType = method.Name switch
                {
                    DesktopMethod.ImageFromRgba => result,
                    DesktopMethod.ClipboardImageRead or DesktopMethod.ImageFromBytes or DesktopMethod.ImageFromFile => $"Promise<{result}>",
                    _ when method.Stream => $"globalThis.AsyncIterableIterator<{result}, void>",
                    _ => $"Promise<{result}>"
                };
                ts.Append($"    {member}({method.Parameters}): {returnType};\n");
                if (method.Name == DesktopMethod.HttpFetch)
                    js.Append($"    {member}: (input, init) => globalThis.__sharpite.httpFetch(input, init),\n");
                else if (method.Name is DesktopMethod.FileUpload or DesktopMethod.FileDownload)
                    js.Append($"    {member}: (root, path, url, options) => globalThis.__sharpite.{(method.Name == DesktopMethod.FileUpload ? "httpUploadFile" : "httpDownloadFile")}(root, path, url, options),\n");
                else if (method.Name == DesktopMethod.WebSocketConnect)
                    js.Append($"    {member}: (url, options) => globalThis.__sharpite.webSocketConnect(url, options),\n");
                else if (method.Name == DesktopMethod.FileOpen)
                    js.Append($"    {member}: (root, path, options) => globalThis.__sharpite.fileOpen(root, path, options),\n");
                else if (method.Name is DesktopMethod.ShellExecute or DesktopMethod.ShellSpawn)
                    js.Append($"    {member}: (name, options) => globalThis.__sharpite.{(method.Name == DesktopMethod.ShellExecute ? "shellExecute" : "shellSpawn")}(name, options),\n");
                else if (method.Name is DesktopMethod.SqlSelect or DesktopMethod.SqlExecute or DesktopMethod.SqlExecuteWithResult)
                    js.Append($"    {member}: (database, statement, parameters = {{}}, signal) => globalThis.__sharpite.invoke('{method.WireName}', [database, statement, parameters], undefined, signal),\n");
                else if (method.Name is DesktopMethod.UpdateDownload or DesktopMethod.ShortcutRegister or DesktopMethod.ShortcutRegisterMany)
                    js.Append($"    {member}: (value, signal) => globalThis.__sharpite.invoke('{method.WireName}', [value], undefined, signal),\n");
                else if (method.Name == DesktopMethod.ClipboardImageRead)
                    js.Append($"    {member}: () => globalThis.__sharpite.clipboardReadImage(),\n");
                else if (method.Name == DesktopMethod.ClipboardImageWrite)
                    js.Append($"    {member}: (width, height, rgba) => globalThis.__sharpite.clipboardWriteImage(width, height, rgba),\n");
                else if (method.Name == DesktopMethod.ImageFromBytes)
                    js.Append($"    {member}: data => globalThis.__sharpite.imageFromBytes(data),\n");
                else if (method.Name == DesktopMethod.ImageFromFile)
                    js.Append($"    {member}: (root, path) => globalThis.__sharpite.imageFromFile(root, path),\n");
                else if (method.Name == DesktopMethod.ImageFromRgba)
                    js.Append($"    {member}: (width, height, rgba) => globalThis.__sharpite.imageFromRgba(width, height, rgba),\n");
                else if (method.Stream)
                    js.Append($"    {member}: (...args) => globalThis.__sharpite.stream('{method.WireName}', args),\n");
                else if (method.BinaryIndex >= 0)
                    js.Append($"    {member}: (...args) => globalThis.__sharpite.invoke('{method.WireName}', args, {method.BinaryIndex}),\n");
                else js.Append($"    {member}: (...args) => globalThis.__sharpite.invoke('{method.WireName}', args),\n");
            }
            foreach (var (eventName, callback, type) in DesktopMethod.Events)
            {
                if (!eventName.StartsWith(group.Key + ".", StringComparison.Ordinal)) continue;
                ts.Append($"    {callback}(callback: (state: {type}) => void): () => void;\n");
                js.Append($"    {callback}: callback => globalThis.__sharpite.on('{DesktopMethod.Prefix}{eventName}', callback),\n");
            }
            if (group.Key == "files")
            {
                ts.Append("    onDropTarget(callback: (event: FileDropTargetEvent) => void): () => void;\n");
                js.Append("    onDropTarget: callback => globalThis.__sharpite.fileDropTarget?.(callback) ?? (() => {}),\n");
            }
            ts.Append("  };\n");
            js.Append("  },\n");
        }
        WriteObject(desktopName, ts, js, "/** Desktop capabilities granted to this local window. */\n");

        string FormatModel(string model)
        {
            var type = framework.GetTypeByMetadataName($"Sharpite.{model}")
                ?? throw new InvalidOperationException($"Missing Sharpite.{model}. Rebuild the desktop host and generator together.");
            if (model == "DesktopPaths")
                return TypeScriptTypes.FormatExtensibleModel(type, "home", "desktop", "documents", "pictures",
                    "appData", "localAppData", "temp", "downloads", "music", "videos");
            return TypeScriptTypes.Format(type);
        }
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
        var streaming = export.StreamItem is not null;
        var operation = streaming ? "stream" : "invoke";
        var binaryIndex = export.BinaryIndex;
        var input = binaryIndex >= 0 ? $", {binaryIndex}" : "";
        if (export.Errors.Count == 0)
        {
            var argumentsSuffix = streaming && binaryIndex >= 0 ? ", undefined" + input : input;
            return $"(...args) => globalThis.__sharpite.{operation}({wireName}, args{argumentsSuffix})";
        }

        var resultType = typed ? $"<{ResultType(export)}>" : "";
        var reason = "error";
        while (export.Errors.Any(error => error.Name == reason)) reason = "_" + reason;
        var catchParameter = typed ? $"({reason}: unknown)" : reason;
        var arguments = "args";
        while (export.Errors.Any(error => error.Name == arguments)) arguments = "_" + arguments;
        var invoke = $"(...{arguments}) => globalThis.__sharpite.{operation}{resultType}({wireName}, {arguments}";
        var handler = streaming ? ", " : $"{input}).catch(";
        var handlerSuffix = streaming ? input : "";
        var cases = new StringBuilder();
        foreach (var error in export.Errors)
        {
            var details = error.Details is null ? "" :
                $", {reason}.details" + (typed ? $" as {error.Name}['details']" : "");
            cases.Append($"{indent}      case {JsonSerializer.Serialize(error.Name)}: throw new {error.Name}({reason}.message, {reason}.code{details});\n");
        }
        return $$"""
            {{invoke}}{{handler}}{{catchParameter}} => {
            {{indent}}  if (globalThis.__sharpite?.isBindingError({{reason}})) {
            {{indent}}    switch ({{reason}}.name) {
            {{cases}}{{indent}}    }
            {{indent}}  }
            {{indent}}  throw {{reason}};
            {{indent}}}{{handlerSuffix}})
            """;
    }

    private static string ResultType(ExportedMethod export) =>
        export.IsBinary ? "globalThis.ArrayBuffer" : (export.StreamItem ?? export.Result) is { } type ? TypeScriptTypes.Format(type) : "void";

    private static string Signature(ExportedMethod export, string separator = ": ")
    {
        var parameters = JavaScriptNames.ParameterNames(export.Parameters)
            .Select((item, index) => item.Name + (index >= export.RequiredCount ? "?: " : ": ") +
                (ExportedMethod.IsBinaryInput(item.Parameter) ? "globalThis.ArrayBuffer | globalThis.Uint8Array" : TypeScriptTypes.Format(item.Parameter.Type)));
        var arguments = string.Join(", ", parameters);
        var result = export.StreamItem is null ? $"Promise<{ResultType(export)}>"
            : $"globalThis.AsyncIterableIterator<{ResultType(export)}, void>";
        return $"({arguments}){separator}{result}";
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
