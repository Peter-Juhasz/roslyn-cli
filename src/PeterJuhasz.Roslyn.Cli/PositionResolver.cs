using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// A position in a source file, with a 1-based line, and an optional 1-based column or identifier name on that line.
/// </summary>
internal sealed partial record SourcePosition(string Path, int Line, int? Column, string? Name)
{
	/// <summary>
	/// Parses <c>path:line</c>, <c>path:line:column</c>, <c>path:line:name</c> and the compiler style <c>path(line,column)</c>.
	/// </summary>
	public static bool TryParse(string text, [NotNullWhen(true)] out SourcePosition? position)
	{
		var match = ColonPattern().Match(text.Trim()) is { Success: true } colon ? colon : ParenthesesPattern().Match(text.Trim());
		if (!match.Success || !Int32.TryParse(match.Groups["line"].ValueSpan, CultureInfo.InvariantCulture, out var line))
		{
			position = null;
			return false;
		}

		var target = match.Groups["target"];
		position = new SourcePosition(
			Path: match.Groups["path"].Value,
			Line: line,
			Column: target.Success && Int32.TryParse(target.ValueSpan, CultureInfo.InvariantCulture, out var column) ? column : null,
			Name: target.Success && !Char.IsAsciiDigit(target.Value[0]) ? target.Value.TrimStart('@') : null
		);
		return true;
	}

	public override string ToString() => (Column, Name) switch
	{
		({ } column, _) => $"{Path}:{Line}:{column}",
		(_, { } name) => $"{Path}:{Line}:{name}",
		_ => $"{Path}:{Line}",
	};

	[GeneratedRegex(@"^(?<path>.+?):(?<line>\d+)(?::(?<target>\d+|@?[\p{L}_][\p{L}\p{Nd}_]*))?$")]
	private static partial Regex ColonPattern();

	[GeneratedRegex(@"^(?<path>.+?)\((?<line>\d+)(?:,(?<target>\d+))?\)$")]
	private static partial Regex ParenthesesPattern();
}

/// <summary>
/// The token at a source position, and the symbol it declares or references.
/// </summary>
internal sealed record PositionMatch(Document Document, SemanticModel Model, SyntaxToken Token, ISymbol? Symbol);

/// <summary>
/// Resolves source positions to documents, tokens and symbols.
/// </summary>
internal static class PositionResolver
{
	/// <summary>
	/// Finds the document of a source file in the solution.
	/// </summary>
	public static Document GetDocument(Solution solution, string path)
	{
		var fullPath = Path.GetFullPath(path, Environment.CurrentDirectory);
		if (!File.Exists(fullPath))
		{
			throw new CliException($"File '{path}' does not exist.");
		}

		var documentId = solution.GetDocumentIdsWithFilePath(fullPath).FirstOrDefault()
			?? solution.Projects.SelectMany(static p => p.Documents).FirstOrDefault(d => String.Equals(d.FilePath, fullPath, StringComparison.OrdinalIgnoreCase))?.Id
			?? throw new CliException($"File '{path}' is not part of the loaded solution or project.");

		return solution.GetDocument(documentId)!;
	}

	/// <summary>
	/// Gets the absolute offset of a position: its column, or the first non-whitespace character of its line.
	/// </summary>
	public static async Task<(Document Document, int Offset)> GetOffsetAsync(Solution solution, SourcePosition position, CancellationToken cancellationToken)
	{
		var document = GetDocument(solution, position.Path);
		var text = await document.GetTextAsync(cancellationToken);
		var line = GetLine(text, position);

		if (position.Column is { } column)
		{
			return (document, GetColumnOffset(line, column, position));
		}

		var lineText = line.ToString();
		return (document, line.Start + (lineText.Length - lineText.TrimStart().Length));
	}

