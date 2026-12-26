using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>Reusable, deny-by-default rules for generated application bindings.</summary>
public sealed class BindingCapabilities
{
    private readonly List<Rule> rules = [];
    private sealed record Rule(BindingGrant Grant, HashSet<(string, string)> Allow, HashSet<(string, string)> Deny);
    private BindingCapabilities() { }

    /// <summary>Loads version 1 application capabilities and named plugin or application permissions.</summary>
    /// <param name="capabilities">Trusted JSON specifying exact windows, origins, platforms and permission IDs.</param>
    /// <param name="manifests">Trusted JSON documents containing named permissions.</param>
    /// <returns>A policy ready to pass to <see cref="WindowOptions.UseBindingPolicy"/> via <see cref="Allows"/>.</returns>
    public static BindingCapabilities FromJson(string capabilities, params string[] manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        var permissions = new Dictionary<string, BindingPermission>(StringComparer.Ordinal);
        var json = BindingCapabilityJson.Default;
        foreach (var manifest in manifests)
        {
            var file = Parse(manifest, json.BindingPermissionFile);
            if (file.Version != 1 || file.Permissions is not { Length: > 0 })
                throw new JsonException("Expected version 1 binding permissions.");
            foreach (var p in file.Permissions)
            {
                if (p is null || !Name(p.Id) || !permissions.TryAdd(p.Id, p))
                    throw new JsonException("Permission IDs must be unique and nonempty.");
                if (p.Effect is not ("allow" or "deny") ||
                    p.Operation is not ("invoke" or "stream" or "subscribe" or "event" or "request"))
                    throw new JsonException("Unknown permission effect or operation.");
                Validate(p.Commands);
                if (p.Commands.Any(c => c.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal)))
                    throw new JsonException("Use separate desktop grants for native commands.");
            }
        }

        var app = Parse(capabilities, json.BindingGrantFile);
        if (app.Version != 1 || app.Capabilities is null)
            throw new JsonException("Expected version 1 binding capabilities.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new BindingCapabilities();
        foreach (var grant in app.Capabilities)
        {
            if (grant is null || !Name(grant.Id) || !ids.Add(grant.Id))
                throw new JsonException("Capability IDs must be unique and nonempty.");
            Validate(grant.Windows);
            Validate(grant.Platforms);
            Validate(grant.Origins);
            Validate(grant.Permissions);
            if (grant.Platforms.Any(p => p is not ("windows" or "linux" or "macos")))
                throw new JsonException("Unknown desktop platform.");
            foreach (var value in grant.Origins)
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
                    uri.UserInfo.Length != 0 || uri.GetLeftPart(UriPartial.Authority) != value)
                    throw new JsonException("Use exact, canonical origins without paths or credentials.");
            var rule = new Rule(grant, [], []);
            foreach (var id in grant.Permissions)
            {
                if (!permissions.TryGetValue(id, out var permission))
                    throw new JsonException("Unknown binding permission.");
                var entries = permission.Effect == "allow" ? rule.Allow : rule.Deny;
                foreach (var command in permission.Commands)
                    entries.Add((permission.Operation, command));
            }
            result.rules.Add(rule);
        }
        return result;
    }

    /// <summary>Checks an exact window, platform, origin, operation and command. Any matching denial wins.</summary>
    /// <param name="context">The trusted context passed to the window binding policy.</param>
    /// <returns>True only for a matching allow rule with no matching denial.</returns>
    public bool Allows(BindingPolicyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var allowed = false;
        foreach (var rule in rules)
        {
            var grant = rule.Grant;
            if (!grant.Windows.Contains(context.WindowName) || !grant.Origins.Contains(context.SourceOrigin) ||
                !grant.Platforms.Contains(context.Platform)) continue;
            var key = (context.Operation, context.Command);
            if (rule.Deny.Contains(key)) return false;
            allowed |= rule.Allow.Contains(key);
        }
        return allowed;
    }

    private static bool Name(string value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() &&
        !value.Contains('*') && !value.Any(char.IsControl);

    private static void Validate(string[] values)
    {
        if (values is not { Length: > 0 } || !values.All(Name) || values.Distinct(StringComparer.Ordinal).Count() != values.Length)
            throw new JsonException("Expected a nonempty array of unique, exact names.");
    }

    private static T Parse<T>(string text, JsonTypeInfo<T> type) where T : class =>
        JsonSerializer.Deserialize(text, type) ?? throw new JsonException("Expected an object.");
}

internal sealed record BindingPermissionFile(int Version, BindingPermission[] Permissions);
internal sealed record BindingPermission(string Id, string Effect, string Operation, string[] Commands);
internal sealed record BindingGrantFile(int Version, BindingGrant[] Capabilities);
internal sealed record BindingGrant(string Id, string[] Windows, string[] Origins, string[] Platforms, string[] Permissions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(BindingPermissionFile))]
[JsonSerializable(typeof(BindingGrantFile))]
internal sealed partial class BindingCapabilityJson : JsonSerializerContext;
