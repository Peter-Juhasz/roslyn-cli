using System.CommandLine;

using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

internal static class MembersCommand
{
	public static Command Create()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument("Must be a type or a namespace.");
		var projectOption = CommandSupport.CreateProjectOption();
		var inheritedOption = new Option<bool>("--inherited")
		{
			Description = "Also list accessible members inherited from base types and interfaces.",
		};
		var atOption = new Option<string?>("--at")
		{
			Description = "List what is accessible on the type at a source position ('path:line' or 'path:line:column'), including inherited members and extension methods in scope there.",
			HelpName = "location",
		};
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("members", "List the members of a type, or the types and namespaces of a namespace, with signatures. Works for types in referenced assemblies too.")
		{
			symbolArgument,
			projectOption,
			inheritedOption,
			atOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var name = parseResult.GetValue(symbolArgument)!;
			var symbol = await SymbolResolver.ResolveSingleAsync(solution, name, cancellationToken);
			if (symbol is not INamespaceOrTypeSymbol container)
			{
				throw new CliException($"'{name}' is a {CommandSupport.GetKindName(symbol)}, not a type or namespace.");
			}

			var members = parseResult.GetValue(atOption) switch
			{
				{ } at => await LookupAsync(solution, container, at, cancellationToken),
				null => GetMembers(container, parseResult.GetValue(inheritedOption)),
			};

			var entries = new List<MemberEntry>();
			foreach (var (member, isInherited) in members)
			{
				var location = member.Locations.FirstOrDefault(l => CommandSupport.IsEditableSource(l, solution));
				var line = location is null ? null : await CommandSupport.CreateSourceLineAsync(location, "declaration", cancellationToken);
				entries.Add(new MemberEntry(
					Signature: member.ToDisplayString(SymbolFormats.Member),
					Kind: CommandSupport.GetKindName(member),
					DocumentationId: member.GetDocumentationCommentId(),
					ContainingType: GetDeclaringType(member)?.ToDisplayString(SymbolFormats.TypeName) ?? "",
					Path: line?.Path,
					Line: line?.Line,
					IsInherited: isInherited,
					IsExtension: member.IsExtensionMember()
				));
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson(new MembersResult(Symbol: CommandSupport.Describe(symbol), Members: entries), CliJsonContext.Output.MembersResult);
				return;
			}

			foreach (var entry in entries)
			{
				var notes = new List<string>();
				if (entry.Path is not null)
				{
					notes.Add($"{entry.Path}:{entry.Line}");
				}

				if (entry.IsExtension)
				{
					notes.Add($"extension from {entry.ContainingType}");
				}
				else if (entry.IsInherited)
				{
					notes.Add($"from {entry.ContainingType}");
				}

				Console.WriteLine(notes is [] ? entry.Signature : $"{entry.Signature}  // {String.Join(", ", notes)}");
			}

			Console.Error.WriteLine($"{entries.Count} member(s) of {symbol.ToDisplayString(SymbolFormats.TypeName)}");
		});

		return command;
	}

	private static List<(ISymbol Member, bool IsInherited)> GetMembers(INamespaceOrTypeSymbol container, bool includeInherited)
	{
		if (container is not INamedTypeSymbol type)
		{
			return [.. container.GetMembers().Where(IsListed).Select(static m => (m, false))];
		}

		var isSourceType = type.Locations.Any(static l => l.IsInSource);

		// members of extension blocks are listed with the static class declaring them
		var members = type.GetMembers()
			.SelectMany(static m => m is INamedTypeSymbol { IsExtension: true } block ? block.GetMembers() : [m])
			.Where(m => IsListed(m) && (isSourceType || IsVisibleOutsideAssembly(m)))
			.Select(static m => (m, false))
			.ToList();
		if (!includeInherited)
		{
			return members;
		}

		// members which are overridden or hidden by a derived type are not listed again
		var overridden = new HashSet<ISymbol>(members.Select(static m => GetOverridden(m.Item1)).OfType<ISymbol>(), SymbolEqualityComparer.Default);
		var bases = type.TypeKind is TypeKind.Interface
			? type.AllInterfaces.Cast<INamedTypeSymbol>()
			: EnumerateBaseTypes(type);

		foreach (var baseType in bases)
		{
			foreach (var member in baseType.GetMembers())
			{
				if (!IsListed(member) || member is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } || member.DeclaredAccessibility is Accessibility.Private || overridden.Contains(member))
				{
					continue;
				}

				if (!baseType.Locations.Any(static l => l.IsInSource) && !IsVisibleOutsideAssembly(member))
				{
					continue;
				}

				members.Add((member, true));
				if (GetOverridden(member) is { } next)
				{
					overridden.Add(next);
				}
			}
		}

		return members;
	}

	private static async Task<List<(ISymbol Member, bool IsInherited)>> LookupAsync(Solution solution, INamespaceOrTypeSymbol container, string at, CancellationToken cancellationToken)
	{
		if (!SourcePosition.TryParse(at, out var position))
		{
			throw new CliException($"'{at}' is not a source position, expected 'path:line' or 'path:line:column'.");
		}

		var (document, offset) = await PositionResolver.GetOffsetAsync(solution, position, cancellationToken);
		var model = await document.GetSemanticModelAsync(cancellationToken) ?? throw new CliException($"File '{position.Path}' has no semantic model.");

		// the type is resolved again in the compilation of the document, so accessibility and extension methods are evaluated there
		var local = model.Compilation.GetTypeByMetadataName(GetMetadataName(container)) as INamespaceOrTypeSymbol ?? container;
		return [.. model
			.LookupSymbols(offset, container: local, includeReducedExtensionMethods: true)
			.Where(IsListed)
			.Select(m => (m, !SymbolEqualityComparer.Default.Equals(m.ContainingSymbol, local)))
			.OrderBy(static m => m.Item1.IsExtensionMember())
			.ThenBy(static m => m.Item2)];
	}

	private static string GetMetadataName(INamespaceOrTypeSymbol symbol) => symbol switch
	{
		INamedTypeSymbol { ContainingType: { } containing } type => $"{GetMetadataName(containing)}+{type.MetadataName}",
		INamedTypeSymbol { ContainingNamespace.IsGlobalNamespace: false } type => $"{type.ContainingNamespace.ToDisplayString()}.{type.MetadataName}",
		_ => symbol.MetadataName,
	};

	/// <summary>
	/// The type declaring a member, which is the static class for extension methods and extension block members.
	/// </summary>
	private static INamedTypeSymbol? GetDeclaringType(ISymbol member) => member switch
	{
		IMethodSymbol { ReducedFrom: { } reducedFrom } => reducedFrom.ContainingType,
		{ ContainingType: { IsExtension: true } block } => block.ContainingType,
		_ => member.ContainingType,
	};

	private static IEnumerable<INamedTypeSymbol> EnumerateBaseTypes(INamedTypeSymbol type)
	{
		for (var current = type.BaseType; current is not null; current = current.BaseType)
		{
			yield return current;
		}
	}

	private static bool IsListed(ISymbol member) => member switch
	{
		{ IsImplicitlyDeclared: true } => false,
		IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.EventRaise } => false,
		_ => member.CanBeReferencedByName || member is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.UserDefinedOperator or MethodKind.Conversion } || member is IPropertySymbol { IsIndexer: true },
	};

	private static bool IsVisibleOutsideAssembly(ISymbol member) =>
		member.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;

	private static ISymbol? GetOverridden(ISymbol member) => member switch
	{
		IMethodSymbol method => method.OverriddenMethod,
		IPropertySymbol property => property.OverriddenProperty,
		IEventSymbol @event => @event.OverriddenEvent,
		_ => null,
	};
}
