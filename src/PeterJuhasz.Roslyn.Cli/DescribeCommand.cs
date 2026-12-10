using System.CommandLine;

using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

internal static class DescribeCommand
{
	public static Command Create()
	{
		var symbolArgument = CommandSupport.CreateSymbolArgument("All overloads are described when a name has no parameter list.");
		var projectOption = CommandSupport.CreateProjectOption();
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("describe", "Describe a symbol declared in source or in a referenced assembly: its full signature, kind, documentation, attributes, declaring assembly and file, base types and overloads.")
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

			var details = new List<SymbolDetails>();
			foreach (var symbol in symbols)
			{
				details.Add(await BuildAsync(symbol, solution, cancellationToken));
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson<IReadOnlyList<SymbolDetails>>(details, CliJsonContext.Output.IReadOnlyListSymbolDetails);
				return;
			}

			for (var i = 0; i < details.Count; i++)
			{
				if (i > 0)
				{
					Console.WriteLine();
				}

				Write(details[i]);
			}
		});

		return command;
	}

	/// <summary>
	/// Collects everything known about a symbol.
	/// </summary>
	public static async Task<SymbolDetails> BuildAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
	{
		var declarations = new List<SourceLine>();
		foreach (var location in symbol.Locations.Where(l => CommandSupport.IsEditableSource(l, solution)))
		{
			declarations.Add(await CommandSupport.CreateSourceLineAsync(location, "declaration", cancellationToken));
		}

		var isInSource = symbol.Locations.Any(static l => l.IsInSource);
		var assembly = symbol.ContainingAssembly;

		return new SymbolDetails(
			Signature: symbol.ToDisplayString(SymbolFormats.Signature),
			Kind: CommandSupport.GetKindName(symbol),
			DocumentationId: symbol.GetDocumentationCommentId(),
			Assembly: assembly is null ? null : $"{assembly.Identity.Name} {assembly.Identity.Version}",
			AssemblyPath: assembly is null || isInSource ? null : await FindAssemblyPathAsync(assembly, solution, cancellationToken),
			Declarations: declarations,
			BaseType: symbol is INamedTypeSymbol { TypeKind: not TypeKind.Interface, BaseType: { } baseType } ? baseType.ToDisplayString(SymbolFormats.TypeName) : null,
			Interfaces: symbol is INamedTypeSymbol type ? [.. type.Interfaces.Select(static i => i.ToDisplayString(SymbolFormats.TypeName))] : [],
			Attributes: [.. symbol.GetAttributes().Where(static a => !IsCompilerEmitted(a)).Select(static a => a.ToString() ?? "")],
			Documentation: DocumentationReader.Read(symbol, cancellationToken),
			Overloads: GetOverloads(symbol)
		);
	}

	public static void Write(SymbolDetails details)
	{
		Console.WriteLine(details.Signature);
		Console.WriteLine($"kind: {details.Kind}");
		WriteIfNotNull("id", details.DocumentationId);
		WriteIfNotNull("assembly", details.AssemblyPath is null ? details.Assembly : $"{details.Assembly} ({details.AssemblyPath})");

		foreach (var declaration in details.Declarations)
		{
			Console.WriteLine($"declared: {declaration.Path}:{declaration.Line}");
		}

		WriteIfNotNull("base", details.BaseType);
		if (details.Interfaces is not [])
		{
			Console.WriteLine($"interfaces: {String.Join(", ", details.Interfaces)}");
		}

		foreach (var attribute in details.Attributes)
		{
			Console.WriteLine($"attribute: [{attribute}]");
		}

		if (details.Documentation is { } documentation)
		{
			WriteIfNotNull("summary", documentation.Summary);
			foreach (var typeParameter in documentation.TypeParameters)
			{
				Console.WriteLine($"typeparam {typeParameter.Name}: {typeParameter.Text}");
			}

			foreach (var parameter in documentation.Parameters)
			{
				Console.WriteLine($"param {parameter.Name}: {parameter.Text}");
			}

			WriteIfNotNull("returns", documentation.Returns);
			foreach (var exception in documentation.Exceptions)
			{
				Console.WriteLine($"throws {exception.Name}: {exception.Text}");
			}

			WriteIfNotNull("remarks", documentation.Remarks);
		}

		if (details.Overloads is not [])
		{
			Console.WriteLine("overloads:");
			foreach (var overload in details.Overloads)
			{
				Console.WriteLine($"  {overload.Name}");
			}
		}

		static void WriteIfNotNull(string label, string? value)
		{
			if (value is not null)
			{
				Console.WriteLine($"{label}: {value}");
			}
		}
	}

	/// <summary>
	/// Attributes emitted by the compiler to encode language features, which are already reflected by the signature.
	/// </summary>
	private static bool IsCompilerEmitted(AttributeData attribute) => attribute.AttributeClass is
	{
		ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } },
		Name: "NullableAttribute" or "NullableContextAttribute" or "NullablePublicOnlyAttribute" or "AsyncStateMachineAttribute" or "IteratorStateMachineAttribute" or "AsyncIteratorStateMachineAttribute" or "CompilerGeneratedAttribute" or "IsReadOnlyAttribute" or "IsByRefLikeAttribute" or "TupleElementNamesAttribute" or "DynamicAttribute" or "NativeIntegerAttribute" or "ScopedRefAttribute" or "RefSafetyRulesAttribute" or "ExtensionAttribute" or "ParamCollectionAttribute" or "IsUnmanagedAttribute" or "PreserveBaseOverridesAttribute",
	};

	private static List<SymbolDescription> GetOverloads(ISymbol symbol) => symbol switch
	{
		IMethodSymbol or IPropertySymbol { IsIndexer: true } when symbol.ContainingType is { } type => [.. type
			.GetMembers(symbol.Name)
			.Where(m => !m.IsImplicitlyDeclared && !SymbolEqualityComparer.Default.Equals(m, symbol))
			.Select(CommandSupport.Describe)],
		_ => [],
	};

	/// <summary>
	/// Finds the file of a referenced assembly.
	/// </summary>
	private static async Task<string?> FindAssemblyPathAsync(IAssemblySymbol assembly, Solution solution, CancellationToken cancellationToken)
	{
		foreach (var project in solution.Projects)
		{
			if (await project.GetCompilationAsync(cancellationToken) is not { } compilation)
			{
				continue;
			}

			foreach (var reference in compilation.References.OfType<PortableExecutableReference>())
			{
				if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol candidate && candidate.Identity.Equals(assembly.Identity))
				{
					return reference.FilePath;
				}
			}
		}

		return null;
	}
}
