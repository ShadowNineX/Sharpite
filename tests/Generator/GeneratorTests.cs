using System.Diagnostics;
using System.Security;
using Sharpite;
using Xunit;

namespace Sharpite.Generator.Tests;

/// <summary>Exercises generated contracts against the real framework and frontend tools.</summary>
public sealed class GeneratorTests
{
    private const string Contract = """
        using Sharpite;
        /// <summary>Theme contract.</summary>
        public interface IThemeSettings {
            /// <summary>Reads the theme.</summary>
            [JsName("theme")] Theme GetTheme();
            /// <summary>Private method.</summary>
            [JsIgnore] void Secret();
        }
        /// <summary>Theme value.</summary><param name="Name">Name.</param><param name="Size">Size.</param>
        public sealed record Theme(string Name, int Size);
        /// <summary>Progress event.</summary><param name="Percent">Percent.</param>
        public sealed record Progress(int Percent) : IEvent;
        /// <summary>Selection request.</summary>
        public sealed record GetText : IRequest<string>;
        /// <summary>Theme tone.</summary>
        public enum Tone {
            /// <summary>Light.</summary>
            Light,
            /// <summary>Dark.</summary>
            Dark
        }
        /// <summary>Explicit exports.</summary>
        public static class Greetings {
            /// <summary>Returns the name.</summary><param name="name">Name.</param><returns>Name.</returns>
            [JsFunction] public static string Greet(string name) => name;
            /// <summary>Returns the value.</summary><param name="value">Value.</param><returns>Value.</returns>
            [JsFunction] public static long Echo(long value) => value;
            /// <summary>Returns the tone.</summary><param name="value">Tone.</param><returns>Tone.</returns>
            [JsFunction] public static Tone EchoTone(Tone value) => value;
            /// <summary>Maps a sequence to a dictionary of base64 values.</summary>
            /// <param name="class">Keys.</param>
            [JsFunction] public static System.Collections.Generic.IReadOnlyDictionary<string, byte[]> Files(
                System.Collections.Generic.IEnumerable<string> @class) =>
                new System.Collections.Generic.Dictionary<string, byte[]>();
        }
        /// <summary>Exposure setup.</summary>
        public static class Setup {
            /// <summary>Registers the service.</summary><param name="builder">Builder.</param>
            public static void Register(SharpiteBuilder builder) => builder.Expose<IThemeSettings>();
        }
        """;

    /// <summary>Builds and loads generated C# against Sharpite's actual registration surface.</summary>
    [Fact]
    public async Task GeneratedCSharpCompilesAndRuns()
    {
        var fixture = await Generate(Contract);
        Assert.Equal(0, fixture.Result.ExitCode);
        var project = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><ProjectReference Include="{SecurityElement.Escape(Path.Combine(Root, "src", "Sharpite", "Sharpite.csproj"))}" /></ItemGroup>
            </Project>
            """;
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Fixture.csproj"), project, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Main.cs"), "internal static class Program { private static void Main() {} }", TestContext.Current.CancellationToken);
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
        Assert.Equal(0, fixture.Result.ExitCode);
        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), TestContext.Current.CancellationToken);
        Assert.Contains("theme(): Promise<{ \"name\": string; \"size\": number }>", declarations);
        Assert.Contains("echo(value: string): Promise<string>", declarations);
        Assert.Contains("echoTone(value: \"Light\" | \"Dark\"): Promise<\"Light\" | \"Dark\">", declarations);
        Assert.Contains("progress:", declarations);
        Assert.Contains("getText:", declarations);
        Assert.DoesNotContain("secret", declarations, StringComparison.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"), "{\"type\":\"module\"}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mjs"), """
            import assert from 'node:assert/strict';
            globalThis.__sharpite = { invoke: (name, args) => [name, args], on: (name, callback) => [name, callback], handle: (name, callback) => [name, callback] };
            const client = await import('./bindings.js');
            assert.deepEqual(client.greet('Alex'), ['greet', ['Alex']]);
            assert.deepEqual(client.themeSettings.theme(), ['themeSettings.theme', []]);
            assert.equal(client.events.progress.on(() => {})[0], 'progress');
            assert.equal(client.requests.getText.handle(() => {})[0], 'getText');
            """, TestContext.Current.CancellationToken);
        var js = await Run("node", fixture.Path, "check.mjs");
        Assert.True(js.ExitCode == 0, js.Output);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mts"), """
            import { greet, files, themeSettings, events, requests } from './bindings.js';
            const blobs: Promise<Record<string, string>> = files(['logo']);
            // @ts-expect-error File keys must be strings.
            files([123]);
            const name: Promise<string> = greet('Alex');
            const theme: Promise<{name: string; size: number}> = themeSettings.theme();
            events.progress.on(p => p.percent.toFixed());
            requests.getText.handle(() => 'hello');
            // @ts-expect-error Arguments must match the generated declaration.
            greet(123);
            """, TestContext.Current.CancellationToken);
        var compiler = Path.Combine(Root, "web", "node_modules", "typescript", "bin", "tsc");
        var ts = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022", "--module", "nodenext", "--moduleResolution", "nodenext", "check.mts");
        Assert.True(ts.ExitCode == 0, ts.Output);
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
        Assert.Contains("Contract.cs", fixture.Result.Output);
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
        Assert.DoesNotContain("hidden", declarations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unrelated", declarations, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, declarations.Split("  read():", StringSplitOptions.None).Length - 1);
        var dispatcher = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "Bindings.g.cs"), TestContext.Current.CancellationToken);
        Assert.Contains("Method(\"thing.read\", typeof(global::Thing), false,", dispatcher);
        Assert.Contains("Method(\"read\", typeof(global::Thing), true,", dispatcher);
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

    private static async Task<(string Path, (int ExitCode, string Output) Result)> Generate(string source)
    {
        var path = Path.Combine(Root, "tests", "Generator", "obj", "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var sourcePath = Path.Combine(path, "Contract.cs");
        await File.WriteAllTextAsync(sourcePath, source);
        await File.WriteAllLinesAsync(Path.Combine(path, "sources.txt"), [sourcePath]);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Microsoft.Extensions.DependencyInjection.ServiceCollection).Assembly.Location)
            .Append(typeof(JsFunctionAttribute).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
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
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }
}
