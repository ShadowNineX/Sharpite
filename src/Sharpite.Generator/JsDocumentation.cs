using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Sharpite.Generator;

internal static class JsDocumentation
{
    internal static string Format(ExportedMethod export, string indent)
    {
        var xml = export.Method.GetDocumentationCommentXml();
        XElement? root = null;
        if (!string.IsNullOrWhiteSpace(xml))
        {
            try { root = XDocument.Parse(xml).Root; }
            catch (XmlException) { }
        }

        var lines = new List<string>();
        var summary = DocumentationText(root?.Element("summary"));
        if (summary.Length != 0) lines.Add(summary);
        foreach (var (parameter, name) in JavaScriptNames.ParameterNames(export.Parameters))
        {
            var element = root?.Elements("param").FirstOrDefault(p => (string?)p.Attribute("name") == parameter.Name);
            var description = DocumentationText(element);
            if (description.Length != 0) lines.Add($"@param {(parameter.IsOptional ? $"[{name}]" : name)} {description}");
        }
        var returns = DocumentationText(root?.Element("returns"));
        if (returns.Length != 0) lines.Add("@returns " + returns);
        foreach (var error in export.Errors) lines.Add($"@throws {{{error.Name}}}");
        if (lines.Count == 0) return "";
        return indent + "/**\n" + string.Concat(lines.Select(line => indent + " * " + line + "\n")) + indent + " */\n";
    }

    private static string DocumentationText(XElement? element)
    {
        if (element is null) return "";
        var text = new StringBuilder();
        void Append(XNode node)
        {
            if (node is XText value) text.Append(value.Value);
            else if (node is XElement child)
            {
                if (child.Name.LocalName is "see" or "seealso" or "paramref" or "typeparamref")
                {
                    var name = (string?)child.Attribute("langword") ?? (string?)child.Attribute("name") ??
                        (string?)child.Attribute("cref") ?? child.Value;
                    text.Append(name.Length > 2 && name[1] == ':' ? name[2..] : name);
                }
                else foreach (var nested in child.Nodes()) Append(nested);
            }
        }
        foreach (var node in element.Nodes()) Append(node);
        // Keep source comments inside JSDoc and prevent injected JSDoc directives.
        return string.Join(" ", text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace("*/", "* /", StringComparison.Ordinal)
            .Replace("@", "&#64;", StringComparison.Ordinal);
    }
}
