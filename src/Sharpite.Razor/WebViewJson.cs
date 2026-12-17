using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;

namespace Sharpite;

// Blazor WebView 11.0.1 uses a separate, assembly-local serializer for IpcCommon.
// Only its fixed message types belong here. Application types stay on each page's JS runtime.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(JsonElement[]))]
[JsonSerializable(typeof(IEnumerable<object>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(NavigationOptions))]
[JsonSerializable(typeof(JSCallResultType))]
[JsonSerializable(typeof(JSCallType))]
internal sealed partial class WebViewJson : JsonSerializerContext
{
    private static readonly Lock Gate = new();

    // WebView has no public IPC options hook. Resolve the field at compile time for Native AOT.
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "Options")]
    private static extern ref JsonSerializerOptions IpcOptions(
        [UnsafeAccessorType("Microsoft.AspNetCore.Components.JsonSerializerOptionsProvider, Microsoft.AspNetCore.Components.WebView")]
        object? provider);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_JsonSerializerOptions")]
    private static extern JsonSerializerOptions GetRuntimeOptions(JSRuntime runtime);

    internal static void Configure(IServiceCollection services, IReadOnlyList<JsonSerializerContext> contexts)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !JsonSerializer.IsReflectionEnabledByDefault)
        {
            lock (Gate)
            {
                var resolvers = IpcOptions(null).TypeInfoResolverChain;
                if (!resolvers.Contains(Default)) resolvers.Insert(0, Default);
            }
        }

        if (contexts.Count == 0) return;

        // PageContext requires the actual WebViewJSRuntime. Configure its options before
        // the first render freezes them, preserving the framework's JS reference converters.
        var descriptor = services.Last(item => item.ServiceType == typeof(IJSRuntime) && !item.IsKeyedService);
        var implementation = descriptor.ImplementationType
            ?? throw new InvalidOperationException("Razor JSON contexts require the Blazor WebView JS runtime.");
        var registered = contexts.ToArray();
        services.Remove(descriptor);
        services.AddScoped<IJSRuntime>(provider =>
        {
            var runtime = (JSRuntime)ActivatorUtilities.CreateInstance(provider, implementation);
            var resolvers = GetRuntimeOptions(runtime).TypeInfoResolverChain;
            for (var index = 0; index < registered.Length; index++)
                resolvers.Insert(index, registered[index]);
            return runtime;
        });
    }
}
