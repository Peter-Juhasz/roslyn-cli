using System.CommandLine;
using System.Text;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace PeterJuhasz.Roslyn.Cli;

internal static class RenameCommand
{
	public static Command Create()
	{
		var symbolArgument = new Argument<string>("symbol")
		{
			Description = "Fully qualified name of the symbol, like 'N.C', 'N.C.M', 'N.C<T>.M(int, string)', or a documentation comment ID like 'M:N.C.M(System.Int32)'. Must identify a single symbol declared in source.",
		};
		var newNameArgument = new Argument<string>("new-name")
		{
			Description = "The new name of the symbol.",
		};
		var projectOption = CommandSupport.CreateProjectOption();
		var overloadsOption = new Option<bool>("--include-overloads")
		{
			Description = "Rename all overloads of a method.",
		};
		var commentsOption = new Option<bool>("--in-comments")
		{
			Description = "Also rename occurrences in comments.",
		};
		var stringsOption = new Option<bool>("--in-strings")
		{
			Description = "Also rename occurrences in string literals.",
		};
		var fileOption = new Option<bool>("--rename-file")
		{
			Description = "Rename the file of a type, when the file name matches the type name.",
		};
		var dryRunOption = new Option<bool>("--dry-run")
		{
			Description = "Print the changes without writing them to disk.",
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("rename", "Rename a symbol and update all of its references. Prints 'path:line: text' for each changed line.")
		{
			symbolArgument,
			newNameArgument,
			projectOption,
			overloadsOption,
			commentsOption,
			stringsOption,
			fileOption,
			dryRunOption,
			formatOption,
		};

		command.SetAction((parseResult, cancellationToken) => CommandSupport.RunAsync(
			ct => ExecuteAsync(
				name: parseResult.GetValue(symbolArgument)!,
				newName: parseResult.GetValue(newNameArgument)!,
				projectPath: parseResult.GetValue(projectOption),
				options: new SymbolRenameOptions(
					RenameOverloads: parseResult.GetValue(overloadsOption),
					RenameInStrings: parseResult.GetValue(stringsOption),
					RenameInComments: parseResult.GetValue(commentsOption),
					RenameFile: parseResult.GetValue(fileOption)
				),
				dryRun: parseResult.GetValue(dryRunOption),
				format: parseResult.GetValue(formatOption)!,
				cancellationToken: ct
			),
			cancellationToken
		));

		return command;
	}

	private static async Task ExecuteAsync(string name, string newName, string? projectPath, SymbolRenameOptions options, bool dryRun, string format, CancellationToken cancellationToken)
	{
		var identifier = newName.StartsWith('@') ? newName[1..] : newName;
		if (!SyntaxFacts.IsValidIdentifier(identifier))
		{
			throw new CliException($"'{newName}' is not a valid identifier.");
		}

		using var workspace = MSBuildWorkspace.Create();
		var solution = await CommandSupport.LoadSolutionAsync(workspace, projectPath, cancellationToken);

		var symbol = SelectSymbol(name, await SymbolResolver.ResolveAsync(solution, name, cancellationToken), options.RenameOverloads);
		if (symbol.Name == identifier)
		{
			throw new CliException($"Symbol '{name}' is already named '{newName}'.");
		}

		var newSolution = await Renamer.RenameSymbolAsync(solution, symbol, options, newName, cancellationToken);
		var changes = await CollectChangesAsync(solution, newSolution, cancellationToken);

		if (!dryRun)
		{
			await ApplyAsync(changes, cancellationToken);
		}

		var changedLines = changes.SelectMany(static c => c.ChangedLines).ToList();
		var renamedFiles = changes.Where(static c => c.NewPath != c.OldPath).Select(static c => new RenamedFile(OldPath: CommandSupport.FormatPath(c.OldPath), NewPath: CommandSupport.FormatPath(c.NewPath))).ToList();
		var changedFiles = changes.Where(static c => c.NewText is not null).Select(static c => CommandSupport.FormatPath(c.OldPath)).ToList();

		if (format is CommandSupport.JsonFormat)
		{
			var result = new RenameResult(
				Symbol: CommandSupport.Describe(symbol),
				NewName: newName,
				DryRun: dryRun,
				ChangedFiles: changedFiles,
				RenamedFiles: renamedFiles,
				ChangedLines: changedLines
			);
			Console.WriteLine(JsonSerializer.Serialize(result, CliJsonContext.Output.RenameResult));
			return;
		}

		foreach (var line in changedLines)
		{
			Console.WriteLine($"{line.Path}:{line.Line}: {line.Text}");
		}

		foreach (var file in renamedFiles)
		{
			Console.Error.WriteLine($"{(dryRun ? "would rename" : "renamed")} file: {file.OldPath} -> {file.NewPath}");
		}

		Console.Error.WriteLine($"{(dryRun ? "Would rename" : "Renamed")} {symbol.GetDocumentationCommentId() ?? symbol.Name} to '{newName}': {changedLines.Count} line(s) in {changedFiles.Count} file(s).");
	}

	private static ISymbol SelectSymbol(string name, IReadOnlyList<ISymbol> candidates, bool includeOverloads)
	{
		if (candidates is [])
		{
			throw new CliException($"Symbol '{name}' not found.");
		}

		var inSource = candidates.Where(static s => s.Locations.Any(static l => l.IsInSource)).ToList();
		switch (inSource)
		{
			case []:
				throw new CliException($"Symbol '{name}' is not declared in source, it cannot be renamed.");

			case [var single]:
				return single;

			case [IMethodSymbol first, ..] when includeOverloads && inSource.All(s => s is IMethodSymbol && s.Name == first.Name && SymbolEqualityComparer.Default.Equals(s.ContainingType, first.ContainingType)):
				return first;

			default:
				throw new CliException($"Symbol '{name}' is ambiguous. Specify the parameter list{(inSource.All(static s => s is IMethodSymbol) ? ", pass --include-overloads," : "")} or use one of these documentation comment IDs:{Environment.NewLine}{String.Join(Environment.NewLine, inSource.Select(static s => "  " + (s.GetDocumentationCommentId() ?? s.ToDisplayString())))}");
		}
	}

	private static async Task<List<DocumentChange>> CollectChangesAsync(Solution oldSolution, Solution newSolution, CancellationToken cancellationToken)
	{
		var changes = new Dictionary<string, DocumentChange>(StringComparer.OrdinalIgnoreCase);

		foreach (var projectChanges in newSolution.GetChanges(oldSolution).GetProjectChanges())
		{
			foreach (var documentId in projectChanges.GetChangedDocuments())
			{
				var oldDocument = oldSolution.GetDocument(documentId)!;
				var newDocument = newSolution.GetDocument(documentId)!;

				// linked files are changed in every project they belong to
				if (oldDocument.FilePath is not { } oldPath || changes.ContainsKey(oldPath))
				{
					continue;
				}

				var newPath = oldDocument.Name == newDocument.Name ? oldPath : Path.Combine(Path.GetDirectoryName(oldPath)!, newDocument.Name);
				var oldText = await oldDocument.GetTextAsync(cancellationToken);
				var newText = await newDocument.GetTextAsync(cancellationToken);
				var textChanged = !newText.ContentEquals(oldText);

				changes.Add(oldPath, new DocumentChange(
					OldPath: oldPath,
					NewPath: newPath,
					NewText: textChanged ? newText : null,
					Encoding: newText.Encoding ?? oldText.Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
					ChangedLines: textChanged ? GetChangedLines(await newDocument.GetTextChangesAsync(oldDocument, cancellationToken), newText, newPath) : []
				));
			}
		}

		return [.. changes.Values.OrderBy(static c => c.OldPath, StringComparer.OrdinalIgnoreCase)];
	}

	private static List<SourceLine> GetChangedLines(IEnumerable<TextChange> textChanges, SourceText newText, string path)
	{
		var displayPath = CommandSupport.FormatPath(path);
		var lines = new SortedDictionary<int, SourceLine>();
		var delta = 0;

		// changes are relative to the old text, ordered by position
		foreach (var change in textChanges.OrderBy(static c => c.Span.Start))
		{
			var newLength = change.NewText?.Length ?? 0;
			var start = change.Span.Start + delta;
			var end = start + newLength;
			delta += newLength - change.Span.Length;

			var startLine = newText.Lines.GetLinePosition(start);
			var endLine = newText.Lines.GetLineFromPosition(end).LineNumber;
			for (var lineNumber = startLine.Line; lineNumber <= endLine; lineNumber++)
			{
				lines.TryAdd(lineNumber, new SourceLine(
					Path: displayPath,
					Line: lineNumber + 1,
					Column: lineNumber == startLine.Line ? startLine.Character + 1 : 1,
					Text: newText.Lines[lineNumber].ToString(),
					Kind: "changed"
				));
			}
		}

		return [.. lines.Values];
	}

	private static async Task ApplyAsync(List<DocumentChange> changes, CancellationToken cancellationToken)
	{
		// check everything before touching the disk
		foreach (var change in changes.Where(static c => c.NewPath != c.OldPath))
		{
			if (File.Exists(change.NewPath))
			{
				throw new CliException($"Cannot rename '{change.OldPath}' to '{change.NewPath}', the file already exists.");
			}
		}

		foreach (var change in changes)
		{
			if (change.NewText is not null)
			{
				await File.WriteAllTextAsync(change.OldPath, change.NewText.ToString(), change.Encoding, cancellationToken);
			}

			if (change.NewPath != change.OldPath)
			{
				File.Move(change.OldPath, change.NewPath);
			}
		}
	}

	private sealed record DocumentChange(string OldPath, string NewPath, SourceText? NewText, Encoding Encoding, IReadOnlyList<SourceLine> ChangedLines);
}
