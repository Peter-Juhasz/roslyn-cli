using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Options and plumbing shared by all commands.
/// </summary>
internal static class CommandSupport
{
	public const string TextFormat = "text";

	public const string JsonFormat = "json";

	public const string SymbolDescription = "Fully qualified name like 'N.C', 'N.C.M', 'N.C<T>.M(int, string)' ('N.C.C' for constructors, 'N.C.this[int]' for indexers), a documentation comment ID like 'M:N.C.M(System.Int32)', or a source position: 'path:line:column', 'path:line:name', 'path(line,column)', or 'path:line' for the symbol declared or used on that line.";

	public static Argument<string> CreateSymbolArgument(string? note = null) => new("symbol")
	{
		Description = note is null ? SymbolDescription : $"{SymbolDescription} {note}",
	};

	public static Option<string?> CreateProjectOption() => new("--project", "--solution", "-p")
	{
		Description = "Solution (.sln, .slnx) or project (.csproj) file to load. Defaults to the nearest solution file in the current or a parent directory, or the nearest project file when there is no solution.",
		HelpName = "path",
	};

	public static Option<string> CreateFormatOption()
	{
		var option = new Option<string>("--format", "-f")
		{
			Description = "Output format.",
			DefaultValueFactory = static _ => TextFormat,
		};
		option.AcceptOnlyFromAmong(TextFormat, JsonFormat);
		return option;
	}

	/// <summary>
	/// Runs a command, and reports expected failures as an error message with exit code 1.
	/// </summary>
	public static async Task<int> RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
	{
		try
		{
			await action(cancellationToken);
			return 0;
		}
		catch (CliException ex)
		{
			Console.Error.WriteLine($"error: {ex.Message}");
			return 1;
		}
	}

	/// <summary>
	/// Locates and loads the solution or project.
	/// </summary>
	public static async Task<Solution> LoadSolutionAsync(MSBuildWorkspace workspace, string? projectPath, CancellationToken cancellationToken)
	{
		var path = WorkspaceLocator.Resolve(projectPath, Environment.CurrentDirectory);

		var solution = WorkspaceLocator.IsSolution(path)
			? await workspace.OpenSolutionAsync(path, cancellationToken: cancellationToken)
			: (await workspace.OpenProjectAsync(path, cancellationToken: cancellationToken)).Solution;

		foreach (var diagnostic in workspace.Diagnostics)
		{
			Console.Error.WriteLine($"warning: {diagnostic.Message}");
		}

		if (!solution.Projects.Any())
		{
			throw new CliException($"No projects could be loaded from '{path}'.");
		}

		await ReportCompilationErrorsAsync(solution, cancellationToken);

		return solution;
	}

	/// <summary>
	/// Warns about projects which don't compile, typically because they are not restored, as symbols can't be bound reliably in them.
	/// </summary>
	private static async Task ReportCompilationErrorsAsync(Solution solution, CancellationToken cancellationToken)
	{
		foreach (var project in solution.Projects)
		{
			if (await project.GetCompilationAsync(cancellationToken) is not { } compilation)
			{
				continue;
			}

			var errors = compilation.GetDeclarationDiagnostics(cancellationToken).Where(static d => d.Severity is DiagnosticSeverity.Error).ToList();
			if (errors is [var first, ..])
			{
				Console.Error.WriteLine($"warning: project '{project.Name}' has {errors.Count} compilation error(s), results may be incomplete. Make sure it is restored ('dotnet restore') and builds. First error: {first}");
			}
		}
	}

