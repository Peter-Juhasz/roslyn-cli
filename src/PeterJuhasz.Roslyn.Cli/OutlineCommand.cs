using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PeterJuhasz.Roslyn.Cli;

internal static partial class OutlineCommand
{
	public static Command Create()
	{
		var pathsArgument = new Argument<string[]>("paths")
		{
			Description = "C# files, or directories to outline all C# files in (except bin and obj).",
			Arity = ArgumentArity.OneOrMore,
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("outline", "List the declarations of C# files with their line ranges: namespaces, types and members with signatures, without bodies. Fast, as it only parses the files and doesn't load the solution. Prints 'path:start-end: signature'; 'path:start' addresses the declared symbol in other commands.")
		{
			pathsArgument,
			formatOption,
		};

		command.SetAction((parseResult, cancellationToken) => CommandSupport.RunAsync(
			async ct =>
			{
				var entries = new List<OutlineEntry>();
				foreach (var file in ExpandPaths(parseResult.GetValue(pathsArgument)!))
				{
					var text = await File.ReadAllTextAsync(file, ct);
					var tree = CSharpSyntaxTree.ParseText(text, path: file, cancellationToken: ct);
					entries.AddRange(Outline(tree, CommandSupport.FormatPath(file), ct));
				}

				if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
				{
					CommandSupport.WriteJson<IReadOnlyList<OutlineEntry>>(entries, CliJsonContext.Output.IReadOnlyListOutlineEntry);
					return;
				}

				foreach (var entry in entries)
				{
					var range = entry.StartLine == entry.EndLine ? $"{entry.StartLine}" : $"{entry.StartLine}-{entry.EndLine}";
					Console.WriteLine($"{entry.Path}:{range}: {new string(' ', entry.Depth * 2)}{entry.Signature}");
				}
			},
			cancellationToken
		));

		return command;
	}

	private static IEnumerable<string> ExpandPaths(IEnumerable<string> paths)
	{
		foreach (var path in paths)
		{
			var fullPath = Path.GetFullPath(path);
			if (File.Exists(fullPath))
			{
				yield return fullPath;
				continue;
			}

			if (!Directory.Exists(fullPath))
			{
				throw new CliException($"'{path}' does not exist.");
			}

			var separator = Path.DirectorySeparatorChar;
			foreach (var file in Directory.EnumerateFiles(fullPath, "*.cs", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
			{
				var relative = Path.GetRelativePath(fullPath, file);
				if (relative.StartsWith($"bin{separator}", StringComparison.OrdinalIgnoreCase)
					|| relative.StartsWith($"obj{separator}", StringComparison.OrdinalIgnoreCase)
					|| relative.Contains($"{separator}bin{separator}", StringComparison.OrdinalIgnoreCase)
					|| relative.Contains($"{separator}obj{separator}", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				yield return file;
			}
		}
	}

	private static List<OutlineEntry> Outline(SyntaxTree tree, string path, CancellationToken cancellationToken)
	{
		var root = tree.GetCompilationUnitRoot(cancellationToken);
		var text = tree.GetText(cancellationToken);
		var entries = new List<OutlineEntry>();

		void Add(SyntaxNode node, int depth, string kind, string signature)
		{
			var span = CommandSupport.GetDeclarationSpan(node);
			entries.Add(new OutlineEntry(
				Path: path,
				StartLine: text.Lines.GetLineFromPosition(span.Start).LineNumber + 1,
				EndLine: text.Lines.GetLineFromPosition(span.End).LineNumber + 1,
				Depth: depth,
				Kind: kind,
				Signature: signature
			));
		}

		var statements = root.Members.OfType<GlobalStatementSyntax>().ToList();
		if (statements is [var firstStatement, ..])
		{
			var span = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(firstStatement.SpanStart, statements[^1].Span.End);
			entries.Add(new OutlineEntry(
				Path: path,
				StartLine: text.Lines.GetLineFromPosition(span.Start).LineNumber + 1,
				EndLine: text.Lines.GetLineFromPosition(span.End).LineNumber + 1,
				Depth: 0,
				Kind: "top-level statements",
				Signature: "top-level statements"
			));
		}

		void Walk(SyntaxNode parent, int depth)
		{
			foreach (var member in parent.ChildNodes().OfType<MemberDeclarationSyntax>())
			{
				switch (member)
				{
					case GlobalStatementSyntax or IncompleteMemberSyntax:
						break;

					case BaseNamespaceDeclarationSyntax @namespace:
						Add(@namespace, depth, "namespace", $"namespace {@namespace.Name}");
						Walk(@namespace, depth + 1);
						break;

					case BaseTypeDeclarationSyntax type:
						Add(type, depth, GetKind(type), Header(type));
						Walk(type, depth + 1);
						break;

					case EnumMemberDeclarationSyntax enumMember:
						Add(enumMember, depth, "enum member", Collapse(enumMember.EqualsValue is { } value ? $"{enumMember.Identifier.Text} {value}" : enumMember.Identifier.Text));
						break;

					case BaseFieldDeclarationSyntax field:
						Add(field, depth, field is EventFieldDeclarationSyntax ? "event" : "field", Collapse($"{String.Join(' ', field.Modifiers)} {(field is EventFieldDeclarationSyntax ? "event " : "")}{field.Declaration.Type} {String.Join(", ", field.Declaration.Variables.Select(static v => v.Identifier.Text))}".Trim()));
						break;

					case BasePropertyDeclarationSyntax property:
						Add(property, depth, GetKind(property), $"{Header(property)} {Accessors(property)}");
						break;

					default:
						Add(member, depth, GetKind(member), Header(member));
						break;
				}
			}
		}

		Walk(root, 0);
		return entries;
	}

	/// <summary>
	/// The declaration up to its body, initializer or accessors, without attributes.
	/// </summary>
	private static string Header(SyntaxNode node)
	{
		var builder = new StringBuilder();
		foreach (var child in node.ChildNodesAndTokens())
		{
			if (child.AsNode() is AttributeListSyntax)
			{
				continue;
			}

			if (child.AsNode() is BlockSyntax or ArrowExpressionClauseSyntax or AccessorListSyntax or EqualsValueClauseSyntax
				|| child.IsToken && (child.IsKind(SyntaxKind.OpenBraceToken) || child.IsKind(SyntaxKind.SemicolonToken)))
			{
				break;
			}

			// no space before parameter and type parameter lists, and after a finalizer's tilde
			var attached = child.AsNode() is ParameterListSyntax or BracketedParameterListSyntax or TypeParameterListSyntax
				|| builder is [.., '~'];
			if (builder.Length > 0 && !attached)
			{
				builder.Append(' ');
			}

			builder.Append(child.ToString());
		}

		return Collapse(builder.ToString());
	}

	private static string Accessors(BasePropertyDeclarationSyntax property) => property.AccessorList switch
	{
		{ } list => $"{{ {String.Join(' ', list.Accessors.Select(static a => String.Join(' ', a.Modifiers.Select(static m => m.Text).Append(a.Keyword.Text)) + ";"))} }}",
		null => "{ get; }",
	};

	private static string GetKind(MemberDeclarationSyntax member) => member switch
	{
		RecordDeclarationSyntax { ClassOrStructKeyword.Text: "struct" } => "record struct",
		RecordDeclarationSyntax => "record",
		ClassDeclarationSyntax => "class",
		StructDeclarationSyntax => "struct",
		InterfaceDeclarationSyntax => "interface",
		EnumDeclarationSyntax => "enum",
		DelegateDeclarationSyntax => "delegate",
		ConstructorDeclarationSyntax => "constructor",
		DestructorDeclarationSyntax => "finalizer",
		MethodDeclarationSyntax => "method",
		OperatorDeclarationSyntax => "operator",
		ConversionOperatorDeclarationSyntax => "conversion operator",
		IndexerDeclarationSyntax => "indexer",
		EventDeclarationSyntax => "event",
		PropertyDeclarationSyntax => "property",
		_ => member.Kind().ToString(),
	};

	private static string Collapse(string text) => ClosingParenthesis().Replace(OpeningParenthesis().Replace(Whitespace().Replace(text, " "), "$1"), "$1").Trim();

	[GeneratedRegex(@"\s+")]
	private static partial Regex Whitespace();

	[GeneratedRegex(@"([(\[]) ")]
	private static partial Regex OpeningParenthesis();

	[GeneratedRegex(@" ([)\]])")]
	private static partial Regex ClosingParenthesis();
}
