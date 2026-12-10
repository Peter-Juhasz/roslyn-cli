using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Resolves symbols by fully qualified name or documentation comment ID across all projects of a solution.
/// </summary>
internal static class SymbolResolver
{
	/// <summary>
	/// Resolves a single symbol, and fails when there is none, or more than one.
	/// </summary>
	public static async Task<ISymbol> ResolveSingleAsync(Solution solution, string name, CancellationToken cancellationToken) =>
		await ResolveAsync(solution, name, cancellationToken) switch
		{
			[] => throw new CliException($"Symbol '{name}' not found."),
			[var single] => single,
			var candidates => throw Ambiguous(name, candidates),
		};

	/// <summary>
	/// Creates an error which lists the candidates of an ambiguous symbol name.
	/// </summary>
	public static CliException Ambiguous(string name, IEnumerable<ISymbol> candidates, string? hint = null) => new(
		$"Symbol '{name}' is ambiguous. Specify the parameter list{hint}, use a source position (path:line:column), or one of these documentation comment IDs:{Environment.NewLine}"
		+ String.Join(Environment.NewLine, candidates.Select(static s => $"  {s.GetDocumentationCommentId() ?? s.ToDisplayString()}  (in {s.ContainingAssembly?.Name ?? "?"})"))
	);

	/// <summary>
	/// Resolves symbols by source position, documentation comment ID or fully qualified name.
	/// </summary>
	public static async Task<IReadOnlyList<ISymbol>> ResolveAsync(Solution solution, string name, CancellationToken cancellationToken)
	{
		if (SourcePosition.TryParse(name, out var position))
		{
			var match = await PositionResolver.ResolveAsync(solution, position, requireSymbol: true, cancellationToken);
			return [match.Symbol!];
		}

		var query = SymbolQuery.Parse(name);
		var results = new List<ISymbol>();
		var seen = new HashSet<string>(StringComparer.Ordinal);

		foreach (var project in solution.Projects)
		{
			var compilation = await project.GetCompilationAsync(cancellationToken);
			if (compilation is null)
			{
				continue;
			}

			foreach (var symbol in query.Find(compilation))
			{
				// the same symbol is visible from every project that references its assembly
				var key = $"{symbol.ContainingAssembly?.Identity.Name}|{symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
				if (seen.Add(key))
				{
					results.Add(symbol);
				}
			}
		}

		return results;
	}
}

/// <summary>
/// A parsed symbol name.
/// </summary>
internal abstract record SymbolQuery
{
	public abstract IEnumerable<ISymbol> Find(Compilation compilation);

	/// <summary>
	/// Parses a documentation comment ID (e.g. <c>M:N.C.M(System.Int32)</c>) or a fully qualified name with optional type arguments and parameter list (e.g. <c>N.C&lt;T&gt;.M(int, string)</c>).
	/// </summary>
	public static SymbolQuery Parse(string text)
	{
		var normalized = String.Concat(text.Where(static c => !Char.IsWhiteSpace(c)));
		if (normalized.StartsWith("global::", StringComparison.Ordinal))
		{
			normalized = normalized["global::".Length..];
		}

		if (normalized is [])
		{
			throw new CliException("Symbol name must not be empty.");
		}

		if (normalized is ['N' or 'T' or 'F' or 'P' or 'M' or 'E', ':', _, ..])
		{
			return new DocumentationIdQuery(Id: normalized);
		}

		var body = normalized;
		ImmutableArray<string>? parameters = null;
		var parameterStart = IndexOfTopLevel(normalized, '(', '[');
		if (parameterStart >= 0)
		{
			var close = normalized[parameterStart] is '(' ? ')' : ']';
			if (normalized[^1] != close)
			{
				throw new CliException($"Invalid symbol name '{text}': unbalanced parameter list.");
			}

			parameters = SplitTopLevel(normalized[(parameterStart + 1)..^1], ',') switch
			{
				[""] => [],
				var list => [.. list],
			};
			body = normalized[..parameterStart];
		}

		var segments = ParseSegments(body, text);
		return new QualifiedNameQuery(Segments: segments, Parameters: parameters);
	}

	private static ImmutableArray<NameSegment> ParseSegments(string body, string text)
	{
		var raw = SplitTopLevel(body, '.', '+');
		var segments = ImmutableArray.CreateBuilder<NameSegment>(raw.Count);

		for (var i = 0; i < raw.Count; i++)
		{
			var segment = raw[i];

			// constructors: N.C..ctor, N.C.#ctor
			if (segment is "" && i + 1 < raw.Count && raw[i + 1] is "ctor" or "cctor")
			{
				segments.Add(new NameSegment(Name: "." + raw[++i], Arity: null));
				continue;
			}

			if (segment is "#ctor" or "#cctor")
			{
				segments.Add(new NameSegment(Name: "." + segment[1..], Arity: null));
				continue;
			}

			segments.Add(ParseSegment(segment, text));
		}

		return segments.MoveToImmutable();
	}

	private static NameSegment ParseSegment(string segment, string text)
	{
		var angle = segment.IndexOf('<', StringComparison.Ordinal);
		if (angle >= 0)
		{
			if (segment[^1] is not '>' || angle == 0)
			{
				throw new CliException($"Invalid symbol name '{text}': malformed type argument list in '{segment}'.");
			}

			return new NameSegment(Name: segment[..angle], Arity: SplitTopLevel(segment[(angle + 1)..^1], ',').Count);
		}

		var backtick = segment.IndexOf('`', StringComparison.Ordinal);
		if (backtick >= 0)
		{
			if (backtick == 0 || !Int32.TryParse(segment.AsSpan()[backtick..].TrimStart('`'), out var arity))
			{
				throw new CliException($"Invalid symbol name '{text}': malformed arity in '{segment}'.");
			}

			return new NameSegment(Name: segment[..backtick], Arity: arity);
		}

		if (segment is "")
		{
			throw new CliException($"Invalid symbol name '{text}': empty name segment.");
		}

		return new NameSegment(Name: segment, Arity: null);
	}