	/// <summary>
	/// Formats a path relative to the current directory when it is under it, otherwise keeps it absolute.
	/// </summary>
	public static string FormatPath(string path)
	{
		var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
		return relative switch
		{
			".." => path,
			_ when Path.IsPathRooted(relative) => path,
			_ when relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) => path,
			_ => relative,
		};
	}

	/// <summary>
	/// Whether a location is in a document of the solution, as opposed to metadata or source generated code, which are not editable.
	/// </summary>
	public static bool IsEditableSource(Location location, Solution solution) =>
		location is { IsInSource: true, SourceTree: { } tree } && solution.GetDocument(tree) is { } document and not SourceGeneratedDocument;

	/// <summary>
	/// Creates the source line of a location.
	/// </summary>
	public static async Task<SourceLine> CreateSourceLineAsync(Location location, string kind, CancellationToken cancellationToken)
	{
		var tree = location.SourceTree!;
		var text = await tree.GetTextAsync(cancellationToken);
		var position = text.Lines.GetLinePosition(location.SourceSpan.Start);

		return new SourceLine(
			Path: FormatPath(tree.FilePath),
			Line: position.Line + 1,
			Column: position.Character + 1,
			Text: text.Lines[position.Line].ToString(),
			Kind: kind
		);
	}

	/// <summary>
	/// Gets the span of a declaration including its documentation comment.
	/// </summary>
	public static TextSpan GetDeclarationSpan(SyntaxNode node)
	{
		var documentation = node.GetLeadingTrivia().Where(static t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)).ToList();
		var start = documentation is [var first, ..] ? first.SpanStart : node.SpanStart;
		return TextSpan.FromBounds(start, node.Span.End);
	}

	/// <summary>
	/// Gets the whole declaration of a declaring syntax, like the field declaration of a variable declarator.
	/// </summary>
	public static SyntaxNode GetDeclarationNode(SyntaxNode node) => node switch
	{
		VariableDeclaratorSyntax { Parent.Parent: (BaseFieldDeclarationSyntax or LocalDeclarationStatementSyntax) and var declaration } => declaration,
		_ => node,
	};

	/// <summary>
	/// Formats a source line as <c>path:line: [tag] text</c>.
	/// </summary>
	public static string FormatLine(SourceLine line, string? tag = null, bool trim = false)
	{
		var text = trim ? line.Text.Trim() : line.Text;
		return tag is null ? $"{line.Path}:{line.Line}: {text}" : $"{line.Path}:{line.Line}: [{tag}] {text}";
	}

	public static void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo) => Console.WriteLine(JsonSerializer.Serialize(value, typeInfo));

	/// <summary>
	/// Creates a description of a symbol for output.
	/// </summary>
	public static SymbolDescription Describe(ISymbol symbol) => new(
		Name: symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
		Kind: GetKindName(symbol),
		DocumentationId: symbol.GetDocumentationCommentId()
	);

	/// <summary>
	/// Gets a C# flavored name of the kind of a symbol.
	/// </summary>
	public static string GetKindName(ISymbol symbol) => symbol switch
	{
		INamedTypeSymbol { IsExtension: true } => "extension block",
		INamedTypeSymbol { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
		INamedTypeSymbol { IsRecord: true } => "record",
		INamedTypeSymbol { TypeKind: TypeKind.Class } => "class",
		INamedTypeSymbol { TypeKind: TypeKind.Struct } => "struct",
		INamedTypeSymbol { TypeKind: TypeKind.Interface } => "interface",
		INamedTypeSymbol { TypeKind: TypeKind.Enum } => "enum",
		INamedTypeSymbol { TypeKind: TypeKind.Delegate } => "delegate",
		INamedTypeSymbol type => type.TypeKind.ToString(),
		IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "constructor",
		IMethodSymbol { MethodKind: MethodKind.Destructor } => "finalizer",
		IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.BuiltinOperator } => "operator",
		IMethodSymbol { MethodKind: MethodKind.Conversion } => "conversion operator",
		IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "local function",
		IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove } => "accessor",
		IMethodSymbol => "method",
		IPropertySymbol { IsIndexer: true } => "indexer",
		IPropertySymbol => "property",
		IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enum member",
		IFieldSymbol { IsConst: true } => "constant",
		IFieldSymbol => "field",
		IEventSymbol => "event",
		ILocalSymbol => "local",
		IParameterSymbol => "parameter",
		ITypeParameterSymbol => "type parameter",
		INamespaceSymbol => "namespace",
		IRangeVariableSymbol => "range variable",
		IAliasSymbol => "alias",
		ILabelSymbol => "label",
		_ => symbol.Kind.ToString(),
	};
}

internal static class SymbolExtensions
{
	extension(ISymbol symbol)
	{
		/// <summary>
		/// Whether the symbol is an extension method in reduced form, or a member of an extension block.
		/// </summary>
		public bool IsExtensionMember() => symbol is IMethodSymbol { MethodKind: MethodKind.ReducedExtension } || symbol.ContainingType is { IsExtension: true };
	}
}

internal static class CommandExtensions
{
	extension(Command command)
	{
		/// <summary>
		/// Sets an action which runs on the loaded solution.
		/// </summary>
		public void SetSolutionAction(Option<string?> projectOption, Func<ParseResult, Solution, CancellationToken, Task> action) =>
			command.SetAction((parseResult, cancellationToken) => CommandSupport.RunAsync(
				async ct =>
				{
					using var workspace = MSBuildWorkspace.Create();
					var solution = await CommandSupport.LoadSolutionAsync(workspace, parseResult.GetValue(projectOption), ct);
					await action(parseResult, solution, ct);
				},
				cancellationToken
			));
	}
}
