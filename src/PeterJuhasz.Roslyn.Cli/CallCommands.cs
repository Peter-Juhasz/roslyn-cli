using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Navigates the call hierarchy.
/// </summary>
internal static class CallCommands
{
	private const int MaxDepth = 10;

	public static Command CreateCallers()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument();
		var projectOption = CommandSupport.CreateProjectOption();
		var depthOption = new Option<int>("--depth", "-d")
		{
			Description = $"How many levels of callers to follow, at most {MaxDepth}.",
			DefaultValueFactory = static _ => 1,
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("callers", "Find the methods, properties and other members which call or use a symbol, with their call sites, as a tree with --depth. Calls through a base or interface member are marked [indirect].")
		{
			symbolArgument,
			projectOption,
			depthOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var depth = parseResult.GetValue(depthOption);
			if (depth is < 1 or > MaxDepth)
			{
				throw new CliException($"Depth must be between 1 and {MaxDepth}.");
			}

			var symbol = await SymbolResolver.ResolveSingleAsync(solution, parseResult.GetValue(symbolArgument)!, cancellationToken);
			var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { symbol };
			var callers = await FindCallersAsync(solution, symbol, depth, visited, cancellationToken);

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson(new CallersResult(Symbol: CommandSupport.Describe(symbol), Callers: callers), CliJsonContext.Output.CallersResult);
				return;
			}

			Write(callers, indent: 0);
			Console.Error.WriteLine($"{callers.Count} caller(s) of {symbol.GetDocumentationCommentId() ?? symbol.Name}");
		});

		return command;

		static void Write(IReadOnlyList<CallerNode> nodes, int indent)
		{
			var padding = new string(' ', indent * 2);
			foreach (var node in nodes)
			{
				Console.WriteLine($"{padding}{node.Symbol.Name}{(node.IsDirect ? "" : " [indirect]")}");
				foreach (var site in node.CallSites.DistinctBy(static s => (s.Path, s.Line)))
				{
					Console.WriteLine($"{padding}  {CommandSupport.FormatLine(site, trim: true)}");
				}

				Write(node.Callers, indent + 1);
			}
		}
	}

	private static async Task<List<CallerNode>> FindCallersAsync(Solution solution, ISymbol symbol, int depth, HashSet<ISymbol> visited, CancellationToken cancellationToken)
	{
		var infos = await SymbolFinder.FindCallersAsync(symbol, solution, cancellationToken);
		var nodes = new List<CallerNode>();

		foreach (var group in infos.GroupBy(static i => i.CallingSymbol, SymbolEqualityComparer.Default))
		{
			var caller = group.Key!;
			var sites = new List<SourceLine>();
			foreach (var location in group.SelectMany(static i => i.Locations).Where(l => CommandSupport.IsEditableSource(l, solution)))
			{
				sites.Add(await CommandSupport.CreateSourceLineAsync(location, "call", cancellationToken));
			}

			var callers = depth > 1 && visited.Add(caller) ? await FindCallersAsync(solution, caller, depth - 1, visited, cancellationToken) : [];
			nodes.Add(new CallerNode(
				Symbol: CommandSupport.Describe(caller),
				IsDirect: group.Any(static i => i.IsDirect),
				CallSites: [.. sites.DistinctBy(static s => (s.Path, s.Line, s.Column)).OrderBy(static s => s.Path, StringComparer.OrdinalIgnoreCase).ThenBy(static s => s.Line)],
				Callers: callers
			));
		}

		return [.. nodes.OrderBy(static n => n.CallSites is [var first, ..] ? first.Path : null, StringComparer.OrdinalIgnoreCase).ThenBy(static n => n.CallSites is [var first, ..] ? first.Line : 0)];
	}

	public static Command CreateCallees()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument("Must be declared in source.");
		var projectOption = CommandSupport.CreateProjectOption();
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("callees", "List the methods, constructors, properties and events a symbol's body calls or uses, each with its call sites, including the exact overloads resolved by the compiler.")
		{
			symbolArgument,
			projectOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var symbol = await SymbolResolver.ResolveSingleAsync(solution, parseResult.GetValue(symbolArgument)!, cancellationToken);
			var calls = new List<(ISymbol Callee, Location Location)>();

			foreach (var reference in symbol.DeclaringSyntaxReferences)
			{
				if (solution.GetDocument(reference.SyntaxTree) is not { } document || await document.GetSemanticModelAsync(cancellationToken) is not { } model)
				{
					continue;
				}

				var declaration = await reference.GetSyntaxAsync(cancellationToken);
				foreach (var node in declaration.DescendantNodesAndSelf())
				{
					ISymbol? callee = model.GetOperation(node, cancellationToken) switch
					{
						IInvocationOperation invocation => invocation.TargetMethod,
						IObjectCreationOperation { Constructor: { } constructor } => constructor,
						IPropertyReferenceOperation property => property.Property,
						IEventReferenceOperation @event => @event.Event,
						IMethodReferenceOperation method => method.Method,
						_ => null,
					};

					if (callee is not null)
					{
						calls.Add((PositionResolver.Normalize(callee), node.GetLocation()));
					}
				}
			}

			if (calls is [] && !symbol.DeclaringSyntaxReferences.Any(r => solution.GetDocument(r.SyntaxTree) is not null))
			{
				throw new CliException($"'{symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}' is not declared in source.");
			}

			var callees = new List<CalleeEntry>();
			foreach (var group in calls.GroupBy(static c => c.Callee, SymbolEqualityComparer.Default))
			{
				var sites = new List<SourceLine>();
				foreach (var (_, location) in group)
				{
					sites.Add(await CommandSupport.CreateSourceLineAsync(location, "call", cancellationToken));
				}

				callees.Add(new CalleeEntry(Symbol: CommandSupport.Describe(group.Key!), CallSites: sites));
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson(new CalleesResult(Symbol: CommandSupport.Describe(symbol), Callees: callees), CliJsonContext.Output.CalleesResult);
				return;
			}

			foreach (var callee in callees)
			{
				Console.WriteLine(callee.Symbol.Name);
				foreach (var site in callee.CallSites.DistinctBy(static s => (s.Path, s.Line)))
				{
					Console.WriteLine($"  {CommandSupport.FormatLine(site, trim: true)}");
				}
			}

			Console.Error.WriteLine($"{callees.Count} callee(s) of {symbol.GetDocumentationCommentId() ?? symbol.Name}");
		});

		return command;
	}
}
