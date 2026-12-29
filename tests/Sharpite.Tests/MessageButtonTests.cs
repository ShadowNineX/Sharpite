using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32.UI.Controls;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the reusable options and native message-button result mapping.</summary>
public sealed class MessageButtonTests
{
    /// <summary>A native button set defines the logical roles visible in the dialog.</summary>
    [Theory]
    [InlineData(DialogMessageButtons.Ok, new[] { DialogMessageResult.Ok })]
    [InlineData(DialogMessageButtons.OkCancel, new[] { DialogMessageResult.Ok, DialogMessageResult.Cancel })]
    [InlineData(DialogMessageButtons.YesNo, new[] { DialogMessageResult.Yes, DialogMessageResult.No })]
    [InlineData(DialogMessageButtons.YesNoCancel, new[] { DialogMessageResult.Yes, DialogMessageResult.No, DialogMessageResult.Cancel })]
    public void ButtonSetDefinesItsOrderedRoles(DialogMessageButtons buttons, DialogMessageResult[] expected)
    {
        var request = new DialogMessageOptions { Buttons = buttons }.Prepare("Title", "Message");
        Assert.Equal(expected, request.Roles);
        Assert.Null(request.Captions);
    }

    /// <summary>Custom text is copied in logical order before showing the dialog.</summary>
    [Fact]
    public void CaptionsAreSnapshotInButtonOrder()
    {
        var labels = new Dictionary<DialogMessageResult, string>
        {
            [DialogMessageResult.Cancel] = "Cancel action",
            [DialogMessageResult.Ok] = "Keep & apply",
        };
        var request = new DialogMessageOptions { Buttons = DialogMessageButtons.OkCancel, ButtonCaptions = labels }
            .Prepare("Title", "Message");
        labels[DialogMessageResult.Ok] = "Changed after dispatch";
        Assert.Equal(new[] { "Keep & apply", "Cancel action" }, request.Captions);
    }

    /// <summary>Custom captions must match exactly the selected button set.</summary>
    [Fact]
    public void MissingAndExtraRolesAreRejected()
    {
        var options = new DialogMessageOptions
        {
            Buttons = DialogMessageButtons.OkCancel,
            ButtonCaptions = new Dictionary<DialogMessageResult, string> { [DialogMessageResult.Ok] = "Accept" },
        };
        Assert.Throws<ArgumentException>(() => options.Prepare("Title", "Message"));
        var incorrectSet = options with
        {
            ButtonCaptions = new Dictionary<DialogMessageResult, string>
            {
                [DialogMessageResult.Yes] = "Wrong role",
                [DialogMessageResult.Cancel] = "Cancel",
            },
        };
        Assert.Throws<ArgumentException>(() => incorrectSet.Prepare("Title", "Message"));
    }

    /// <summary>Custom captions use bounded, single-line native text.</summary>
    [Theory]
    [InlineData(" ")]
    [InlineData("Two\nlines")]
    [InlineData("Two\u2028lines")]
    [InlineData("Contains\0NUL")]
    public void InvalidCaptionTextIsRejected(string caption)
    {
        var options = new DialogMessageOptions
        {
            ButtonCaptions = new Dictionary<DialogMessageResult, string> { [DialogMessageResult.Ok] = caption },
        };
        Assert.Throws<ArgumentException>(() => options.Prepare("Title", "Message"));
    }

    /// <summary>Button IDs are interpreted by role rather than their localized captions.</summary>
    [Fact]
    [SupportedOSPlatform("windows6.0.6000")]
    public void WindowsResultsRespectTheActiveSetAndTreatDismissalAsCancel()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        var stock = new DialogMessageOptions { Buttons = DialogMessageButtons.YesNo }.Prepare("Title", "Message");
        Assert.Equal(DialogMessageResult.Cancel, WindowsDialogs.ReadMessageButton(stock, 2));
        Assert.Equal(DialogMessageResult.Yes, WindowsDialogs.ReadMessageButton(stock, 6));
        Assert.Equal(DialogMessageResult.No, WindowsDialogs.ReadMessageButton(stock, 7));
        Assert.Throws<InvalidOperationException>(() => WindowsDialogs.ReadMessageButton(stock, 1));

        var custom = new DialogMessageOptions
        {
            Buttons = DialogMessageButtons.YesNoCancel,
            ButtonCaptions = new Dictionary<DialogMessageResult, string>
            {
                [DialogMessageResult.Yes] = "Save",
                [DialogMessageResult.No] = "Discard",
                [DialogMessageResult.Cancel] = "Back",
            },
        }.Prepare("Title", "Message");
        int first = WindowsDialogs.FirstCustomMessageButton;
        Assert.Equal(DialogMessageResult.Yes, WindowsDialogs.ReadMessageButton(custom, first));
        Assert.Equal(DialogMessageResult.No, WindowsDialogs.ReadMessageButton(custom, first + 1));
        Assert.Equal(DialogMessageResult.Cancel, WindowsDialogs.ReadMessageButton(custom, first + 2));
        Assert.Equal(DialogMessageResult.Cancel, WindowsDialogs.ReadMessageButton(custom, 2));
        Assert.Throws<InvalidOperationException>(() => WindowsDialogs.ReadMessageButton(custom, 6));
    }

    /// <summary>Win32 TaskDialog requires byte packing on every Windows architecture.</summary>
    [Fact]
    public void NativeTaskDialogLayoutsUseWindowsSdkPacking()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(4 + IntPtr.Size, Marshal.SizeOf<TASKDIALOG_BUTTON>());
        Assert.Equal(32 + 16 * IntPtr.Size, Marshal.SizeOf<TASKDIALOGCONFIG>());
    }
}
