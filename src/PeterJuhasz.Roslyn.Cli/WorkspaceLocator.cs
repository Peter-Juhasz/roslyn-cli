using System.Collections.Frozen;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Finds the solution or project file to load.
/// </summary>
internal static class WorkspaceLocator
{
	private static readonly FrozenSet<string> SolutionExtensions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, ".sln", ".slnx");

	private static readonly FrozenSet<string> ProjectExtensions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, ".csproj");

	public static bool IsSolution(string path) => SolutionExtensions.Contains(Path.GetExtension(path));

	/// <summary>
	/// Resolves the solution or project file.
	/// </summary>
	/// <param name="explicitPath">A solution or project file, or a directory to start the search from. When <see langword="null"/>, the search starts from <paramref name="currentDirectory"/>.</param>
	/// <param name="currentDirectory">The directory to start the search from, when no path is given.</param>
	/// <returns>The full path of the solution or project file.</returns>
	/// <exception cref="CliException">The file does not exist, or none or more than one candidate was found.</exception>
	public static string Resolve(string? explicitPath, string currentDirectory)
	{
		var startDirectory = currentDirectory;

		if (explicitPath is not null)
		{
			var fullPath = Path.GetFullPath(explicitPath, currentDirectory);
			if (File.Exists(fullPath))
			{
				var extension = Path.GetExtension(fullPath);
				if (!SolutionExtensions.Contains(extension) && !ProjectExtensions.Contains(extension))
				{
					throw new CliException($"'{explicitPath}' is not a supported solution or project file. Supported extensions: {String.Join(", ", SolutionExtensions.Concat(ProjectExtensions))}.");
				}

				return fullPath;
			}

			if (!Directory.Exists(fullPath))
			{
				throw new CliException($"Solution or project file '{explicitPath}' does not exist.");
			}

			startDirectory = fullPath;
		}

		return FindNearest(startDirectory, SolutionExtensions, "solution")
			?? FindNearest(startDirectory, ProjectExtensions, "project")
			?? throw new CliException($"No solution or project file found in '{startDirectory}' or any of its parent directories. Specify one with --project.");
	}

	private static string? FindNearest(string startDirectory, FrozenSet<string> extensions, string kind)
	{
		for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
		{
			var candidates = directory.EnumerateFiles()
				.Where(f => extensions.Contains(f.Extension))
				.Select(static f => f.FullName)
				.Order(StringComparer.OrdinalIgnoreCase)
				.ToList();

			switch (candidates)
			{
				case []:
					continue;

				case [var single]:
					return single;

				default:
					throw new CliException($"Multiple {kind} files found in '{directory.FullName}', specify one with --project:{Environment.NewLine}{String.Join(Environment.NewLine, candidates.Select(static c => "  " + c))}");
			}
		}

		return null;
	}
}