	/// <summary>
	/// Resolves the token and symbol at a position.
	/// </summary>
	/// <param name="requireSymbol">Whether to throw when there is no symbol at the position.</param>
	public static async Task<PositionMatch> ResolveAsync(Solution solution, SourcePosition position, bool requireSymbol, CancellationToken cancellationToken)
	{
		var document = GetDocument(solution, position.Path);
		var text = await document.GetTextAsync(cancellationToken);
		var line = GetLine(text, position);
		var root = await document.GetSyntaxRootAsync(cancellationToken) ?? throw new CliException($"File '{position.Path}' has no syntax tree.");
		var model = await document.GetSemanticModelAsync(cancellationToken) ?? throw new CliException($"File '{position.Path}' has no semantic model.");
		var lineTokens = root.DescendantTokens(line.Span).Where(t => line.Span.Contains(t.SpanStart)).ToList();

		if (position.Column is { } column)
		{
			var offset = GetColumnOffset(line, column, position);
			var token = root.FindToken(offset);
			if (!IsNameToken(token) && offset > line.Start && root.FindToken(offset - 1) is var previous && IsNameToken(previous))
			{
				token = previous;
			}

			var symbol = await GetSymbolAsync(document, model, token, cancellationToken);
			if (symbol is null && requireSymbol)
			{
				throw new CliException($"No symbol at {position} ('{token.Text}').");
			}

			return new PositionMatch(Document: document, Model: model, Token: token, Symbol: symbol);
		}

		if (position.Name is { } name)
		{
			var token = lineTokens.FirstOrDefault(t => IsNameToken(t) && (t.ValueText == name || t.Text == name));
			if (token == default)
			{
				throw new CliException($"No identifier '{name}' on {position.Path}:{position.Line}. Identifiers on that line: {String.Join(", ", lineTokens.Where(IsNameToken).Select(static t => t.Text).Distinct())}");
			}

			var symbol = await GetSymbolAsync(document, model, token, cancellationToken);
			if (symbol is null && requireSymbol)
			{
				throw new CliException($"No symbol at {position}.");
			}

			return new PositionMatch(Document: document, Model: model, Token: token, Symbol: symbol);
		}

		// no column: the member declared on the line, then any other symbol declared on it, or the only symbol used on it
		var members = FindDeclarations(root, text, line);
		if (members is not [])
		{
			var symbols = members
				.Select(m => (m.Name, Symbol: model.GetDeclaredSymbol(m.Node, cancellationToken)))
				.Where(static m => m.Symbol is not null)
				.Select(static m => (Token: m.Name, Symbol: Normalize(m.Symbol!)))
				.ToList();

			return symbols switch
			{
				[var member] => new PositionMatch(Document: document, Model: model, Token: member.Token, Symbol: member.Symbol),
				[] => throw new CliException($"No symbol found on {position}."),
				_ => throw Ambiguous(position, text, symbols),
			};
		}

		var candidates = new List<(SyntaxToken Token, ISymbol Symbol, bool IsDeclaration)>();
		foreach (var token in lineTokens.Where(static t => t.IsKind(SyntaxKind.IdentifierToken)))
		{
			if (await GetSymbolAsync(document, model, token, cancellationToken) is { } symbol)
			{
				var isDeclaration = token.Parent is { } parent && model.GetDeclaredSymbol(parent, cancellationToken) is { } declared && SymbolEqualityComparer.Default.Equals(Normalize(declared), symbol);
				candidates.Add((token, symbol, isDeclaration));
			}
		}

		var declarations = candidates.Where(static c => c.IsDeclaration).DistinctBy(static c => c.Symbol, SymbolEqualityComparer.Default).ToList();
		var distinct = candidates.DistinctBy(static c => c.Symbol, SymbolEqualityComparer.Default).ToList();
		var chosen = (declarations, distinct) switch
		{
			([var declaration], _) => declaration,
			(_, [var single]) => single,
			(_, []) => throw new CliException($"No symbol found on {position}."),
			_ => throw Ambiguous(position, text, distinct.Select(static c => (c.Token, c.Symbol))),
		};

		return new PositionMatch(Document: document, Model: model, Token: chosen.Token, Symbol: chosen.Symbol);
	}

	private static CliException Ambiguous(SourcePosition position, SourceText text, IEnumerable<(SyntaxToken Token, ISymbol Symbol)> candidates)
	{
		var lines = candidates.Select(c =>
		{
			var start = text.Lines.GetLinePosition(c.Token.SpanStart);
			return $"  {position.Path}:{start.Line + 1}:{start.Character + 1}  {c.Symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}";
		});

		return new($"Multiple symbols on {position}, add a column or name, like:{Environment.NewLine}{String.Join(Environment.NewLine, lines)}");
	}

