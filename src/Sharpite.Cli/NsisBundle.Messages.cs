using System.Text;
using System.Text.Json;

namespace Sharpite.Cli;

internal sealed partial class NsisBundle
{
    private sealed class InstallerMessages
    {
        private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
        {
            ["upgradeIdentity"] = "This installation belongs to a different upgrade identity.",
            ["startMenuFolderMismatch"] = "This installation uses a different Start menu folder. Uninstall it before changing nsis.startMenuFolder.",
            ["uninstallToken"] = "Uninstall could not verify the process token.",
            ["uninstallElevatedCurrentUser"] = "Current-user uninstall cannot continue from an elevated process.",
            ["uninstallElevationFailed"] = "The elevated uninstall handoff did not produce an elevated process.",
            ["elevationMarkerValue"] = "The elevation handoff marker cannot have a value.",
            ["elevationIdentity"] = "The elevation handoff identity is invalid.",
            ["currentUserOptionValue"] = "The /CurrentUser option cannot have a value.",
            ["allUsersOptionValue"] = "The /AllUsers option cannot have a value.",
            ["conflictingScopes"] = "Choose only one install scope: /CurrentUser or /AllUsers.",
            ["scopePrompt"] = "Choose whether to install this app for your account or for all users of this computer.",
            ["allUsersChoice"] = "Install for all users (administrator required)",
            ["currentUserChoice"] = "Install for the current user",
            ["administratorApproval"] = "The operation did not complete with administrator approval.",
            ["unsafePath"] = "Setup found a symbolic link or junction in an installation path.",
            ["bothScopesInstalled"] = "Multiple Sharpite installations use both Windows scopes. Uninstall one before continuing.",
            ["currentUserScopeExists"] = "An existing current-user installation was found. Rerun setup with /CurrentUser or uninstall it before changing scope.",
            ["machineScopeExists"] = "An existing per-machine installation was found. Rerun setup with /AllUsers or uninstall it before changing scope.",
            ["setupToken"] = "Setup could not verify the process token.",
            ["setupElevatedCurrentUser"] = "Current-user setup cannot continue from an elevated process.",
            ["setupElevationFailed"] = "The elevated handoff did not produce an elevated process.",
            ["resourceConflict"] = "Setup found a file, shortcut or protocol already owned by another installation.",
            ["writeFailed"] = "Setup could not write or update the installed files. Close the app and run setup again.",
            ["removeFailed"] = "Setup could not remove an installed file. Close the app and try again.",
            ["unsupportedWindows"] = "This setup requires Windows 10 or later on {architecture}.",
            ["webView2Required"] = "This setup requires {runtime}. Update the Runtime, then run setup again.",
            ["webView2Installing"] = "Installing the Microsoft Edge WebView2 Runtime.",
            ["webView2InstallingOrUpdating"] = "Installing or updating the Microsoft Edge WebView2 Runtime.",
            ["webView2ExitCode"] = "WebView2 installer exit code: {exitCode}",
            ["webView2InstallationFailed"] = "Setup could not install {runtime}. Install or repair the Runtime, then run setup again.",
        };
        private readonly string[] languages;
        private readonly string architecture;
        private readonly string runtime;
        private readonly Dictionary<string, Dictionary<string, string>> translations = new(StringComparer.OrdinalIgnoreCase);

        internal InstallerMessages(JsonElement? files, string[] languages, string? manifestDirectory,
            string architecture, string? minimumWebView2Version)
        {
            this.languages = languages;
            this.architecture = architecture;
            runtime = minimumWebView2Version is null ? "the Microsoft Edge WebView2 Runtime" :
                $"Microsoft Edge WebView2 Runtime {minimumWebView2Version} or later";
            if (files is null) return;
            if (files.Value.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("nsis.customLanguageFiles must be an object mapping languages to JSON files.");
            foreach (var file in files.Value.EnumerateObject())
            {
                if (!languages.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"Add the language '{file.Name}' from nsis.customLanguageFiles to nsis.languages.");
                if (translations.ContainsKey(file.Name))
                    throw new ArgumentException($"nsis.customLanguageFiles repeats the language '{file.Name}'.");
                if (file.Value.ValueKind != JsonValueKind.String || file.Value.GetString() is not { Length: > 0 } path ||
                    Path.IsPathRooted(path) || manifestDirectory is null)
                    throw new ArgumentException("Use JSON file paths relative to the manifest in nsis.customLanguageFiles.");
                translations.Add(file.Name, Load(path, manifestDirectory));
            }
        }

        internal string Get(string key) => Quote(translations.Count == 0 ? Render(key, Defaults[key]) : $"$(Sharpite_{key})");

        internal void AppendTranslations(StringBuilder script)
        {
            if (translations.Count == 0) return;
            foreach (var language in languages)
            {
                translations.TryGetValue(language, out var messages);
                foreach (var (key, fallback) in Defaults)
                {
                    string message = messages?.GetValueOrDefault(key) ?? fallback;
                    script.AppendLine($"LangString Sharpite_{key} ${{LANG_{language.ToUpperInvariant()}}} {Quote(Render(key, message))}");
                }
            }
        }

        private static string? Placeholder(string key) => key switch
        {
            "unsupportedWindows" => "{architecture}",
            "webView2Required" or "webView2InstallationFailed" => "{runtime}",
            "webView2ExitCode" => "{exitCode}",
            _ => null
        };

        private string Render(string key, string template)
        {
            if (Placeholder(key) is not { } marker) return RuntimeText(template);
            int position = template.IndexOf(marker, StringComparison.Ordinal);
            // Only the known NSIS register is executable interpolation. The translation
            // and the build-time values are always escaped as literal NSIS text.
            string value = marker switch
            {
                "{architecture}" => RuntimeText(architecture),
                "{runtime}" => RuntimeText(runtime),
                _ => "$R3"
            };
            return RuntimeText(template[..position]) + value + RuntimeText(template[(position + marker.Length)..]);
        }

        private static Dictionary<string, string> Load(string path, string manifestDirectory)
        {
            path = ResolveRegularAsset(path, manifestDirectory, ".json", "nsis.customLanguageFiles", "JSON");
            using var input = File.OpenRead(path);
            if (input.Length > 64 * 1024) throw new InvalidDataException("A custom NSIS language file must be at most 64 KiB.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("The custom NSIS language file changed while being read.");
            var content = bytes.AsMemory();
            if (content.Span.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("A custom NSIS language file must contain an object of translated strings.");
            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!Defaults.ContainsKey(property.Name))
                    throw new InvalidDataException($"Unknown NSIS translation key '{property.Name}'.");
                if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: > 0 and <= 240 } value ||
                    value.Any(char.IsControl) || string.IsNullOrWhiteSpace(value))
                    throw new InvalidDataException($"NSIS translation '{property.Name}' must be single-line text up to 240 characters.");
                if (Placeholder(property.Name) is { } marker)
                {
                    int index = value.IndexOf(marker, StringComparison.Ordinal);
                    if (index < 0 || index != value.LastIndexOf(marker, StringComparison.Ordinal))
                        throw new InvalidDataException($"NSIS translation '{property.Name}' must contain '{marker}' exactly once.");
                }
                if (!messages.TryAdd(property.Name, value))
                    throw new InvalidDataException($"Duplicate NSIS translation key '{property.Name}'.");
            }
            return messages;
        }
    }
}
