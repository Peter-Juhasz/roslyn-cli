using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Reads documentation comments as plain text, following <c>inheritdoc</c>.
/// </summary>
internal static partial class DocumentationReader
{
	private const int MaxInheritanceDepth = 8;

	public static Documentation? Read(ISymbol symbol, CancellationToken cancellationToken) => Read(symbol, depth: 0, cancellationToken);

	private static Documentation? Read(ISymbol symbol, int depth, CancellationToken cancellationToken)
	{
		var xml = symbol.GetDocumentationCommentXml(expandIncludes: true, cancellationToken: cancellationToken);
		if (String.IsNullOrWhiteSpace(xml))
		{
			// members without documentation show the documentation of what they override or implement, like IDEs do
			return depth < MaxInheritanceDepth && symbol is not INamedTypeSymbol && GetInheritedFrom(symbol) is { } inherited ? Read(inherited, depth + 1, cancellationToken) : null;
		}

		XElement root;
		try
		{
			root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
		}
		catch (XmlException)
		{
			return null;
		}

		if (root.Element("inheritdoc") is not null && root.Element("summary") is null)
		{
			return depth < MaxInheritanceDepth && GetInheritedFrom(symbol) is { } inherited ? Read(inherited, depth + 1, cancellationToken) : null;
		}

		return new Documentation(
			Summary: Render(root.Element("summary")),
			TypeParameters: [.. root.Elements("typeparam").Select(static e => new NamedText(Name: (string?)e.Attribute("name") ?? "", Text: Render(e) ?? ""))],
			Parameters: [.. root.Elements("param").Select(static e => new NamedText(Name: (string?)e.Attribute("name") ?? "", Text: Render(e) ?? ""))],
			Returns: Render(root.Element("returns")) ?? Render(root.Element("value")),
			Remarks: Render(root.Element("remarks")),
			Exceptions: [.. root.Elements("exception").Select(static e => new NamedText(Name: FormatCref((string?)e.Attribute("cref")), Text: Render(e) ?? ""))]
		);
	}

	/// <summary>
	/// Finds the symbol whose documentation is inherited: the overridden member, the implemented interface member, or the base type.
	/// </summary>
	private static ISymbol? GetInheritedFrom(ISymbol symbol) => symbol switch
	{
		IMethodSymbol { OverriddenMethod: { } overridden } => overridden,
		IPropertySymbol { OverriddenProperty: { } overridden } => overridden,
		IEventSymbol { OverriddenEvent: { } overridden } => overridden,
		IMethodSymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => implemented,
		IPropertySymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => implemented,
		IEventSymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => implemented,
		INamedTypeSymbol { BaseType: { SpecialType: not SpecialType.System_Object } baseType } => baseType,
		INamedTypeSymbol { Interfaces: [var first, ..] } => first,
		{ ContainingType: { } type } => type.AllInterfaces
			.SelectMany(i => i.GetMembers(symbol.Name))
			.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), symbol)),
		_ => null,
	};

	private static string? Render(XElement? element)
	{
		if (element is null)
		{
			return null;
		}

		var builder = new StringBuilder();
		RenderNodes(element.Nodes(), builder);
		var text = Whitespace().Replace(builder.ToString(), " ").Trim();
		return text is "" ? null : text;
	}

	private static void RenderNodes(IEnumerable<XNode> nodes, StringBuilder builder)
	{
		foreach (var node in nodes)
		{
			switch (node)
			{
				case XText text:
					builder.Append(text.Value);
					break;

				case XElement { Name.LocalName: "see" or "seealso" } see when see.Attribute("cref") is { } cref:
					builder.Append(see.IsEmpty ? FormatCref(cref.Value) : see.Value);
					break;

				case XElement { Name.LocalName: "see" } see when see.Attribute("langword") is { } langword:
					builder.Append(langword.Value);
					break;

				case XElement { Name.LocalName: "see" or "seealso" } see when see.Attribute("href") is { } href:
					builder.Append(see.IsEmpty ? href.Value : $"{see.Value} ({href.Value})");
					break;

				case XElement { Name.LocalName: "paramref" or "typeparamref" } reference:
					builder.Append((string?)reference.Attribute("name"));
					break;

				case XElement { Name.LocalName: "c" or "code" } code:
					builder.Append('`').Append(code.Value.Trim()).Append('`');
					break;

				case XElement { Name.LocalName: "para" or "br" or "item" } block:
					builder.Append(' ');
					RenderNodes(block.Nodes(), builder);
					builder.Append(' ');
					break;

				case XElement other:
					RenderNodes(other.Nodes(), builder);
					break;
			}
		}
	}

	/// <summary>
	/// Formats a documentation comment ID reference like <c>T:System.Collections.Generic.List`1</c> as a name.
	/// </summary>
	private static string FormatCref(string? cref) => cref switch
	{
		null => "",
		[_, ':', .. var name] => name.Replace('{', '<').Replace('}', '>'),
		_ => cref,
	};

	[GeneratedRegex(@"\s+")]
	private static partial Regex Whitespace();
}
