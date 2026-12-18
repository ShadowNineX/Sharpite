using Sharpite.Samples;

namespace Sharpite.RazorDemo;

internal sealed class CounterSmoke(TimeProvider clock, Action<string?> finish) : IDisposable
{
    private readonly SmokeTest smoke = new(clock, 15, finish);
    private bool clicked;

    internal void PageLoaded() => smoke.PageLoaded("the first Razor render");

    internal bool BeginClick() => smoke.Begin("the DOM click to reach C#");

    internal void Clicked()
    {
        clicked = smoke.WaitingFor("the updated count to appear in the DOM");
    }

    internal void Rendered(string? count)
    {
        if (!clicked) return;
        if (count == "Count: 1") smoke.Pass();
        else smoke.Fail("The DOM did not show Count: 1 after the click.");
    }

    internal void Fail(string message) => smoke.Fail(message);

    public void Dispose() => smoke.Dispose();
}