	/// <summary>
	/// Finds the outermost declarations with a line between their start, including documentation comment and attributes, and their name.
	/// </summary>
	private static List<(SyntaxNode Node, SyntaxToken Name)> FindDeclarations(SyntaxNode root, SourceText text, TextLine line)
	{
		var declarations = root.DescendantNodes(line.Span)
			.SelectMany(static n => GetDeclaredNames(n).Select(d => (Declaration: n, d.Node, d.Name)))
			.Where(d => text.Lines.GetLineFromPosition(CommandSupport.GetDeclarationSpan(d.Declaration).Start).LineNumber <= line.LineNumber
				&& line.LineNumber <= text.Lines.GetLineFromPosition(d.Name.SpanStart).LineNumber)
			.ToList();

		return [.. declarations
			.Where(d => !declarations.Any(o => o.Declaration != d.Declaration && o.Declaration.Span.Contains(d.Declaration.Span)))
			.Select(static d => (d.Node, d.Name))];
	}

	/// <summary>
	/// Gets the nodes which declare the symbols of a declaration, and the tokens which name them. Fields and events can declare more than one.
	/// </summary>
	private static IEnumerable<(SyntaxNode Node, SyntaxToken Name)> GetDeclaredNames(SyntaxNode node) => node switch
	{
		BaseNamespaceDeclarationSyntax @namespace => [(node, @namespace.NamespaceKeyword)],
		ExtensionBlockDeclarationSyntax extension => [(node, extension.Keyword)],
		BaseTypeDeclarationSyntax type => [(node, type.Identifier)],
		DelegateDeclarationSyntax @delegate => [(node, @delegate.Identifier)],
		EnumMemberDeclarationSyntax enumMember => [(node, enumMember.Identifier)],
		BaseFieldDeclarationSyntax field => field.Declaration.Variables.Select(static v => ((SyntaxNode)v, v.Identifier)),
		MethodDeclarationSyntax method => [(node, method.Identifier)],
		LocalFunctionStatementSyntax function => [(node, function.Identifier)],
		ConstructorDeclarationSyntax constructor => [(node, constructor.Identifier)],
		DestructorDeclarationSyntax finalizer => [(node, finalizer.Identifier)],
		OperatorDeclarationSyntax @operator => [(node, @operator.OperatorToken)],
		ConversionOperatorDeclarationSyntax conversion => [(node, conversion.OperatorKeyword)],
		PropertyDeclarationSyntax property => [(node, property.Identifier)],
		IndexerDeclarationSyntax indexer => [(node, indexer.ThisKeyword)],
		EventDeclarationSyntax @event => [(node, @event.Identifier)],
		_ => [],
	};

	/// <summary>
	/// Maps reduced extension methods and constructed generics to their definitions.
	/// </summary>
	public static ISymbol Normalize(ISymbol symbol) => symbol switch
	{
		IMethodSymbol { ReducedFrom: { } reducedFrom } => reducedFrom.OriginalDefinition,
		_ => symbol.OriginalDefinition,
	};

	private static async Task<ISymbol?> GetSymbolAsync(Document document, SemanticModel model, SyntaxToken token, CancellationToken cancellationToken) =>
		await SymbolFinder.FindSymbolAtPositionAsync(model, token.SpanStart, document.Project.Solution.Workspace, cancellationToken) is { } symbol ? Normalize(symbol) : null;

	private static bool IsNameToken(SyntaxToken token) =>
		token.IsKind(SyntaxKind.IdentifierToken)
		|| token.IsKind(SyntaxKind.ThisKeyword)
		|| token.IsKind(SyntaxKind.BaseKeyword)
		|| SyntaxFacts.IsPredefinedType(token.Kind());

	private static TextLine GetLine(SourceText text, SourcePosition position) => position.Line switch
	{
		< 1 => throw new CliException($"Line {position.Line} is out of range, lines start at 1."),
		var line when line > text.Lines.Count => throw new CliException($"Line {line} is out of range, '{position.Path}' has {text.Lines.Count} line(s)."),
		var line => text.Lines[line - 1],
	};

	private static int GetColumnOffset(TextLine line, int column, SourcePosition position) => column switch
	{
		< 1 => throw new CliException($"Column {column} is out of range, columns start at 1."),
		_ when column > line.Span.Length + 1 => throw new CliException($"Column {column} is out of range, line {position.Line} has {line.Span.Length} character(s)."),
		_ => line.Start + column - 1,
	};
}
