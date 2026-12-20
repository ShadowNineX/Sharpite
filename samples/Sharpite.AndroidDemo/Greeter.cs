namespace Sharpite.MobileDemo;

/// <summary>Describes the demo's exported greeting service.</summary>
public interface IGreeter
{
    /// <summary>Greets a visitor using the name entered in the WebView.</summary>
    /// <param name="name">The visitor's name.</param>
    /// <returns>A greeting from C#.</returns>
    string Greet(string name);
}

/// <inheritdoc />
public sealed class Greeter : IGreeter
{
    /// <inheritdoc />
    public string Greet(string name) => $"Hello, {(string.IsNullOrWhiteSpace(name) ? "Sharpite" : name.Trim())}!";
}
