using System.CommandLine;

using PeterJuhasz.Roslyn.Cli;

var root = new RootCommand("Roslyn-based code navigation and refactorings for AI workflows.")
{
	FindReferencesCommand.Create(),
	RenameCommand.Create(),
};

return await root.Parse(args).InvokeAsync();
