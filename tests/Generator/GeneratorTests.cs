using System.Diagnostics;
using System.Security;
using Sharpite;
using Xunit;

namespace Sharpite.Generator.Tests;

/// <summary>Exercises generated contracts against the real framework and frontend tools.</summary>
public sealed partial class GeneratorTests
{
    private const string Contract = """
        #nullable enable
        using Sharpite;
        /// <summary>Theme contract.</summary>
        public interface IThemeSettings {
            /// <summary>Reads the current theme.</summary>
            /// <returns>The selected theme.</returns>
            [JsName("theme")] Theme GetTheme();
            /// <summary>Private method.</summary>
            [JsIgnore] void Secret();
        }
        /// <summary>Theme service implementation.</summary>
        public sealed class ThemeSettings : IThemeSettings {
            /// <summary>Reads the theme.</summary><returns>The theme.</returns>
            public Theme GetTheme() => new("dark", 1);
            /// <summary>Clears data.</summary>
            public void Secret() { }
            /// <summary>Implementation-only method.</summary>
            public string OnlyImplementation() => "private";
        }
        /// <summary>Theme value.</summary><param name="Name">Name.</param><param name="Size">Size.</param>
        public sealed record Theme(string Name, int Size);
        /// <summary>Progress event.</summary><param name="Percent">Percent.</param>
        public sealed record Progress(int Percent) : IEvent;
        /// <summary>Selection request.</summary>
        public sealed record GetText : IRequest<string>;
        /// <summary>Base data.</summary>
        public class BaseData {
            /// <summary>Identifier.</summary>
            public int Id { get; set; }
            /// <summary>Base property with a hidden getter.</summary>
            public int Visible { get; set; }
            /// <summary>Base property hidden by a public setter-only property.</summary>
            public int SetterOnly { get; set; }
        }
        /// <summary>Nullable data.</summary>
        public sealed class NullableData : BaseData {
            private new int Visible { get; set; }
            /// <summary>A public property whose getter is not public.</summary>
            public new int SetterOnly { private get; set; }
            /// <summary>Optional text.</summary>
            public string? Text { get; set; }
            /// <summary>Optional number.</summary>
            public int? Number { get; set; }
        }
        /// <summary>Theme tone.</summary>
        public enum Tone {
            /// <summary>Light.</summary>
            Light,
            /// <summary>Dark.</summary>
            [System.Text.Json.Serialization.JsonStringEnumMemberName("dark-mode")]
            Dark
        }
        /// <summary>Explicit exports.</summary>
        public static class Greetings {
            /// <summary>Returns the <see cref="System.String"/> name. Escape *&#47; and @internal.</summary><param name="name">The requested name.</param><returns>The greeting.</returns>
            [JsFunction] public static string Greet(string name) => name;
            /// <summary>Returns the value.</summary><param name="value">Value.</param><returns>Value.</returns>
            [JsFunction] public static long Echo(long value) => value;
            /// <summary>Returns the tone.</summary><param name="value">Tone.</param><returns>Tone.</returns>
            [JsFunction] public static Tone EchoTone(Tone value) => value;
            /// <summary>Returns the data.</summary><param name="data">Input.</param><returns>Data.</returns>
            [JsFunction] public static NullableData? EchoData(NullableData? data) => data;
            /// <summary>Maps a sequence to a dictionary of base64 values.</summary>
            /// <param name="class">Keys.</param>
            [JsFunction] public static System.Collections.Generic.IReadOnlyDictionary<string, byte[]> Files(
                System.Collections.Generic.IEnumerable<string> @class) =>
                new System.Collections.Generic.Dictionary<string, byte[]>();
        }
        /// <summary>Exposure setup.</summary>
        public static class Setup {
            /// <summary>Registers the service.</summary><param name="builder">Builder.</param>
            public static void Register(SharpiteBuilder builder) {
                builder.Expose<IThemeSettings, ThemeSettings>();
            }
        }
        """;

