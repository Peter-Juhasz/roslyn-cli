using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Options and plumbing shared by all commands.
/// </summary>
internal static class CommandSupport
{
	public const string TextFormat = "text";

	public const string JsonFormat = "json";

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
	/// Creates a description of a symbol for output.
	/// </summary>
	public static SymbolDescription Describe(ISymbol symbol) => new(
		Name: symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
		Kind: symbol.Kind.ToString(),
		DocumentationId: symbol.GetDocumentationCommentId()
	);
}