	private static int IndexOfTopLevel(string text, params ReadOnlySpan<char> characters)
	{
		var depth = 0;
		for (var i = 0; i < text.Length; i++)
		{
			switch (text[i])
			{
				case var c when depth == 0 && characters.Contains(c):
					return i;

				case '<':
					depth++;
					break;

				case '>':
					depth--;
					break;
			}
		}

		return -1;
	}

	private static List<string> SplitTopLevel(string text, params ReadOnlySpan<char> separators)
	{
		var parts = new List<string>();
		var depth = 0;
		var start = 0;
		for (var i = 0; i < text.Length; i++)
		{
			switch (text[i])
			{
				case '<' or '(' or '[':
					depth++;
					break;

				case '>' or ')' or ']':
					depth--;
					break;

				case var c when depth == 0 && separators.Contains(c):
					parts.Add(text[start..i]);
					start = i + 1;
					break;
			}
		}

		parts.Add(text[start..]);
		return parts;
	}
}

/// <summary>
/// A documentation comment ID, like <c>M:N.C.M(System.Int32)</c>.
/// </summary>
internal sealed record DocumentationIdQuery(string Id) : SymbolQuery
{
	public override IEnumerable<ISymbol> Find(Compilation compilation) => DocumentationCommentId.GetSymbolsForDeclarationId(Id, compilation);
}

/// <summary>
/// A segment of a qualified name, with an optional number of type parameters.
/// </summary>
internal sealed record NameSegment(string Name, int? Arity);

/// <summary>
/// A fully qualified name, with an optional parameter list.
/// </summary>
internal sealed record QualifiedNameQuery(ImmutableArray<NameSegment> Segments, ImmutableArray<string>? Parameters) : SymbolQuery
{
	private static readonly SymbolDisplayFormat ShortFormat = new(
		typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
		genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
		miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
	);

	private static readonly SymbolDisplayFormat QualifiedFormat = new(
		typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
		genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
		miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
	);

	private static readonly SymbolDisplayFormat ClrFormat = new(
		typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
		genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters
	);

	private static readonly ImmutableArray<SymbolDisplayFormat> ParameterFormats =
	[
		ShortFormat,
		ShortFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier),
		QualifiedFormat,
		QualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier),
		ClrFormat,
	];

	public override IEnumerable<ISymbol> Find(Compilation compilation)
	{
		IEnumerable<INamespaceOrTypeSymbol> containers = [compilation.GlobalNamespace];

		foreach (var segment in Segments.AsSpan()[..^1])
		{
			containers = [.. containers
				.SelectMany(c => c.GetMembers(segment.Name))
				.OfType<INamespaceOrTypeSymbol>()
				.Where(s => MatchesArity(s, segment.Arity))];
		}

		var last = Segments[^1];
		return containers
			.SelectMany(c => GetMembers(c, last.Name))
			.Where(s => MatchesArity(s, last.Arity))
			.Where(s => Parameters is not { } parameters || MatchesParameters(s, parameters));
	}

	private static IEnumerable<ISymbol> GetMembers(INamespaceOrTypeSymbol container, string name) => (container, name) switch
	{
		(INamedTypeSymbol type, ".ctor") => type.InstanceConstructors,
		(INamedTypeSymbol type, ".cctor") => type.StaticConstructors,
		(INamedTypeSymbol type, "this") => type.GetMembers("this[]"),
		(INamedTypeSymbol type, _) when type.Name == name => type.InstanceConstructors,
		_ => container.GetMembers(name),
	};

	private static bool MatchesArity(ISymbol symbol, int? arity) => (symbol, arity) switch
	{
		(_, null) => true,
		(INamedTypeSymbol type, _) => type.Arity == arity,
		(IMethodSymbol method, _) => method.Arity == arity,
		_ => arity == 0,
	};

	private static bool MatchesParameters(ISymbol symbol, ImmutableArray<string> expected)
	{
		var parameters = symbol switch
		{
			IMethodSymbol method => method.Parameters,
			IPropertySymbol property => property.Parameters,
			_ => default,
		};

		if (parameters.IsDefault || parameters.Length != expected.Length)
		{
			return false;
		}

		for (var i = 0; i < parameters.Length; i++)
		{
			if (!GetParameterNames(parameters[i]).Contains(expected[i]))
			{
				return false;
			}
		}

		return true;
	}

	private static IEnumerable<string> GetParameterNames(IParameterSymbol parameter)
	{
		var modifier = parameter.RefKind switch
		{
			RefKind.Ref => "ref",
			RefKind.Out => "out",
			RefKind.In => "in",
			RefKind.RefReadOnlyParameter => "refreadonly",
			_ => "",
		};

		foreach (var format in ParameterFormats)
		{
			var name = String.Concat(parameter.Type.ToDisplayString(format).Where(static c => !Char.IsWhiteSpace(c)));
			yield return name;
			yield return modifier + name;

			if (parameter.IsParams)
			{
				yield return "params" + name;
			}
		}
	}
}
