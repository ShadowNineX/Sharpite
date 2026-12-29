using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks section headings in managed menus and their native wire format.</summary>
public sealed class MenuSectionHeaderTests
{
    /// <summary>A heading retains a disabled slot while later commands keep their indexes.</summary>
    [Fact]
    public void SectionHeadersPreserveNestedCommandIndexes()
    {
        int invoked = 0;
        var menu = new MenuBuilder().Submenu("Tools", submenu => submenu
            .SectionHeader("Editing").Id("editing")
            .Item("Run", "Ctrl+R", () => invoked++));

        Assert.Equal("0\t2\t0\t\tTools\n1\t16\t0\t\tEditing\n1\t0\t2\tR\tRun", menu.SerializeLabels(false));
        Assert.Equal("0\t2\t0\t\tTools\n1\t48\t0\t\tEditing\n1\t0\t2\tR\tRun", menu.SerializeLabels(true));
        Assert.Throws<InvalidOperationException>(() => menu.Updated("editing", null, true, null));
        Assert.Throws<InvalidOperationException>(() => menu.Updated("editing", null, null, true));

        var renamed = menu.Updated("editing", "Format", null, null);
        Assert.Contains("1\t48\t0\t\tFormat", renamed.SerializeLabels(true));
        renamed.Click(1, null!);
        Assert.Equal(0, invoked);
        renamed.Click(2, null!);
        Assert.Equal(1, invoked);
    }

    /// <summary>Context headers use the same wire format and can coexist with legacy nodes.</summary>
    [Fact]
    public void ContextHeadersDoNotChangeLegacyItems()
    {
        using var rows = JsonDocument.Parse("""
            [
              {"sectionHeader":true,"label":"Editing"},
              {"label":"Run","id":"run","sectionHeader":false},
              {"separator":true},
              {"label":"Legacy","id":"legacy"}
            ]
            """);
        var invoked = new List<string>();
        var menu = MenuBuilder.FromJson(rows.RootElement, invoked.Add);
        Assert.Equal("0\t16\t0\t\tEditing\n0\t0\t0\t\tRun\n0\t1\t0\t\t-\n0\t0\t0\t\tLegacy",
            menu.SerializeLabels(false));
        Assert.StartsWith("0\t48\t0\t\tEditing\n", menu.SerializeLabels(true));
        menu.Click(0, null!);
        menu.Click(1, null!);
        menu.Click(2, null!);
        menu.Click(3, null!);
        Assert.Equal(["run", "legacy"], invoked);
    }

    /// <summary>A section heading rejects command options even when the value is false or null.</summary>
    [Theory]
    [InlineData("id", "null")]
    [InlineData("children", "[]")]
    [InlineData("checked", "false")]
    [InlineData("accelerator", "\"Ctrl+R\"")]
    [InlineData("separator", "false")]
    [InlineData("disabled", "false")]
    public void ContextHeadersRejectCommandProperties(string property, string value)
    {
        using var rows = JsonDocument.Parse($$"""[{"sectionHeader":true,"label":"Editing","{{property}}":{{value}}}]""");
        Assert.Throws<ArgumentException>(() => MenuBuilder.FromJson(rows.RootElement, _ => { }));
    }
}