    /// <summary>Builds and loads generated C# against Sharpite's actual registration surface.</summary>
    [Fact]
    public async Task GeneratedCSharpCompilesAndRuns()
    {
        var fixture = await Generate(Contract + "\n" + TypedErrorContract + "\n" + """
            namespace Other {
                /// <summary>A result with the same simple name as error details in another namespace.</summary>
                /// <param name="Id">A project id.</param>
                public sealed record InspectFailure(int Id);
                /// <summary>Exports a result with an overlapping DTO name.</summary>
                public static class Results {
                    /// <summary>Reads the result.</summary>
                    [JsFunction] public static InspectFailure GetResult() => new(42);
                }
            }
            """);
        Assert.Equal(0, fixture.Result.ExitCode);
        var project = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><ProjectReference Include="{SecurityElement.Escape(Path.Combine(Root, "src", "Sharpite", "Sharpite.csproj"))}" /></ItemGroup>
            </Project>
            """;
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Fixture.csproj"), project, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Main.cs"), """
            using System;
            using System.Text.Json;
            internal static class Program {
                private static void Main() {
                    var value = new NullableData { Id = 42, Text = null, Number = null };
                    ((BaseData)value).Visible = 7;
                    var json = JsonSerializer.SerializeToElement(value, SharpiteJsonContext.Default.Options.GetTypeInfo<NullableData>());
                    if (json.GetProperty("id").GetInt32() != 42 || json.GetProperty("text").ValueKind != JsonValueKind.Null ||
                        json.GetProperty("number").ValueKind != JsonValueKind.Null || json.GetProperty("visible").GetInt32() != 7)
                        throw new Exception("Unexpected DTO JSON.");
                    if (json.TryGetProperty("setterOnly", out _)) throw new Exception("Unexpected hidden property.");
                    var tone = JsonSerializer.SerializeToElement(Tone.Dark, SharpiteJsonContext.Default.Options.GetTypeInfo<Tone>());
                    if (tone.GetString() != "dark-mode") throw new Exception("Unexpected enum JSON.");
                }
            }
            """, TestContext.Current.CancellationToken);
        var result = await Run("dotnet", fixture.Path, "build", "Fixture.csproj", "-m:1", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        Assert.True(result.ExitCode == 0, result.Output);
        result = await Run("dotnet", fixture.Path, Path.Combine(fixture.Path, "bin", "Debug", "net11.0", "Fixture.dll"));
        Assert.True(result.ExitCode == 0, result.Output);
    }

    /// <summary>Checks declarations and runs generated JavaScript with a fake bridge.</summary>
    [Fact]
    public async Task GeneratedFrontendUsesTypedPublicContract()
    {
        var fixture = await Generate(Contract);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), TestContext.Current.CancellationToken);
        Assert.Contains("theme(): Promise<{ \"name\": string; \"size\": number }>", declarations);
        Assert.Contains("echo(value: string): Promise<string>", declarations);
        Assert.Contains("echoTone(value: \"Light\" | \"dark-mode\"): Promise<\"Light\" | \"dark-mode\">", declarations);
        Assert.Contains("\"visible\": number", declarations);
        Assert.DoesNotContain("setterOnly", declarations);
        Assert.Contains("progress:", declarations);
        Assert.Contains("getText:", declarations);
        Assert.Contains(" * Returns the System.String name. Escape * / and &#64;internal.", declarations);
        Assert.Contains(" * @param name The requested name.", declarations);
        Assert.Contains(" * @param _class Keys.", declarations);
        Assert.Contains(" * @returns The greeting.", declarations);
        Assert.Contains("   * Reads the current theme.", declarations);
        Assert.Contains("   * @returns The selected theme.", declarations);
        Assert.DoesNotContain("onlyImplementation", declarations);
        Assert.DoesNotContain("secret", declarations, StringComparison.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"), """{"type":"module","imports":{"#bindings":"./bindings.js"}}""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mjs"), """
            import assert from 'node:assert/strict';
            globalThis.__sharpite = { invoke: (name, args) => [name, args], on: (name, callback) => [name, callback], handle: (name, callback) => [name, callback] };
            const client = await import(process.argv[2]);
            assert.deepEqual(client.desktop.window.setSize(800, 600), ['desktop:window.setSize', [800, 600]]);
            assert.deepEqual(client.desktop.window.getMacEffectiveTheme(), ['desktop:window.getMacEffectiveTheme', []]);
            assert.deepEqual(client.desktop.clipboard.readText(), ['desktop:clipboard.readText', []]);
            assert.equal(client.desktop.window.onChanged(() => {})[0], 'desktop:window.changed');
            assert.equal(client.desktop.files.onDropped(() => {})[0], 'desktop:files.dropped');
            assert.equal(client.desktop.files.onDragChanged(() => {})[0], 'desktop:files.dragChanged');
            assert.equal(typeof client.desktop.files.onDropTarget(() => {}), 'function');
            assert.equal(client.desktop.activation.onDeepLink(() => {})[0], 'desktop:activation.deepLink');
            assert.deepEqual(client.desktop.storage.clear('cookies'), ['desktop:storage.clear', ['cookies']]);
            assert.deepEqual(client.desktop.storage.clearAll(), ['desktop:storage.clearAll', []]);
            assert.deepEqual(client.desktop.taskbar.setBadge('3'), ['desktop:taskbar.setBadge', ['3']]);
            assert.deepEqual(client.greet('Alex'), ['greet', ['Alex']]);
            assert.deepEqual(client.themeSettings.theme(), ['themeSettings.theme', []]);
            assert.equal(client.events.progress.on(() => {})[0], 'progress');
            const progress = () => {};
            const unsubscribe = () => {};
            globalThis.__sharpite.once = (name, callback) => {
              assert.equal(name, 'progress');
              assert.equal(callback, progress);
              return unsubscribe;
            };
            assert.equal(client.events.progress.once(progress), unsubscribe);
            assert.equal(client.requests.getText.handle(() => {})[0], 'getText');
            """, TestContext.Current.CancellationToken);
        foreach (var client in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            var js = await Run("node", fixture.Path, "check.mjs", client);
            Assert.True(js.ExitCode == 0, js.Output);
        }
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mts"), """
            import { desktop, greet, files, themeSettings, events, requests, type SystemTheme, type WindowState } from '#bindings';
            const state: Promise<WindowState> = desktop.window.getState();
            const effectiveTheme: Promise<SystemTheme | null> = desktop.window.getMacEffectiveTheme();
            await desktop.window.setIgnoreCursorEvents(false);
            await desktop.window.setFocusable(true);
            await desktop.window.setVisibleOnAllWorkspaces(true);
            await desktop.window.setTaskbarVisible(false);
            await desktop.window.setInputEnabled(false);
            const inputEnabled: boolean | null = await desktop.window.getInputEnabled();
            await desktop.window.setContentProtected(true);
            const contentProtected: boolean | null = await desktop.window.getContentProtected();
            await desktop.window.setMinimizable(false);
            await desktop.window.setMaximizable(false);
            await desktop.window.setClosable(true);
            const closable: boolean | null = await desktop.window.getClosable();
            await desktop.window.setAlwaysOnBottom(true);
            const alwaysOnBottom: boolean | null = await desktop.window.getAlwaysOnBottom();
            const simpleFullscreen: boolean = await desktop.window.setSimpleFullscreen(true);
            await desktop.window.setFullscreenOnMonitor(-1920, 0);
            const remove: () => void = desktop.window.onChanged(s => s.width.toFixed());
            desktop.theme.onChanged(theme => theme.toUpperCase());
            const args: string[] = await desktop.activation.getInitialArguments();
            desktop.activation.onActivated(values => values.forEach(s => s.toLowerCase()));
            desktop.shortcuts.onPressed(combo => combo.split('+'));
            desktop.menus.popup([{label: 'Tools', children: [{label: 'Inspect', id: 'dev', checked: true}]}]);
            desktop.window.setBackdrop('mica');
            await desktop.window.setTitleBarTheme('system');
            await desktop.window.setTitleBarTheme('dark');
            await desktop.window.setTitleBarTheme('light');
            // @ts-expect-error unknown is a system query result, not a title bar preference
            desktop.window.setTitleBarTheme('unknown');
            const started: boolean = await desktop.startup.isEnabled();
            const result: 'submitted' | 'unavailable' | 'bannerMayBeHidden' = await desktop.notifications.send('Test', 'Sent');
            await desktop.notifications.getPermission();
            await desktop.notifications.requestPermission();
            const clearedOverlay: boolean = await desktop.taskbar.setOverlayIcon(null);
            const requested: boolean = await desktop.taskbar.requestUserAttention('critical');
            await desktop.taskbar.requestUserAttention('informational');
            await desktop.taskbar.requestUserAttention(null);
            await desktop.storage.clearAll();
            // @ts-expect-error unknown attention level
            desktop.taskbar.requestUserAttention('urgent');
            // @ts-expect-error invalid removal category
            desktop.storage.clear('history');
            // @ts-expect-error missing menu command id
            desktop.menus.popup([{label: 'Broken'}]);
            const confirm: Promise<boolean> = desktop.dialogs.confirm('Editor', 'Close?');
            const confirmWarning: Promise<boolean> = desktop.dialogs.confirm('Editor', 'Close?', 'warning');
            const alertError: Promise<void> = desktop.dialogs.alert('Editor', 'Save failed', 'error');
            const selected: Promise<string | null> = desktop.dialogs.pickFolder();
            const scale: number = (await desktop.screen.getDisplays())[0].scalePercent;
            const path: string | null = (await desktop.paths.get()).desktop;
            const resourcePath: string = await desktop.paths.resolveResource('assets/icon.png');
            // @ts-expect-error Dimensions are numbers.
            desktop.window.setSize('wide', 500);
            // @ts-expect-error Reading requires a separate capability, and takes no new text.
            desktop.clipboard.readText('text');
            const blobs: Promise<Record<string, string>> = files(['logo']);
            // @ts-expect-error File keys must be strings.
            files([123]);
            const name: Promise<string> = greet('Alex');
            const theme: Promise<{name: string; size: number}> = themeSettings.theme();
            events.progress.on(p => p.percent.toFixed());
            const cancel: () => void = events.progress.once(p => p.percent.toFixed());
            cancel();
            // @ts-expect-error The same numeric payload applies to one-time subscriptions.
            events.progress.once(p => p.percent.toUpperCase());
            requests.getText.handle(() => 'hello');
            // @ts-expect-error Arguments must match the generated declaration.
            greet(123);
            """, TestContext.Current.CancellationToken);
        var compiler = Path.Combine(Root, "web", "node_modules", "typescript", "bin", "tsc");
        var ts = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022", "--module", "nodenext", "--moduleResolution", "nodenext", "check.mts");
        Assert.True(ts.ExitCode == 0, ts.Output);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"),
            """{"type":"module","imports":{"#bindings":"./typed client/bindings.ts"}}""", TestContext.Current.CancellationToken);
        var source = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022",
            "--module", "nodenext", "--moduleResolution", "nodenext", "--verbatimModuleSyntax", "check.mts");
        Assert.True(source.ExitCode == 0, source.Output);
    }

    /// <summary>An existing application named desktop keeps its original export.</summary>
    [Fact]
    public async Task DesktopBindingsRespectExistingExports()
    {
        var fixture = await Generate("""
            using Sharpite;
            public static class Api { [JsFunction] public static string Desktop() => "app"; }
            """);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), TestContext.Current.CancellationToken);
        Assert.Contains("export function desktop()", declarations);
        Assert.Contains("export const sharpiteDesktop:", declarations);
    }

    /// <summary>Reports both declarations for conflicting generated export names.</summary>
    [Fact]
    public async Task DuplicateExportsFailWithDiagnostic()
    {
        var fixture = await Generate("""
            using Sharpite;
            public static class Duplicates {
                [JsFunction("same")] public static int First() => 1;
                [JsFunction("same")] public static int Second() => 2;
            }
            """);
        Assert.NotEqual(0, fixture.Result.ExitCode);
        Assert.Contains("Duplicate export 'same'", fixture.Result.Output);
        Assert.Contains("Contract.cs:3:", fixture.Result.Output);
        Assert.Contains("Contract.cs:4:", fixture.Result.Output);
    }

    /// <summary>Rejects permission names shared by a function and an event or request.</summary>
    /// <param name="marker">The framework message interface.</param>
    [Theory]
    [InlineData("IEvent")]
    [InlineData("IRequest<string>")]
    public async Task MessageAndMethodWireNamesMustBeDistinct(string marker)
    {
        var fixture = await Generate($$"""
            using Sharpite;
            public sealed record Refresh : {{marker}};
            public static class Api { [JsFunction] public static void Refresh() { } }
            """);
        Assert.NotEqual(0, fixture.Result.ExitCode);
        Assert.Contains("Duplicate wire name 'refresh'", fixture.Result.Output);
        Assert.Equal(2, fixture.Result.Output.Split("Contract.cs", StringSplitOptions.None).Length - 1);
    }

    /// <summary>Exposes concrete methods once and ignores unrelated APIs with similar names.</summary>
    [Fact]
    public async Task ConcreteExposureUsesOnlySharpiteSymbols()
    {
        var fixture = await Generate("""
            using Sharpite;
            namespace Other {
                public sealed class JsFunctionAttribute : System.Attribute { }
                public sealed class JsIgnoreAttribute : System.Attribute { }
                public sealed class JsNameAttribute(string value) : System.Attribute { }
                public interface IEvent { }
                public interface IRequest<T> { }
                public sealed class Builder { public void Expose<T>() { } }
            }
            public interface IThing { string Read(); }
            public class BaseThing { public string Inherited() => "base"; }
            public sealed class Thing : BaseThing, IThing {
                [JsFunction, Other.JsName("wrong"), Other.JsIgnore] public string Read() => "ok";
            }
            public sealed class UnrelatedEvent : Other.IEvent { }
            public sealed class UnrelatedRequest : Other.IRequest<string> { }
            public sealed class NotExposed { public void Secret() { } }
            public static class Setup {
                public static void Register(SharpiteBuilder builder, Other.Builder other) {
                    builder.Expose<Thing>();
                    other.Expose<NotExposed>();
                }
                [Other.JsFunction] public static string Hidden() => "hidden";
            }
            """);

        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), TestContext.Current.CancellationToken);
        Assert.Contains("read(): Promise<string>", declarations);
        Assert.Contains("inherited(): Promise<string>", declarations);
        Assert.DoesNotContain("wrong", declarations);
        Assert.DoesNotContain("secret", declarations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hidden(", declarations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unrelated", declarations, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, declarations.Split("  read():", StringSplitOptions.None).Length - 1);
        var dispatcher = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "Bindings.g.cs"), TestContext.Current.CancellationToken);
        Assert.Contains("Method(\"thing.read\", typeof(global::Thing), false,", dispatcher);
        Assert.Contains("Method(\"read\", typeof(global::Thing), true,", dispatcher);
    }

    /// <summary>Models inherited, nullable, and conditionally serialized properties accurately.</summary>
    [Fact]
    public async Task NullableAndInheritedDtoPropertiesMatchJson()
    {
        var fixture = await Generate("""
            #nullable enable
            using Sharpite;
            using System.Text.Json.Serialization;
            public class BaseDto { public int Id { get; set; } }
            public sealed class ChildDto : BaseDto {
                public string? Name { get; set; }
                public int? Count { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string Kept { get; set; } = "";
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Optional { get; set; }
            }
            public static class Api {
                [JsFunction] public static ChildDto Echo(ChildDto value, string @class, string _class) => value;
            }
            """);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), TestContext.Current.CancellationToken);
        Assert.Contains("\"id\": number", declarations);
        Assert.Contains("\"name\": string | null", declarations);
        Assert.Contains("\"count\": number | null", declarations);
        Assert.Contains("\"kept\": string", declarations);
        Assert.Contains("\"optional\"?: string | null", declarations);
        Assert.Contains("_class: string, __class: string", declarations);
    }

    /// <summary>Rejects shapes whose JSON representation cannot be described faithfully.</summary>
    /// <param name="declaration">The unsupported contract declaration.</param>
    /// <param name="diagnostic">Text identifying the rejected shape.</param>
    [Theory]
    [InlineData("[System.Flags] public enum Bad { A = 1, B = 2 }", "Flags enum")]
    [InlineData("public class Bad { [System.Text.Json.Serialization.JsonPropertyName(\"x\")] public int A { get; set; } [System.Text.Json.Serialization.JsonPropertyName(\"x\")] public int B { get; set; } }", "Conflicting JSON property")]
    [InlineData("public class Bad { [System.Text.Json.Serialization.JsonExtensionData] public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement> Extra { get; set; } = new(); }", "Custom JSON handling")]
    [InlineData("[System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] public class Bad { public int Value { get; set; } }", "Unsupported JsonNumberHandling")]
    [InlineData("public class Bad { [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] public int Value { get; set; } }", "Unsupported JsonNumberHandling")]
    [InlineData("[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Bad>))] public enum Bad { A, B }", "Custom JSON converter on enum")]
    public async Task UnsupportedJsonShapesProduceDiagnostics(string declaration, string diagnostic)
    {
        var fixture = await Generate($"using Sharpite; {declaration} public static class Api {{ [JsFunction] public static Bad Echo(Bad value) => value; }}");
        Assert.NotEqual(0, fixture.Result.ExitCode);
        Assert.Contains(diagnostic, fixture.Result.Output);
    }

    /// <summary>Proves the repository build rejects undocumented public API and accepts a documented type.</summary>
    [Fact]
    public async Task MissingXmlDocumentationIsAnError()
    {
        var path = Path.Combine(Root, "tests", "Generator", "obj", "docs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var token = TestContext.Current.CancellationToken;
        var source = Path.Combine(path, "Api.cs");
        await File.WriteAllTextAsync(Path.Combine(path, "Docs.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""", token);
        await File.WriteAllTextAsync(Path.Combine(path, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>", token);
        await File.WriteAllTextAsync(source, "public sealed class Undocumented { }", token);
        var invalid = await Run("dotnet", path, "build", "Docs.csproj", "-p:UseSharedCompilation=false");
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.Contains("error CS1591", invalid.Output);

        await File.WriteAllTextAsync(source, """
            /// <summary>A public API.</summary>
            public sealed class Documented { }
            """, token);
        var valid = await Run("dotnet", path, "build", "Docs.csproj", "--no-restore", "-p:UseSharedCompilation=false");
        Assert.True(valid.ExitCode == 0, valid.Output);
        Assert.True(File.Exists(Path.Combine(path, "bin", "Debug", "net11.0", "Docs.xml")));
    }

    private static string Root => FindRoot();

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    private static async Task<(string Path, (int ExitCode, string Output) Result)> Generate(string source, params string[] additionalReferences)
    {
        var path = Path.Combine(Root, "tests", "Generator", "obj", "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        var sourcePath = Path.Combine(path, "Contract.cs");
        await File.WriteAllTextAsync(sourcePath, source);
        await File.WriteAllLinesAsync(Path.Combine(path, "sources.txt"), [sourcePath]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Microsoft.Extensions.DependencyInjection.ServiceCollection).Assembly.Location)
            .Append(typeof(JsFunctionAttribute).Assembly.Location).Concat(additionalReferences).Distinct(StringComparer.OrdinalIgnoreCase);
        await File.WriteAllLinesAsync(Path.Combine(path, "references.txt"), references);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        var generator = Path.Combine(Root, "src", "Sharpite.Generator", "bin", configuration, "net11.0", "Sharpite.Generator.dll");
        var result = await Run("dotnet", path, generator, Path.Combine(path, "sources.txt"), Path.Combine(path, "references.txt"), path);
        return (path, result);
    }

    private static async Task<(int ExitCode, string Output)> Run(string executable, string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (arguments.FirstOrDefault()?.EndsWith("Sharpite.Generator.dll", StringComparison.Ordinal) == true)
        {
            start.Environment["SHARPITE_BINDINGS_DIRECTORY"] = "typed client";
            start.Environment["SHARPITE_BINDINGS_FORMAT"] = "ts";
        }
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }
}
