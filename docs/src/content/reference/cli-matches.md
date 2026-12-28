# Publish matches from a declarative app CLI

Use an app-owned JSON file to define startup arguments and a generated binding to share the accepted matches with one packaged page. Add [System.CommandLine 3.0.0](https://www.nuget.org/packages/System.CommandLine/3.0.0) to the application. This workflow uses the same parser for initial startup and subsequent single-instance launches.

Put this file beside the application's project as `app-cli.json`.

```json
{
  "description": "Review launcher",
  "args": [
    { "name": "verbose", "short": "v", "kind": "flag", "global": true },
    { "name": "tag", "short": "t", "kind": "values", "global": true }
  ],
  "subcommands": {
    "open": {
      "description": "Open a review document",
      "aliases": ["show"],
      "args": [
        { "name": "file", "kind": "positional" },
        { "name": "mode", "short": "m", "kind": "value", "choices": ["quick", "full"] }
      ],
      "subcommands": {
        "inspect": { "description": "Open the metadata view" }
      }
    }
  }
}
```

In the project file, copy that app-owned definition to build and publish outputs.

```xml
<ItemGroup>
  <None Update="app-cli.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
</ItemGroup>
```

Replace the HTML starter's `backend/Program.cs` with this example. The example reads the definition from the app's output directory, before opening a window. Only load a trusted copy supplied by the app.

```csharp
using Sharpite;
using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;

using var grammar = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "app-cli.json")));
var cli = CommandSchema.Root(grammar.RootElement);
var (initial, exitCode) = ParseLaunch(args);
if (initial is not { } accepted) return exitCode;
CliPage.Apply(accepted);

var policy = BindingCapabilities.FromJson("""
    {"version":1,"capabilities":[{"id":"cli-main","windows":["main"],
      "origins":["https://sharpite.localhost","sharpite://localhost"],
      "platforms":["windows","linux","macos"],"permissions":["cli.read-matches"]}]}
    """, """
    {"version":1,"permissions":[{"id":"cli.read-matches","effect":"allow",
      "operation":"invoke","commands":["getCliMatches"]}]}
    """);
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.launch-settings", "Review launcher")
    .UseSingleInstance()
    .MainWindow(window => window.UseBindingPolicy(policy.Allows))
    .Build();
app.Activated += tokens =>
{
    var (next, _) = ParseLaunch(tokens, showDiagnostics: false);
    if (next is { } matches) CliPage.Apply(matches);
};
app.Run();
return Environment.ExitCode;

(JsonElement? Matches, int ExitCode) ParseLaunch(string[] tokens, bool showDiagnostics = true)
{
    var parsed = cli.Command.Parse(tokens, new ParserConfiguration { ResponseFileTokenReplacer = null });
    int status = parsed.Invoke(new InvocationConfiguration
    {
        Output = showDiagnostics ? Console.Out : TextWriter.Null,
        Error = showDiagnostics ? Console.Error : TextWriter.Null
    });
    if (status != 0 || !ReferenceEquals(parsed.Action, parsed.CommandResult.Command.Action))
        return (null, status);
    using var document = JsonDocument.Parse(cli.Snapshot(parsed).ToJsonString());
    return (document.RootElement.Clone(), 0);
}

/// <summary>Shares the last accepted launch with the granted packaged page.</summary>
public static class CliPage
{
    private sealed record Snapshot(JsonElement Matches);
    private static Snapshot? current;
    internal static void Apply(JsonElement matches) => Volatile.Write(ref current, new(matches));

    /// <summary>Returns the argument matches and any selected subcommand.</summary>
    [JsFunction]
    public static JsonElement GetCliMatches() => Volatile.Read(ref current)!.Matches;
}

internal sealed class CommandSchema
{
    private readonly Dictionary<string, Func<ParseResult, JsonObject>> arguments = new(StringComparer.Ordinal);
    private readonly List<CommandSchema> children = [];

    private CommandSchema(Command command, JsonElement schema)
    {
        Command = command;
        command.SetAction(_ => 0);
        foreach (var alias in Strings(schema, "aliases")) command.Aliases.Add(alias);
        if (schema.TryGetProperty("args", out var args))
            foreach (var arg in args.EnumerateArray()) AddArgument(arg);
        if (schema.TryGetProperty("subcommands", out var subcommands))
            foreach (var child in subcommands.EnumerateObject())
            {
                var next = new CommandSchema(new Command(child.Name, Description(child.Value)), child.Value);
                command.Subcommands.Add(next.Command);
                children.Add(next);
            }
    }

    internal Command Command { get; }
    internal static CommandSchema Root(JsonElement schema) => new(new RootCommand(Description(schema)), schema);

    private static string Description(JsonElement schema) =>
        schema.TryGetProperty("description", out var value) ? value.GetString() ?? "" : "";

    private static string[] Strings(JsonElement schema, string name) =>
        schema.TryGetProperty(name, out var value) ? value.EnumerateArray().Select(item => item.GetString()!).ToArray() : [];

    private void AddArgument(JsonElement schema)
    {
        var name = schema.GetProperty("name").GetString()!;
        var aliases = schema.TryGetProperty("short", out var shortName) ? new[] { "-" + shortName.GetString() } : [];
        bool global = schema.TryGetProperty("global", out var recursive) && recursive.GetBoolean();
        var choices = Strings(schema, "choices");
        switch (schema.GetProperty("kind").GetString())
        {
            case "flag":
                var flag = new Option<bool>("--" + name, aliases);
                AddOption(flag, item => JsonValue.Create(item));
                break;
            case "value":
                var value = new Option<string>("--" + name, aliases) { Arity = ArgumentArity.ExactlyOne };
                AddOption(value, item => JsonValue.Create(item));
                break;
            case "values":
                var values = new Option<string[]>("--" + name, aliases)
                {
                    Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true
                };
                AddOption(values, items => items is not { Length: > 0 } ? null :
                    new JsonArray(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()));
                break;
            case "positional":
                var position = new Argument<string>(name) { Arity = ArgumentArity.ExactlyOne, Description = Description(schema) };
                if (choices.Length != 0) position.AcceptOnlyFromAmong(choices);
                Command.Arguments.Add(position);
                arguments.Add(name, parsed => Match(JsonValue.Create(parsed.GetValue(position)), parsed.GetResult(position)?.Tokens.Count ?? 0));
                break;
            default:
                throw new JsonException($"Unknown argument kind for {name}.");
        }

        void AddOption<T>(Option<T> option, Func<T?, JsonNode?> json)
        {
            option.Recursive = global;
            option.Description = Description(schema);
            if (choices.Length != 0) option.AcceptOnlyFromAmong(choices);
            Command.Options.Add(option);
            arguments.Add(name, parsed => Match(json(parsed.GetValue(option)), parsed.GetResult(option)?.IdentifierTokenCount ?? 0));
        }
    }

    private static JsonObject Match(JsonNode? value, int occurrences) =>
        new() { ["value"] = value, ["occurrences"] = occurrences };

    internal JsonObject Snapshot(ParseResult parsed)
    {
        var matches = new JsonObject();
        foreach (var (name, read) in arguments) matches.Add(name, read(parsed));
        var child = children.FirstOrDefault(item => parsed.GetResult(item.Command) is not null);
        return new JsonObject
        {
            ["args"] = matches,
            ["subcommand"] = child is null ? null : new JsonObject
            {
                ["name"] = child.Command.Name,
                ["matches"] = child.Snapshot(parsed)
            }
        };
    }
}
```

Replace the starter's `frontend/index.html` with a page that calls the generated binding.

```html
<!doctype html>
<html lang="en">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Review launcher</title>
<main>
  <h1>Launch matches</h1>
  <button id="refresh" type="button">Refresh matches</button>
  <p id="status" role="status"></p>
  <label for="matches">Accepted arguments</label>
  <pre style="white-space: pre-wrap; overflow-wrap: anywhere"><output id="matches" for="refresh"></output></pre>
</main>
<script type="module">
  import { getCliMatches } from '/sharpite/bindings.js';
  const refresh = document.querySelector('#refresh');
  const status = document.querySelector('#status');
  const matches = document.querySelector('#matches');
  async function render() {
    refresh.disabled = true;
    status.textContent = '';
    try {
      matches.textContent = JSON.stringify(await getCliMatches(), null, 2);
    } catch {
      status.textContent = 'Could not load matches. Check this window’s binding permissions and try again.';
    } finally {
      refresh.disabled = false;
    }
  }
  refresh.addEventListener('click', render);
  await render();
</script>
```

Start the app once, then run `dotnet run -- show "review notes.txt" -vv -t draft -t ready -m quick` in another terminal. Refresh the first window. It shows the canonical `open` subcommand, the file as one positional value, the two tags and the count of each option. Run `dotnet run -- open --help` for help or pass `-m unsupported` to see the validation error. Help, version and invalid input exit without replacing the accepted matches.

Run `dotnet run -- open "review notes.txt" inspect -v` to see the nested `inspect` match under `open`.

The schema in this recipe supports flags, scalar and list options, required positional arguments in declaration order, choices, global options, command aliases and nested subcommands. Match values are booleans, strings, arrays or null, with the supplied occurrence count. Extend the app's schema if its command line needs additional rules.

The binding policy grants only `getCliMatches` to the packaged main window. The desktop activation grant stays off, so the page cannot read raw tokens. Filter or omit sensitive option values before publishing a match snapshot. [Binding policies](../desktop/binding-policy.md) · [Single-instance activation](../desktop/activation.md) · [Tauri's CLI configuration and match permissions](https://v2.tauri.app/plugin/cli/).

Run `pwsh ./eng/test-desktop-app-arguments.ps1 -Desktop -Declarative` to qualify the recipe. Add `-RuntimeIdentifier win-x86` on x64 Windows to publish a self-contained x86 apphost and verify it under WOW64.
