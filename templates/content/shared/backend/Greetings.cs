using Sharpite;

namespace StarterNamespace;

/// <summary>Functions exported to the page.</summary>
public static class Greetings
{
    /// <summary>Build a greeting for the supplied name.</summary>
    /// <param name="name">Name from the page.</param>
    /// <returns>A personalized greeting.</returns>
    [JsFunction]
    public static string Greet(string name) => $"Hello, {name}!";
}
