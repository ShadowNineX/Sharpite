using Xunit;

namespace Sharpite.Generator.Tests;

public sealed partial class GeneratorTests
{
    private const string TypedErrorContract = """
        /// <summary>A command payload.</summary>
        /// <param name="Project">Project name.</param>
        /// <param name="Data">Arbitrary JSON.</param>
        public sealed record InspectInput(string Project, System.Text.Json.JsonElement? Data);
        /// <summary>Details for a failed inspection.</summary>
        /// <param name="Project">Project name.</param>
        public sealed record InspectFailure(string Project);
        /// <summary>An error with details.</summary>
        /// <param name="details">Inspection details.</param>
        public sealed class ProjectError(InspectFailure? details) : JsException<InspectFailure?>("project", "Check the project", details);
        /// <summary>An error without details.</summary>
        public sealed class OfflineError() : JsException("offline", "Try again later");
        /// <summary>A Sharpite command.</summary>
        public static class Inspector {
            /// <summary>Inspects a project.</summary>
            /// <param name="input">The project to inspect.</param>
            [JsFunction, JsThrows<ProjectError>, JsThrows<OfflineError>]
            public static bool Inspect(InspectInput input) => true;
            /// <summary>Echoes the JSON value.</summary>
            /// <param name="input">The JSON value.</param>
            [JsFunction] public static System.Text.Json.JsonElement? EchoJson(System.Text.Json.JsonElement? input) => input;
            /// <summary>Returns an unrelated value.</summary>
            [JsFunction("Error")] public static int ReadErrorCount() => 5;
        }
        /// <summary>Inspection service.</summary>
        public interface IProjects {
            /// <summary>Lists matching projects.</summary>
            /// <param name="input">The project to inspect.</param>
            [JsThrows<ProjectError>] System.Collections.Generic.List<InspectInput> List(InspectInput input);
        }
        /// <summary>Inspection service implementation.</summary>
        public sealed class Projects : IProjects {
            /// <inheritdoc />
            public System.Collections.Generic.List<InspectInput> List(InspectInput input) => [input];
        }
        /// <summary>Service registration.</summary>
        public static class InspectionSetup {
            /// <summary>Registers the inspection service.</summary>
            /// <param name="builder">The host builder.</param>
            public static void Register(SharpiteBuilder builder) => builder.Expose<IProjects, Projects>();
        }
        """;

