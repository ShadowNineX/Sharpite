using Xunit;

namespace Sharpite.Generator.Tests;

public sealed partial class GeneratorTests
{
    /// <summary>Compiles a strict TypeScript consumer and exercises the generated client against the embedded bridge.</summary>
    [Fact]
    public async Task EveryDesktopMemberUsesTheEmbeddedBridge()
    {
        var fixture = await Generate("internal sealed class DesktopConsumer;");
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var token = TestContext.Current.CancellationToken;
        var path = fixture.Path;
        await File.WriteAllTextAsync(Path.Combine(path, "package.json"), """{"type":"module","imports":{"#bindings":"./bindings.js"}}""", token);
        File.Copy(Path.Combine(Root, "tests", "Generator", "DesktopClient.mts"), Path.Combine(path, "DesktopClient.mts"));
        await using var embedded = typeof(SharpiteApp).Assembly.GetManifestResourceStream("Sharpite.Bridge")!;
        await using (var file = File.Create(Path.Combine(path, "bridge.js")))
            await embedded.CopyToAsync(file, token);

        var dependencies = Path.Combine(Root, "web", "node_modules");
        var compiler = Path.Combine(dependencies, "typescript", "bin", "tsc");
        var build = await Run("node", path, compiler, "--strict", "--noEmitOnError", "--target", "es2022",
            "--module", "nodenext", "--typeRoots", Path.Combine(dependencies, "@types"), "--types", "node", "DesktopClient.mts");
        Assert.True(build.ExitCode == 0, build.Output);
        foreach (var transport in new[] { "webview2", "webkit", "chromium" })
        {
            var result = await Run("node", path, "DesktopClient.mjs", transport);
            Assert.True(result.ExitCode == 0, $"{transport} desktop bindings failed. {result.Output}");
        }
    }
}
