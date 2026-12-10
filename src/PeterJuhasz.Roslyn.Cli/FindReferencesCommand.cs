using System.CommandLine;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;

namespace PeterJuhasz.Roslyn.Cli;

internal static class FindReferencesCommand
{
	public static Command Create()
	{
		var symbolArgument = new Argument<string>("symbol")
		{
			Description = "Fully qualified name of the symbol, like 'N.C', 'N.C.M', 'N.C<T>.M(int, string)', 'N.C.C' for constructors, 'N.C.this[int]' for indexers, or a documentation comment ID like 'M:N.C.M(System.Int32)'. All overloads match when no parameter list is given.",
		};
		var projectOption = CommandSupport.CreateProjectOption();
		var includeDeclarationsOption = new Option<bool>("--include-declarations")
		{
			Description = "Also list the declarations of the symbol.",
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("find-references", "Find all references of a symbol. Prints 'path:line: text' for each line containing a reference.")
		{
			symbolArgument,
			projectOption,
			includeDeclarationsOption,
			formatOption,
		};
		command.Aliases.Add("refs");

		command.SetAction((parseResult, cancellationToken) => CommandSupport.RunAsync(
			ct => ExecuteAsync(
				name: parseResult.GetValue(symbolArgument)!,
				projectPath: parseResult.GetValue(projectOption),
				includeDeclarations: parseResult.GetValue(includeDeclarationsOption),
				format: parseResult.GetValue(formatOption)!,
				cancellationToken: ct
			),
			cancellationToken
		));

		return command;
	}

	private static async Task ExecuteAsync(string name, string? projectPath, bool includeDeclarations, string format, CancellationToken cancellationToken)
	{
		using var workspace = MSBuildWorkspace.Create();
		var solution = await CommandSupport.LoadSolutionAsync(workspace, projectPath, cancellationToken);

		var symbols = await SymbolResolver.ResolveAsync(solution, name, cancellationToken);
		if (symbols is [])
		{
			throw new CliException($"Symbol '{name}' not found.");
		}

		var lines = new List<SourceLine>();
		foreach (var symbol in symbols)
		{
			foreach (var referenced in await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken))
			{
				if (includeDeclarations)
				{
					// source generated documents are not part of the solution, and are not editable
					foreach (var location in referenced.Definition.Locations.Where(l => l.IsInSource && solution.GetDocument(l.SourceTree) is not null))
					{
						lines.Add(await CreateSourceLineAsync(location, "declaration", cancellationToken));
					}
				}

				foreach (var reference in referenced.Locations.Where(static r => !r.IsImplicit && r.Document is not SourceGeneratedDocument))
				{
					lines.Add(await CreateSourceLineAsync(reference.Location, "reference", cancellationToken));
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
			Console.WriteLine(JsonSerializer.Serialize(new FindReferencesResult(Symbols: descriptions, References: references), CliJsonContext.Output.FindReferencesResult));
			return;
		}

		foreach (var line in references.DistinctBy(static l => (l.Path, l.Line)))
		{
			Console.WriteLine($"{line.Path}:{line.Line}: {line.Text}");
		}

		var fileCount = references.Select(static l => l.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
		Console.Error.WriteLine($"{references.Count} result(s) in {fileCount} file(s) for {String.Join(", ", descriptions.Select(static d => d.DocumentationId ?? d.Name))}");
	}

	private static async Task<SourceLine> CreateSourceLineAsync(Location location, string kind, CancellationToken cancellationToken)
	{
		var tree = location.SourceTree!;
		var text = await tree.GetTextAsync(cancellationToken);
		var position = text.Lines.GetLinePosition(location.SourceSpan.Start);

		return new SourceLine(
			Path: CommandSupport.FormatPath(tree.FilePath),
			Line: position.Line + 1,
			Column: position.Character + 1,
			Text: text.Lines[position.Line].ToString(),
			Kind: kind
		);
	}
}
