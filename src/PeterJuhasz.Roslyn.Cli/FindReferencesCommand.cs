using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace PeterJuhasz.Roslyn.Cli;

internal static class FindReferencesCommand
{
	private const string Declaration = "declaration";

	private const string Read = "read";

	private const string Write = "write";

	private const string ReadWrite = "readwrite";

	private const string Implicit = "implicit";

	private const string Reference = "reference";

	public static Command Create()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument("All overloads match when a name has no parameter list.");
		var projectOption = CommandSupport.CreateProjectOption();
		var includeDeclarationsOption = new Option<bool>("--include-declarations")
		{
			Description = "Also list the declarations of the symbol.",
		};
		var accessOption = new Option<string?>("--access")
		{
			Description = "Only list references which read or write the value of a field, property, local or parameter.",
		};
		accessOption.AcceptOnlyFromAmong(Read, Write);
		var noImplicitOption = new Option<bool>("--no-implicit")
		{
			Description = "Leave out implicit references, which don't spell out the name of the symbol, like 'foreach' calling GetEnumerator, deconstruction, or collection initializers calling Add.",
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("find-references", "Find all references of a symbol. Prints 'path:line: text' for each line with a reference, tagged with [write], [readwrite], [implicit] or [declaration] where it applies.")
		{
			symbolArgument,
			projectOption,
			includeDeclarationsOption,
			accessOption,
			noImplicitOption,
			formatOption,
		};
		command.Aliases.Add("refs");

		command.SetSolutionAction(projectOption, (parseResult, solution, cancellationToken) => ExecuteAsync(
			solution: solution,
			name: parseResult.GetValue(symbolArgument)!,
			includeDeclarations: parseResult.GetValue(includeDeclarationsOption),
			access: parseResult.GetValue(accessOption),
			includeImplicit: !parseResult.GetValue(noImplicitOption),
			format: parseResult.GetValue(formatOption)!,
			cancellationToken: cancellationToken
		));

		return command;
	}

	private static async Task ExecuteAsync(Solution solution, string name, bool includeDeclarations, string? access, bool includeImplicit, string format, CancellationToken cancellationToken)
	{
		var symbols = await SymbolResolver.ResolveAsync(solution, name, cancellationToken);
		if (symbols is [])
		{
			throw new CliException($"Symbol '{name}' not found.");
		}

		if (access is not null && !symbols.All(IsValue))
		{
			throw new CliException("--access applies to fields, properties, events, locals and parameters only.");
		}

		var lines = new List<SourceLine>();
		foreach (var symbol in symbols)
		{
			foreach (var referenced in await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken))
			{
				var isValue = IsValue(referenced.Definition);
				if (includeDeclarations && access is null)
				{
					foreach (var location in referenced.Definition.Locations.Where(l => CommandSupport.IsEditableSource(l, solution)))
					{
						lines.Add(await CommandSupport.CreateSourceLineAsync(location, Declaration, cancellationToken));
					}
				}

				// source generated documents are not editable
				foreach (var reference in referenced.Locations.Where(static r => r.Document is not SourceGeneratedDocument))
				{
					var kind = Classify(reference, isValue, cancellationToken);
					if (kind is Implicit && !includeImplicit || !MatchesAccess(kind, access))
					{
						continue;
					}

					lines.Add(await CommandSupport.CreateSourceLineAsync(reference.Location, kind, cancellationToken));
				}
			}
		}

		// linked files and multi-targeted projects report the same location more than once
		List<SourceLine> references = [.. lines
			.DistinctBy(static l => (l.Path, l.Line, l.Column))
			.OrderBy(static l => l.Path, StringComparer.OrdinalIgnoreCase)
			.ThenBy(static l => l.Line)
			.ThenBy(static l => l.Column)];

		var descriptions = symbols.Select(CommandSupport.Describe).ToList();

		if (format is CommandSupport.JsonFormat)
		{
			CommandSupport.WriteJson(new FindReferencesResult(Symbols: descriptions, References: references), CliJsonContext.Output.FindReferencesResult);
			return;
		}

		// one line per source line, tagged with the most notable kind of reference on it
		foreach (var group in references.GroupBy(static l => (l.Path, l.Line)))
		{
			var line = group.MinBy(static l => Priority(l.Kind))!;
			Console.WriteLine(CommandSupport.FormatLine(line, line.Kind is Read or Reference ? null : line.Kind));
		}

		var fileCount = references.Select(static l => l.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
		Console.Error.WriteLine($"{references.Count} result(s) in {fileCount} file(s) for {String.Join(", ", descriptions.Select(static d => d.DocumentationId ?? d.Name))}");
	}

	private static string Classify(ReferenceLocation reference, bool isValue, CancellationToken cancellationToken) => reference switch
	{
		{ IsImplicit: true } => Implicit,
		_ when !isValue => Reference,
		_ => GetValueAccess(reference.Location, cancellationToken),
	};

	/// <summary>
	/// Classifies how a reference to a value accesses it: assignments write, compound assignments, increments, decrements and 'ref' arguments read and write, 'out' arguments write.
	/// </summary>
	private static string GetValueAccess(Location location, CancellationToken cancellationToken)
	{
		var node = location.SourceTree!.GetRoot(cancellationToken).FindNode(location.SourceSpan, getInnermostNodeForTie: true);
		while (node.Parent is MemberAccessExpressionSyntax access && access.Name == node || node.Parent is MemberBindingExpressionSyntax or ConditionalAccessExpressionSyntax)
		{
			node = node.Parent;
		}

		// deconstruction into a tuple: (a, b) = ...
		while (node.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax tuple } && tuple.Parent is AssignmentExpressionSyntax or ArgumentSyntax)
		{
			node = tuple;
		}

		return node.Parent switch
		{
			AssignmentExpressionSyntax assignment when assignment.Left == node => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ? Write : ReadWrite,
			PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.PreIncrementExpression) || unary.IsKind(SyntaxKind.PreDecrementExpression) => ReadWrite,
			PostfixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.PostIncrementExpression) || unary.IsKind(SyntaxKind.PostDecrementExpression) => ReadWrite,
			ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => Write,
			ArgumentSyntax argument when argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) => ReadWrite,
			_ => Read,
		};
	}

	private static bool IsValue(ISymbol symbol) => symbol is IFieldSymbol or IPropertySymbol or ILocalSymbol or IParameterSymbol or IEventSymbol;

	private static bool MatchesAccess(string kind, string? access) => (access, kind) switch
	{
		(null, _) => true,
		(Read, Read or ReadWrite) => true,
		(Write, Write or ReadWrite) => true,
		_ => false,
	};

	private static int Priority(string kind) => kind switch
	{
		Declaration => 0,
		ReadWrite => 1,
		Write => 2,
		Read or Reference => 3,
		_ => 4,
	};
}
