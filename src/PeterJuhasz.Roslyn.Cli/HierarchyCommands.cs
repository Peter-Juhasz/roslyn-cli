using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Navigates type and member hierarchies.
/// </summary>
internal static class HierarchyCommands
{
	public static Command CreateImplementations() => Create(
		name: "implementations",
		description: "Find what implements or derives from a symbol: implementations and derived interfaces of an interface, derived classes of a class (transitively), implementations of an interface member, and overrides of a virtual or abstract member. Prints 'path:line: [relation] text'.",
		findAsync: FindImplementationsAsync
	);

	public static Command CreateBases() => Create(
		name: "bases",
		description: "Find what a symbol derives from or implements: the base classes and all interfaces of a type, the members a member overrides, and the interface members it implements. Prints 'path:line: [relation] text' for source symbols, and '[relation] name (assembly)' for symbols in referenced assemblies.",
		findAsync: FindBasesAsync
	);

	private static Command Create(string name, string description, Func<ISymbol, Solution, CancellationToken, Task<List<(ISymbol Symbol, string Relation)>>> findAsync)
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument();
		var projectOption = CommandSupport.CreateProjectOption();
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command(name, description)
		{
			symbolArgument,
			projectOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var symbol = await SymbolResolver.ResolveSingleAsync(solution, parseResult.GetValue(symbolArgument)!, cancellationToken);
			var related = await findAsync(symbol, solution, cancellationToken);

			var results = new List<RelatedSymbol>();
			foreach (var (relatedSymbol, relation) in related.DistinctBy(static r => r.Symbol, SymbolEqualityComparer.Default))
			{
				var location = relatedSymbol.Locations.FirstOrDefault(l => CommandSupport.IsEditableSource(l, solution));
				results.Add(new RelatedSymbol(
					Symbol: CommandSupport.Describe(relatedSymbol),
					Relation: relation,
					Declaration: location is null ? null : await CommandSupport.CreateSourceLineAsync(location, "declaration", cancellationToken),
					Assembly: relatedSymbol.ContainingAssembly?.Identity.Name
				));
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson(new RelatedSymbolsResult(Symbol: CommandSupport.Describe(symbol), Results: results), CliJsonContext.Output.RelatedSymbolsResult);
				return;
			}

			foreach (var result in results)
			{
				Console.WriteLine(result.Declaration is { } declaration
					? CommandSupport.FormatLine(declaration, result.Relation)
					: $"[{result.Relation}] {result.Symbol.Name} ({result.Assembly})");
			}

			Console.Error.WriteLine($"{results.Count} result(s) for {symbol.GetDocumentationCommentId() ?? symbol.Name}");
		});

		return command;
	}

	private static async Task<List<(ISymbol Symbol, string Relation)>> FindImplementationsAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
	{
		var results = new List<(ISymbol, string)>();
		switch (symbol)
		{
			case INamedTypeSymbol { TypeKind: TypeKind.Interface } @interface:
				results.AddRange((await SymbolFinder.FindImplementationsAsync(@interface, solution, transitive: true, cancellationToken: cancellationToken)).Select(static s => ((ISymbol)s, "implementation")));
				results.AddRange((await SymbolFinder.FindDerivedInterfacesAsync(@interface, solution, transitive: true, cancellationToken: cancellationToken)).Select(static s => ((ISymbol)s, "derived interface")));
				break;

			case INamedTypeSymbol { TypeKind: TypeKind.Class } @class:
				results.AddRange((await SymbolFinder.FindDerivedClassesAsync(@class, solution, transitive: true, cancellationToken: cancellationToken)).Select(static s => ((ISymbol)s, "derived class")));
				break;

			case INamedTypeSymbol type:
				throw new CliException($"'{type.ToDisplayString(SymbolFormats.TypeName)}' is a {CommandSupport.GetKindName(type)}, it can't be derived from.");

			case IMethodSymbol or IPropertySymbol or IEventSymbol:
				var implementations = await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: cancellationToken);
				results.AddRange(implementations.Select(static s => (s, "implementation")));

				// overrides of the member and of its implementations, like a derived class overriding an abstract implementation of an interface member
				foreach (var member in implementations.Prepend(symbol))
				{
					results.AddRange((await SymbolFinder.FindOverridesAsync(member, solution, cancellationToken: cancellationToken)).Select(static s => (s, "override")));
				}

				break;

			default:
				throw new CliException($"'{symbol.Name}' is a {CommandSupport.GetKindName(symbol)}, it has no implementations.");
		}

		return results;
	}

	private static async Task<List<(ISymbol Symbol, string Relation)>> FindBasesAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
	{
		var results = new List<(ISymbol, string)>();
		switch (symbol)
		{
			case INamedTypeSymbol type:
				for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
				{
					results.Add((baseType, "base class"));
				}

				results.AddRange(type.AllInterfaces.Select(i => ((ISymbol)i, type.Interfaces.Contains(i, SymbolEqualityComparer.Default) ? "interface" : "inherited interface")));
				break;

			case IMethodSymbol or IPropertySymbol or IEventSymbol:
				var chain = new List<ISymbol> { symbol };
				for (var overridden = GetOverridden(symbol); overridden is not null; overridden = GetOverridden(overridden))
				{
					results.Add((overridden, "overrides"));
					chain.Add(overridden);
				}

				// interface members can be implemented anywhere along the override chain
				foreach (var member in chain)
				{
					results.AddRange((await SymbolFinder.FindImplementedInterfaceMembersAsync(member, solution, cancellationToken: cancellationToken)).Select(static s => (s, "implements")));
				}

				break;

			default:
				throw new CliException($"'{symbol.Name}' is a {CommandSupport.GetKindName(symbol)}, it has no base.");
		}

		return results;
	}

	private static ISymbol? GetOverridden(ISymbol symbol) => symbol switch
	{
		IMethodSymbol method => method.OverriddenMethod,
		IPropertySymbol property => property.OverriddenProperty,
		IEventSymbol @event => @event.OverriddenEvent,
		_ => null,
	};
}
