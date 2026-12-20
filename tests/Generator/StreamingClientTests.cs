using System.Security;
using Xunit;

namespace Sharpite.Generator.Tests;

public sealed partial class GeneratorTests
{
    /// <summary>Direct and task-wrapped streams generate compatible host and client code.</summary>
    [Fact]
    public async Task StreamBindingsExposeTypedItemsInBothClientFormats()
    {
        var fixture = await Generate("""
            #nullable enable
            #pragma warning disable CS1591
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Sharpite;
            public sealed class PayloadError() : JsException("payload", "Invalid payload");
            public static class Api {
                [JsFunction]
                public static Task<IAsyncEnumerable<int>> Read(int start) => Task.FromResult(Count(start));
                private static async IAsyncEnumerable<int> Count(int start) { await Task.Yield(); yield return start; }
                [JsFunction] public static BinaryResult Raw() => new(new byte[] { 1, 0, 255 });
                [JsFunction] public static byte[] Legacy() => [1, 0, 255];
                [JsFunction, JsThrows<PayloadError>] public static BinaryResult Echo(BinaryInput data, bool enabled = true) => new(data.Bytes);
            }
            public interface ITopics {
                IAsyncEnumerable<string?> Read(string? prefix = null);
                IAsyncEnumerable<BinaryResult> Bytes();
                IAsyncEnumerable<int> ReadBytes(BinaryInput data);
                [JsThrows<PayloadError>] IAsyncEnumerable<BinaryResult> Echo(BinaryInput data);
            }
            public static class Setup {
                public static void Register(SharpiteBuilder builder) => builder.Expose<ITopics>();
            }
            """);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var token = TestContext.Current.CancellationToken;
        var framework = SecurityElement.Escape(Path.Combine(Root, "src", "Sharpite", "Sharpite.csproj"));
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "Fixture.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><ProjectReference Include="{{framework}}" /></ItemGroup>
            </Project>
            """, token);
        var build = await Run("dotnet", fixture.Path, "build", "Fixture.csproj", "-m:1", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        Assert.True(build.ExitCode == 0, build.Output);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mts"), """
            import { echo, legacy, raw, read, topics } from '#bindings';
            for await (const item of read(12)) {
              const value: number = item;
              // @ts-expect-error The numeric stream does not yield strings.
              const text: string = item;
            }
            const item = await topics.read().next();
            if (!item.done) {
              const text: string | null = item.value;
              // @ts-expect-error An item may be null.
              const strictText: string = item.value;
            }
            topics.read(null);
            // @ts-expect-error The starting count is required.
            read();
            const buffer: ArrayBuffer = await raw();
            const base64: string = await legacy();
            const echoed: ArrayBuffer = await echo(new Uint8Array([0, 128]));
            await echo(echoed, false);
            // @ts-expect-error Raw input requires a byte view or buffer.
            await echo('AA==');
            const parsed: AsyncIterable<number> = topics.readBytes(echoed);
            const chunks: AsyncIterable<ArrayBuffer> = topics.echo(echoed);
            for await (const chunk of topics.bytes()) {
              const payload: ArrayBuffer = chunk;
            }
            """, token);
        var compiler = Path.Combine(Root, "web", "node_modules", "typescript", "bin", "tsc");
        foreach (var target in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"),
                System.Text.Json.JsonSerializer.Serialize(new { type = "module", imports = new Dictionary<string, string> { ["#bindings"] = target } }), token);
            var result = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022",
                "--module", "nodenext", "--moduleResolution", "nodenext", "check.mts");
            Assert.True(result.ExitCode == 0, result.Output);
        }
    }
}
