using System.Collections.Concurrent;
using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace PeterJuhasz.Roslyn.Cli;

internal static class UnusedCommand
{
	public static Command Create()
	{
		var scopeArgument = new Argument<string?>("scope")
		{
			Description = "Limit the search to a C# file, or to a namespace or type by name or position. Defaults to the whole solution.",
			Arity = ArgumentArity.ZeroOrOne,
		};
		var projectOption = CommandSupport.CreateProjectOption();
		var includePublicOption = new Option<bool>("--include-public")
		{
			Description = "Also check the public and protected API surface, which may be used outside the solution.",
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("unused", "Find types and members declared in source which are not referenced anywhere in the solution, except from within their own declaration. Skips the public API surface (see --include-public), overrides, interface implementations, entry points, and symbols with attributes, as these are often used implicitly (tests, serialization, reflection). Prints 'path:line: [kind] text'.")
		{
			scopeArgument,
			projectOption,
			includePublicOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var filter = await CreateScopeFilterAsync(solution, parseResult.GetValue(scopeArgument), cancellationToken);
			var includePublic = parseResult.GetValue(includePublicOption);

			var candidates = new Dictionary<string, ISymbol>(StringComparer.Ordinal);
			foreach (var project in solution.Projects)
			{
				if (await project.GetCompilationAsync(cancellationToken) is not { } compilation)
				{
					continue;
				}

				var entryPoint = compilation.GetEntryPoint(cancellationToken);
				foreach (var symbol in EnumerateSymbols(compilation.Assembly.GlobalNamespace))
				{
					// multi-targeted projects declare the same symbols more than once
					if (IsCandidate(symbol, entryPoint, includePublic, solution) && filter(symbol) && symbol.GetDocumentationCommentId() is { } id)
					{
						candidates.TryAdd($"{compilation.AssemblyName}|{id}", symbol);
					}
				}
			}

			var unused = new ConcurrentBag<ISymbol>();
			await Parallel.ForEachAsync(candidates.Values, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, async (symbol, ct) =>
			{
				if (!await IsReferencedAsync(symbol, solution, ct))
				{
					unused.Add(symbol);
				}
			});

			var results = new List<UnusedSymbol>();
			foreach (var symbol in unused)
			{
				var location = symbol.Locations.First(l => CommandSupport.IsEditableSource(l, solution));
				results.Add(new UnusedSymbol(Symbol: CommandSupport.Describe(symbol), Declaration: await CommandSupport.CreateSourceLineAsync(location, CommandSupport.GetKindName(symbol), cancellationToken)));
			}

			results = [.. results.OrderBy(static r => r.Declaration.Path, StringComparer.OrdinalIgnoreCase).ThenBy(static r => r.Declaration.Line).ThenBy(static r => r.Declaration.Column)];

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson<IReadOnlyList<UnusedSymbol>>(results, CliJsonContext.Output.IReadOnlyListUnusedSymbol);
				return;
			}

			foreach (var result in results)
			{
				Console.WriteLine(CommandSupport.FormatLine(result.Declaration, result.Declaration.Kind));
			}

			Console.Error.WriteLine($"{results.Count} unused symbol(s) out of {candidates.Count} checked.");
		});

