using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Generator.Tests;

public sealed partial class GeneratorTests
{
    /// <summary>A referenced plugin's service only gets typed bindings when the consumer opts in.</summary>
    [Fact]
    public async Task ReferencedPluginDoesNotImplicitlyExposeItsContract()
    {
        const string app = """
            using Sharpite;
            using Sharpite.Generator.Tests;
            public static class AppSetup {
                public static void Register(SharpiteBuilder builder) {
                    builder.UsePlugin(new ExternalNotesPlugin());
                    // ExposeHere
                }
            }
            """;
        var reference = typeof(ExternalNotesPlugin).Assembly.Location;
        var privateFixture = await Generate(app, reference);
        var exposedFixture = await Generate(app.Replace("// ExposeHere", "builder.Expose<IExternalNotes>();", StringComparison.Ordinal), reference);
        Assert.True(privateFixture.Result.ExitCode == 0, privateFixture.Result.Output);
        Assert.True(exposedFixture.Result.ExitCode == 0, exposedFixture.Result.Output);
        var token = TestContext.Current.CancellationToken;
        var privateDeclarations = await File.ReadAllTextAsync(Path.Combine(privateFixture.Path, "bindings.d.ts"), token);
        var exposedDeclarations = await File.ReadAllTextAsync(Path.Combine(exposedFixture.Path, "bindings.d.ts"), token);
        var exposedDispatcher = await File.ReadAllTextAsync(Path.Combine(exposedFixture.Path, "Bindings.g.cs"), token);
        Assert.DoesNotContain("externalNotes", privateDeclarations, StringComparison.Ordinal);
        Assert.Contains("externalNotes", exposedDeclarations, StringComparison.Ordinal);
        Assert.Contains("getTitle(): Promise<string>", exposedDeclarations, StringComparison.Ordinal);
        Assert.Contains("externalNotes.getTitle", exposedDispatcher, StringComparison.Ordinal);
    }
}

/// <summary>Contract from the referenced plugin assembly, rather than the consumer's source.</summary>
public interface IExternalNotes
{
    /// <summary>Gets the notebook title.</summary>
    string GetTitle();
}

/// <summary>Reusable fixture plugin.</summary>
public sealed class ExternalNotesPlugin : ISharpitePlugin
{
    /// <inheritdoc/>
    public string Id => "external.notes";
    /// <inheritdoc/>
    public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration) =>
        services.AddSingleton<IExternalNotes>(new ExternalNotes(configuration["Title"] ?? "Notes"));

    private sealed record ExternalNotes(string Title) : IExternalNotes
    {
        public string GetTitle() => Title;
    }
}
