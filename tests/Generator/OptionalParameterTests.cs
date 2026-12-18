using System.Security;
using Xunit;

namespace Sharpite.Generator.Tests;

public sealed partial class GeneratorTests
{
    private const string OptionalContract = """
        #nullable enable
        #pragma warning disable CS1591
        using System.Threading;
        using Sharpite;
        public enum Mode { Fast, Slow }
        public static class Api {
            [JsFunction] public static string Launch(string id, string? accountId = null, CancellationToken ct = default)
                => $"{id}|{accountId ?? "<null>"}|{ct.IsCancellationRequested}";
            [JsFunction] public static string Defaults(string text = "a\"b\\c", bool enabled = true,
                int count = 7, Mode mode = Mode.Slow, decimal amount = 1.25m, int? limit = null)
                => $"{text}|{enabled}|{count}|{mode}|{amount.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{limit?.ToString() ?? "<null>"}";
        }
        public interface IOptionalService {
            string Run(string? required, string? optional = null);
        }
        public sealed class OptionalService : IOptionalService {
            public string Run(string? required, string? optional = null) => $"{required ?? "<null>"}|{optional ?? "<null>"}";
        }
        public static class Setup {
            public static void Register(SharpiteBuilder builder) => builder.Expose<IOptionalService, OptionalService>();
        }
        """;

    /// <summary>Generated declarations and source distinguish required nullable and optional parameters.</summary>
    [Fact]
    public async Task OptionalParametersTypeCheckAndPreserveWireArguments()
    {
        var fixture = await Generate(OptionalContract);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mts"), """
            import { launch, defaults, optionalService } from '#bindings';
            launch('id');
            launch('id', null);
            launch('id', 'account');
            defaults();
            defaults('text', false, 3, 'Fast', '2.5', 9);
            defaults('text', true, 3, 'Slow', '2.5', null);
            optionalService.run(null);
            optionalService.run('required', null);
            // @ts-expect-error The ID is required.
            launch();
            // @ts-expect-error Nullable does not make the required parameter optional.
            optionalService.run();
            // @ts-expect-error The account ID is a string or null.
            launch('id', 123);
            // @ts-expect-error Boolean defaults do not accept null.
            defaults('text', null);
            // @ts-expect-error Too many arguments.
            launch('id', null, 'extra');
            """, token);
        var compiler = Path.Combine(Root, "web", "node_modules", "typescript", "bin", "tsc");
        foreach (var target in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"),
                System.Text.Json.JsonSerializer.Serialize(new { type = "module", imports = new Dictionary<string, string> { ["#bindings"] = target } }), token);
            var result = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022",
                "--module", "nodenext", "--moduleResolution", "nodenext", "--verbatimModuleSyntax", "check.mts");
            Assert.True(result.ExitCode == 0, result.Output);
        }
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mjs"), """
            import assert from 'node:assert/strict';
            globalThis.__sharpite = { invoke: (name, args) => [name, args] };
            const client = await import(process.argv[2]);
            assert.deepEqual(client.launch('id'), ['launch', ['id']]);
            assert.deepEqual(client.launch('id', null), ['launch', ['id', null]]);
            assert.deepEqual(client.defaults(), ['defaults', []]);
            assert.deepEqual(client.optionalService.run(null), ['optionalService.run', [null]]);
            """, token);
        foreach (var target in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            var result = await Run("node", fixture.Path, "check.mjs", target);
            Assert.True(result.ExitCode == 0, result.Output);
        }
    }

    /// <summary>Generated dispatch applies defaults only to omitted arguments and validates arity.</summary>
    [Fact]
    public async Task OptionalParametersInvokeCompiledBindings()
    {
        var fixture = await Generate(OptionalContract);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var project = $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><AssemblyName>Sharpite.Tests</AssemblyName><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><ProjectReference Include="{{SecurityElement.Escape(Path.Combine(Root, "src", "Sharpite", "Sharpite.csproj"))}}" /></ItemGroup>
            </Project>
            """;
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Fixture.csproj"), project, token);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Main.cs"), """
            using System;
            using System.Collections.Generic;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using Sharpite;
            internal static class Program {
                private static async Task Main() {
                    using var services = new ServiceCollection().AddSingleton<IOptionalService, OptionalService>().BuildServiceProvider();
                    var active = new HashSet<Type> { typeof(IOptionalService) };
                    async Task<string?> Call(string name, string json, CancellationToken ct = default) {
                        var binding = GeneratedBindings.Find(name, active) ?? throw new Exception("Missing binding " + name);
                        return (await binding.Invoke(services, JsonElement.Parse(json), ct)).GetString();
                    }
                    async Task Invalid(string name, string json) {
                        try { await Call(name, json); }
                        catch (ArgumentException) { return; }
                        throw new Exception("Expected invalid argument count for " + name + ": " + json);
                    }
                    void Check(string? actual, string expected) { if (actual != expected) throw new Exception($"Expected {expected}, got {actual}"); }
                    Check(await Call("launch", "[\"id\"]"), "id|<null>|False");
                    Check(await Call("launch", "[\"id\",null]"), "id|<null>|False");
                    Check(await Call("launch", "[\"id\",\"account\"]", new CancellationToken(true)), "id|account|True");
                    Check(await Call("optionalService.run", "[null]"), "<null>|<null>");
                    Check(await Call("optionalService.run", "[\"a\",\"b\"]"), "a|b");
                    Check(await Call("defaults", "[]"), "a\"b\\c|True|7|Slow|1.25|<null>");
                    Check(await Call("defaults", "[\"custom\",false,3,\"Fast\",\"2.5\",4]"), "custom|False|3|Fast|2.5|4");
                    Check(await Call("defaults", "[\"custom\",false,3,\"Fast\",\"2.5\",null]"), "custom|False|3|Fast|2.5|<null>");
                    Check(await Call("defaults", "[\"custom\",false]"), "custom|False|7|Slow|1.25|<null>");
                    var optional = GeneratedBindings.Find("defaults", active)?.InvokeOptional ?? throw new Exception("Missing optional invoker");
                    Check((await optional(services, JsonElement.Parse("[null,false]"), "10", default)).GetString(), "a\"b\\c|False|7|Slow|1.25|<null>");
                    try { await Call("defaults", "[\"custom\",null]"); throw new Exception("Null Boolean accepted"); }
                    catch (JsonException) { }
                    await Invalid("launch", "[]");
                    await Invalid("launch", "[\"a\",null,1]");
                    await Invalid("optionalService.run", "[]");
                    await Invalid("defaults", "[1,2,3,4,5,6,7]");
                }
            }
            """, token);
        var build = await Run("dotnet", fixture.Path, "build", "Fixture.csproj", "-m:1", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        Assert.True(build.ExitCode == 0, build.Output);
        var run = await Run("dotnet", fixture.Path, Path.Combine(fixture.Path, "bin", "Debug", "net11.0", "Sharpite.Tests.dll"));
        Assert.True(run.ExitCode == 0, run.Output);
    }
}