		return command;
	}

	private static async Task<Func<ISymbol, bool>> CreateScopeFilterAsync(Solution solution, string? scope, CancellationToken cancellationToken)
	{
		if (scope is null)
		{
			return static _ => true;
		}

		var fullPath = Path.GetFullPath(scope, Environment.CurrentDirectory);
		if (File.Exists(fullPath))
		{
			return symbol => symbol.Locations.Any(l => l.IsInSource && String.Equals(l.SourceTree?.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
		}

		var container = await SymbolResolver.ResolveSingleAsync(solution, scope, cancellationToken);
		if (container is not INamespaceOrTypeSymbol || container.GetDocumentationCommentId() is not { } containerId)
		{
			throw new CliException($"Scope '{scope}' must be a file, a namespace or a type.");
		}

		// symbols of other compilations are compared by ID
		return symbol =>
		{
			for (var current = symbol; current is not null; current = current.ContainingSymbol)
			{
				if (current.GetDocumentationCommentId() == containerId)
				{
					return true;
				}
			}

			return false;
		};
	}

	private static IEnumerable<ISymbol> EnumerateSymbols(INamespaceSymbol @namespace)
	{
		foreach (var member in @namespace.GetMembers())
		{
			var children = member switch
			{
				INamespaceSymbol child => EnumerateSymbols(child),
				INamedTypeSymbol type => EnumerateType(type),
				_ => [],
			};

			foreach (var child in children)
			{
				yield return child;
			}
		}
	}

	private static IEnumerable<ISymbol> EnumerateType(INamedTypeSymbol type)
	{
		yield return type;

		foreach (var member in type.GetMembers())
		{
			if (member is INamedTypeSymbol nested)
			{
				foreach (var symbol in EnumerateType(nested))
				{
					yield return symbol;
				}
			}
			else
			{
				yield return member;
			}
		}
	}

	private static bool IsCandidate(ISymbol symbol, IMethodSymbol? entryPoint, bool includePublic, Solution solution)
	{
		if (symbol.IsImplicitlyDeclared || symbol.IsOverride || !symbol.Locations.Any(l => CommandSupport.IsEditableSource(l, solution)))
		{
			return false;
		}

		if (symbol.GetAttributes() is not [] || !includePublic && IsApiSurface(symbol))
		{
			return false;
		}

		var isCandidateKind = symbol switch
		{
			// classes of extension members are used through their members, and top-level statements declare an implicit class
			INamedTypeSymbol type => type.CanBeReferencedByName
				&& !SymbolEqualityComparer.Default.Equals(type, entryPoint?.ContainingType)
				&& !type.GetMembers().Any(static m => m is IMethodSymbol { IsExtensionMethod: true } or INamedTypeSymbol { IsExtension: true }),
			IMethodSymbol { PartialDefinitionPart: not null } => false,
			IMethodSymbol { MethodKind: MethodKind.Constructor } constructor => constructor.ContainingType.InstanceConstructors.Count(static c => !c.IsImplicitlyDeclared) > 1,
			IMethodSymbol method => method.MethodKind is MethodKind.Ordinary && !SymbolEqualityComparer.Default.Equals(method, entryPoint) && method.ExplicitInterfaceImplementations is [],
			IPropertySymbol property => property.ExplicitInterfaceImplementations is [],
			IEventSymbol @event => @event.ExplicitInterfaceImplementations is [],
			IFieldSymbol => true,
			_ => false,
		};

		return isCandidateKind && !ImplementsInterfaceMember(symbol);
	}

	private static bool IsApiSurface(ISymbol symbol)
	{
		for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
		{
			if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
			{
				return false;
			}
		}

		return true;
	}

	private static bool ImplementsInterfaceMember(ISymbol symbol) =>
		symbol is not INamedTypeSymbol
		&& symbol.ContainingType is { } type
		&& type.AllInterfaces.SelectMany(i => i.GetMembers(symbol.Name)).Any(m => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), symbol));

	/// <summary>
	/// Whether a symbol is referenced from outside its own declaration.
	/// </summary>
	private static async Task<bool> IsReferencedAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
	{
		var declarations = symbol.DeclaringSyntaxReferences.Select(static r => (r.SyntaxTree.FilePath, r.Span)).ToList();

		foreach (var referenced in await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken))
		{
			foreach (var reference in referenced.Locations)
			{
				var location = reference.Location;
				if (!declarations.Any(d => String.Equals(d.FilePath, location.SourceTree?.FilePath, StringComparison.OrdinalIgnoreCase) && d.Span.Contains(location.SourceSpan)))
				{
					return true;
				}
			}
		}

		return false;
	}
}
