using System.CommandLine;

using PeterJuhasz.Roslyn.Cli;

var root = new RootCommand("Roslyn-based code navigation and refactorings for AI workflows. Symbols can be addressed by fully qualified name, documentation comment ID, or source position (path:line:column).")
{
	FindReferencesCommand.Create(),
	RenameCommand.Create(),
	SymbolAtCommand.Create(),
	DescribeCommand.Create(),
	MembersCommand.Create(),
	OutlineCommand.Create(),
	SourceCommand.Create(),
	HierarchyCommands.CreateImplementations(),
	HierarchyCommands.CreateBases(),
	CallCommands.CreateCallers(),
	CallCommands.CreateCallees(),
	UnusedCommand.Create(),
};

return await root.Parse(args).InvokeAsync();
