using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the common mobile clipboard policy before a native pasteboard is touched.</summary>
public sealed class MobileClipboardTests
{
    /// <summary>A sensitive-write grant cannot read, clear or write regular text.</summary>
    [Fact]
    public async Task SensitiveWriteRequiresItsOwnGrant()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var sensitive = new TestClipboard(MobileClipboardAccess.WriteSensitiveText);
        await Assert.ThrowsAsync<MobileClipboardDeniedException>(() => sensitive.ReadTextAsync(cancellation));
        await Assert.ThrowsAsync<MobileClipboardDeniedException>(() => sensitive.WriteTextAsync("plain", cancellation));
        await Assert.ThrowsAsync<MobileClipboardDeniedException>(() => sensitive.ClearAsync(cancellation));
        Assert.Equal(0, sensitive.Dispatches);

        await sensitive.WriteSensitiveTextAsync("秘密 🦊", cancellation);
        Assert.Equal(("秘密 🦊", true), sensitive.Value);

        var regular = new TestClipboard(MobileClipboardAccess.WriteText | MobileClipboardAccess.Clear);
        await Assert.ThrowsAsync<MobileClipboardDeniedException>(() => regular.WriteSensitiveTextAsync("secret", cancellation));
        await regular.WriteTextAsync("plain", cancellation);
        Assert.Equal(("plain", false), regular.Value);
        await regular.ClearAsync(cancellation);
        Assert.Null(regular.Value);
    }

    /// <summary>A canceled binding never performs the queued clipboard operation.</summary>
    [Fact]
    public async Task CancellationIsCheckedAtDispatch()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clipboard = new TestClipboard(MobileClipboardAccess.All) { BeforeUse = cancel.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clipboard.WriteTextAsync("canceled", cancel.Token));
        Assert.Null(clipboard.Value);
        Assert.Equal(1, clipboard.Dispatches);
    }

    /// <summary>A newly registered or cleared clipboard can report that no text is available.</summary>
    [Fact]
    public async Task ReadDistinguishesAbsentTextFromEmptyText()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var clipboard = new TestClipboard(MobileClipboardAccess.ReadText | MobileClipboardAccess.WriteText);
        Assert.Null(await clipboard.ReadTextAsync(cancellation));
        await clipboard.WriteTextAsync(string.Empty, cancellation);
        Assert.Equal(string.Empty, await clipboard.ReadTextAsync(cancellation));
    }

    private sealed class TestClipboard(MobileClipboardAccess access) : MobileClipboard(access)
    {
        internal (string Text, bool Sensitive)? Value { get; private set; }
        internal int Dispatches { get; private set; }
        internal Action? BeforeUse { get; init; }

        protected override Task<T> InvokeAsync<T>(Func<T> work)
        {
            Dispatches++;
            BeforeUse?.Invoke();
            return Task.FromResult(work());
        }

        protected override string? ReadText() => Value?.Text;
        protected override void WriteText(string text, bool sensitive) => Value = (text, sensitive);
        protected override void Clear() => Value = null;
    }
}
