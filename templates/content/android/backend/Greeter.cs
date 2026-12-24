// Template uses global types to avoid unsanitized project names becoming namespaces.
public interface IGreeter // sonda-ignore: cs/type-outside-namespace
{
    string Greet(string name);
}

public sealed class Greeter : IGreeter
{
    public string Greet(string name) =>
        $"Hello, {(string.IsNullOrWhiteSpace(name) ? "Sharpite" : name.Trim())}!";
}