    /// <summary>Generates typed errors for both static and service bindings, scoped by method.</summary>
    [Fact]
    public async Task TypedErrorsRoundTripThroughBothClientFormats()
    {
        var fixture = await Generate("#nullable enable\nusing Sharpite;\n" + TypedErrorContract);
        Assert.True(fixture.Result.ExitCode == 0, fixture.Result.Output);
        var token = TestContext.Current.CancellationToken;
        var csharp = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "Bindings.g.cs"), token);
        Assert.Contains("JsonSerializable(typeof(global::InspectFailure), TypeInfoPropertyName =", csharp);
        Assert.Contains("Error<global::ProjectError, global::InspectFailure?>(\"inspect\", \"ProjectError\"", csharp);
        Assert.Contains("Error<global::OfflineError>(\"inspect\", \"OfflineError\");", csharp);
        Assert.Contains("Error<global::ProjectError, global::InspectFailure?>(\"projects.list\", \"ProjectError\"", csharp);

        var declarations = await File.ReadAllTextAsync(Path.Combine(fixture.Path, "bindings.d.ts"), token);
        Assert.Contains("echoJson(input: unknown | null): Promise<unknown | null>", declarations);
        Assert.Contains("@throws {ProjectError}", declarations);
        Assert.Contains("@throws {OfflineError}", declarations);
        Assert.Equal(1, declarations.Split("class ProjectError", StringSplitOptions.None).Length - 1);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"), """{"type":"module","imports":{"#bindings":"./bindings.js"}}""", token);
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mjs"), """
            import assert from 'node:assert/strict';
            const input = { project: 'Foxlight', data: null };
            const projectError = Object.assign(new Error('Check the project'), {
              name: 'ProjectError', code: 'project', details: { project: input.project },
            });
            const offlineError = Object.assign(new Error('Try again later'), {
              name: 'OfflineError', code: 'offline', details: null,
            });
            const unknownError = new Error('Remote failure');
            globalThis.__sharpite = {
              isBindingError: error => error === projectError || error === offlineError,
              invoke: async (name, args) => {
                if (name === 'echoJson') throw projectError;
                if (name === 'Error') return 5;
                assert.deepEqual(args, [input]);
                if (failure) throw failure;
                if (name === 'inspect') return true;
                if (name === 'projects.list') return [input];
                assert.fail(name);
              },
            };
            const client = await import(process.argv[2]);
            let failure;
            assert.equal(await client.inspect(input), true);
            assert.deepEqual(await client.projects.list(input), [input]);
            assert.equal(await client.Error(), 5);
            failure = projectError;
            for (const invoke of [client.inspect, client.projects.list]) {
              await assert.rejects(() => invoke(input), error => {
                assert.ok(error instanceof client.ProjectError && error instanceof Error);
                assert.equal(error.name, 'ProjectError');
                assert.equal(error.message, 'Check the project');
                assert.equal(error.code, 'project');
                assert.deepEqual(error.details, { project: 'Foxlight' });
                return true;
              });
            }
            await assert.rejects(() => client.echoJson(null), error => error === projectError);
            failure = offlineError;
            await assert.rejects(() => client.inspect(input), error =>
              error instanceof client.OfflineError && error.code === 'offline' && error.details === null);
            await assert.rejects(() => client.projects.list(input), error => error === offlineError);
            failure = Object.assign(new Error('Local serialization failed'), { name: 'ProjectError', code: 'local', details: null });
            await assert.rejects(() => client.inspect(input), error => error === failure);
            failure = unknownError;
            await assert.rejects(() => client.inspect(input), error => error === unknownError);
            const pending = client.inspect(input);
            delete globalThis.__sharpite;
            await assert.rejects(pending, error => error === unknownError);
            """, token);
        foreach (var client in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            var result = await Run("node", fixture.Path, "check.mjs", client);
            Assert.True(result.ExitCode == 0, result.Output);
        }

        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "check.mts"), """
            import { inspect, projects, echoJson, ProjectError, OfflineError } from '#bindings';
            const input = { project: 'Foxlight', data: { release: 1 } };
            const inspected: boolean = await inspect(input);
            const projectsFound: { project: string; data: unknown }[] = await projects.list(input);
            const json: unknown = await echoJson({ projects: projectsFound });
            const error: Error = new ProjectError('Check the project', 'project', null);
            if (error instanceof ProjectError) {
              const project: string | undefined = error.details?.project;
              const code: string = error.code;
              // @ts-expect-error Error details use the source-generated contract.
              error.details?.path;
            }
            const absent: null = new OfflineError('Try again later', 'offline').details;
            """, token);
        var compiler = Path.Combine(Root, "web", "node_modules", "typescript", "bin", "tsc");
        foreach (var client in new[] { "./bindings.js", "./typed client/bindings.ts" })
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Path, "package.json"),
                $$$"""{"type":"module","imports":{"#bindings":"{{{client}}}"}}""", token);
            var result = await Run("node", fixture.Path, compiler, "--strict", "--noEmit", "--target", "es2022",
                "--module", "nodenext", "--moduleResolution", "nodenext", "--verbatimModuleSyntax", "check.mts");
            Assert.True(result.ExitCode == 0, result.Output);
        }
    }

    /// <summary>Rejects open error hierarchies and colliding client exports with a generator diagnostic.</summary>
    /// <param name="contract">The rejected declaration.</param>
    /// <param name="diagnostic">The expected diagnostic.</param>
    [Theory]
    [InlineData("public class AppError() : JsException(\"code\", \"message\"); [JsFunction, JsThrows<AppError>] public static void Run() {}", "requires a public sealed")]
    [InlineData("public sealed class Error() : JsException(\"code\", \"message\"); [JsFunction, JsThrows<Error>] public static void Run() {}", "reserved JavaScript error name 'Error'")]
    [InlineData("public sealed class AppError() : JsException(\"code\", \"message\"); [JsFunction(\"AppError\"), JsThrows<AppError>] public static void Run() {}", "conflicts with a method or service export")]
    public async Task InvalidTypedErrorsProduceDiagnostics(string contract, string diagnostic)
    {
        var fixture = await Generate($"using Sharpite; public static class Api {{ {contract} }}");
        Assert.NotEqual(0, fixture.Result.ExitCode);
        Assert.Contains(diagnostic, fixture.Result.Output);
    }

    /// <summary>Matches framework declarations by symbol and reports distinct error classes with the same name.</summary>
    [Fact]
    public async Task TypedErrorsUseFrameworkSymbolsAndRequireUniqueExportNames()
    {
        var fixture = await Generate("""
            using Sharpite;
            namespace First {
                public sealed class AppError() : JsException("code", "first");
                public sealed class JsThrowsAttribute<T> : System.Attribute;
            }
            namespace Second {
                public sealed class AppError() : JsException("code", "second");
            }
            public static class Api {
                [JsFunction, JsThrows<First.AppError>, First.JsThrows<string>] public static void Read() {}
                [JsFunction, JsThrows<Second.AppError>] public static void Write() {}
            }
            """);
        Assert.NotEqual(0, fixture.Result.ExitCode);
        Assert.Contains("Duplicate JavaScript error name 'AppError'", fixture.Result.Output);
    }
}
