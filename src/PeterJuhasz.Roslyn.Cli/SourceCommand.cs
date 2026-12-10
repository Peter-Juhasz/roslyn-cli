using System.CommandLine;

using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

internal static class SourceCommand
{
	public static Command Create()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument("All overloads and partial declarations are printed when a name has no parameter list.");
		var projectOption = CommandSupport.CreateProjectOption();
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("source", "Print the source code of a symbol's declaration with its documentation comment and attributes, with line numbers. Prints a 'path:start-end' header for each declaration.")
		{
			symbolArgument,
			projectOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var name = parseResult.GetValue(symbolArgument)!;
			var symbols = await SymbolResolver.ResolveAsync(solution, name, cancellationToken);
			if (symbols is [])
			{
				throw new CliException($"Symbol '{name}' not found.");
			}

			var results = new List<SourceResult>();
			foreach (var symbol in symbols)
			{
				var blocks = new List<SourceBlock>();
				foreach (var reference in symbol.DeclaringSyntaxReferences.Where(r => solution.GetDocument(r.SyntaxTree) is not null))
				{
					var node = CommandSupport.GetDeclarationNode(await reference.GetSyntaxAsync(cancellationToken));
					var text = await reference.SyntaxTree.GetTextAsync(cancellationToken);
					var span = CommandSupport.GetDeclarationSpan(node);
					var startLine = text.Lines.GetLineFromPosition(span.Start).LineNumber;
					var endLine = text.Lines.GetLineFromPosition(span.End).LineNumber;

					blocks.Add(new SourceBlock(
						Path: CommandSupport.FormatPath(reference.SyntaxTree.FilePath),
						StartLine: startLine + 1,
						EndLine: endLine + 1,
						Text: text.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(text.Lines[startLine].Start, text.Lines[endLine].End))
					));
				}

				if (blocks is [] && symbols is [_])
				{
					throw new CliException($"'{symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}' is declared in {symbol.ContainingAssembly?.Identity.Name ?? "metadata"}, its source is not available. Use 'describe' for its signature and documentation.");
				}

				results.Add(new SourceResult(Symbol: CommandSupport.Describe(symbol), Declarations: blocks));
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson<IReadOnlyList<SourceResult>>(results, CliJsonContext.Output.IReadOnlyListSourceResult);
				return;
			}

			var first = true;
			foreach (var block in results.SelectMany(static r => r.Declarations))
			{
				if (!first)
				{
					Console.WriteLine();
				}

				first = false;
				Console.WriteLine($"{block.Path}:{block.StartLine}-{block.EndLine}");
				var lineNumber = block.StartLine;
				foreach (var line in block.Text.Split('\n'))
				{
					Console.WriteLine($"{lineNumber++,6}\t{line.TrimEnd('\r')}");
				}
			}
		});

		return command;
	}
}
