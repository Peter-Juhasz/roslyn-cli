# Roslyn CLI

A command line tool for semantic navigation and refactoring of C# code, built on [Roslyn](https://github.com/dotnet/roslyn) and made for AI agents. It works with symbols as the compiler sees them, not with text: it tells overloads apart, follows interfaces and overrides, and sees into referenced assemblies.

To teach an agent to use it, copy [agent-instructions.md](agent-instructions.md) into its instructions (`CLAUDE.md`, `AGENTS.md`, etc.).

## Build

Requires the .NET 11 SDK.

```powershell
dotnet publish src/PeterJuhasz.Roslyn.Cli -c Release -o <directory>
```

The output executable is `roslyn`. Add its directory to the `PATH` to call it from anywhere.

## Commands

| Command | Purpose |
| --- | --- |
| [`outline`](#outline) | Declarations in files, without bodies |
| [`source`](#source) | Source code of a symbol |
| [`describe`](#describe) | Signature, documentation and other details of a symbol |
| [`members`](#members) | Members of a type or namespace |
| [`symbol-at`](#symbol-at) | Symbol and expression type at a source position |
| [`find-references`](#find-references), `refs` | References of a symbol |
| [`callers`](#callers) | What calls a symbol |
| [`callees`](#callees) | What a symbol calls |
| [`implementations`](#implementations) | Implementations, derived types and overrides |
| [`bases`](#bases) | Base types, overridden and implemented members |
| [`unused`](#unused) | Symbols without references |
| [`rename`](#rename) | Rename a symbol with all of its references |

Only `rename` modifies files. Use `roslyn <command> --help` for the built-in help.

## Addressing symbols

Commands with a `<symbol>` argument accept any of these:

| Form | Example |
| --- | --- |
| Fully qualified name | `N.C`, `N.C.M` |
| Name with type parameters or parameter list | `N.C<T>.M(int, string)` |
| Constructor | `N.C.C`, `N.C.C(int)` |
| Indexer | `N.C.this[int]` |
| Documentation comment ID | `M:N.C.M(System.Int32)` |
| Position with a name on the line | `src/C.cs:12:M` |
| Position with a column | `src/C.cs:12:20`, `src/C.cs(12,20)` |
| Position of a line | `src/C.cs:12` |

- Lines and columns start at 1.
- Quote names which contain `<`, `>`, `(`, `)`, `` ` `` or spaces, as they have a meaning in shells.
- Locals and parameters can be addressed only by position.
- `path:line` is the type or member declared on the line, which can also be the line of its documentation comment or attributes. On other lines, it is the symbol declared there, or the only one used there. When there are more, like in `int x, y;`, the command fails and lists them with their columns.
- A name without a parameter list matches all overloads. `find-references`, `describe` and `source` process all of them, other commands fail and list the candidates with their IDs.

## Common options

| Option | Description |
| --- | --- |
| `-p`, `--project`, `--solution <path>` | Solution (`.sln`, `.slnx`) or project (`.csproj`) to load, or a directory to start the search from. Defaults to the nearest solution in the current or a parent directory, or the nearest project when there is no solution. Not available for `outline`, which doesn't load the solution. |
| `-f`, `--format <text\|json>` | Output format, `text` by default. |

## Output

- Results are written to the standard output, while summaries, warnings and errors to the standard error.
- Paths are relative to the current directory when they are under it, otherwise absolute.
- The exit code is `0` on success, even when there are no results, and `1` on errors, like when a symbol is not found or ambiguous.
- The solution must be restored (`dotnet restore`). Projects with compilation errors are reported as warnings, as results may be incomplete.

## Navigation

### outline

```
roslyn outline <paths>... [-f <text|json>]
```

Lists the namespaces, types and members declared in C# files with their line ranges and signatures. For directories, it includes all C# files in them, except `bin` and `obj`. It is fast, as it only parses the files.

```
> roslyn outline src/PeterJuhasz.Roslyn.Cli/WorkspaceLocator.cs
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:3-79: namespace PeterJuhasz.Roslyn.Cli
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:5-79:   internal static class WorkspaceLocator
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:14:     public static bool IsSolution(string path)
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:16-52:     public static string Resolve(string? explicitPath, string currentDirectory)
...
```

Ranges include documentation comments and attributes. The first line of a range addresses the symbol in other commands, like `roslyn source src/PeterJuhasz.Roslyn.Cli/WorkspaceLocator.cs:16`.

### source

```
roslyn source <symbol> [-p <path>] [-f <text|json>]
```

Prints the source code of a symbol with its documentation comment, attributes and line numbers. Prints all overloads and partial declarations.

```
> roslyn source PeterJuhasz.Roslyn.Cli.WorkspaceLocator.IsSolution
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:14-14
    14		public static bool IsSolution(string path) => SolutionExtensions.Contains(Path.GetExtension(path));
```

### describe

```
roslyn describe <symbol> [-p <path>] [-f <text|json>]
```

Prints the signature, kind, ID, assembly, declarations, base types, attributes, documentation and overloads of a symbol. Also works for symbols in referenced assemblies, like NuGet packages.

```
> roslyn describe PeterJuhasz.Roslyn.Cli.WorkspaceLocator.Resolve
public static string PeterJuhasz.Roslyn.Cli.WorkspaceLocator.Resolve(string? explicitPath, string currentDirectory)
kind: method
id: M:PeterJuhasz.Roslyn.Cli.WorkspaceLocator.Resolve(System.String,System.String)
assembly: roslyn 1.0.0.0
declared: src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:23
summary: Resolves the solution or project file.
...
```

### members

```
roslyn members <symbol> [--inherited] [--at <location>] [-p <path>] [-f <text|json>]
```

Lists the members of a type, or the types and namespaces in a namespace. Also works for referenced assemblies, where only public and protected members are listed.

| Option | Description |
| --- | --- |
| `--inherited` | Also list accessible members inherited from base types, or from base interfaces of an interface. |
| `--at <location>` | List what is accessible on the type at a source position (`path:line` or `path:line:column`), including inherited members and extension methods in scope. |

### symbol-at

```
roslyn symbol-at <location> [-p <path>] [-f <text|json>]
```

Shows the symbol at a source position, like the exact overload called, and the type and conversion of the expression there. The location is any of the position forms of [symbols](#addressing-symbols).

```
> roslyn symbol-at src/PeterJuhasz.Roslyn.Cli/WorkspaceLocator.cs:33:Contains
expression: SolutionExtensions.Contains(extension)
type: bool

public bool System.Collections.Frozen.FrozenSet<T>.Contains(T item)
kind: method
id: M:System.Collections.Frozen.FrozenSet`1.Contains(`0)
...
```

## Relationships

### find-references

```
roslyn find-references <symbol> [--include-declarations] [--access <read|write>] [--no-implicit] [-p <path>] [-f <text|json>]
```

Finds all references of a symbol, also available as `refs`. Lines are tagged with `[write]`, `[readwrite]`, `[implicit]` or `[declaration]` where it applies. References in source generated code are left out.

| Option | Description |
| --- | --- |
| `--include-declarations` | Also list the declarations of the symbol. Has no effect together with `--access`. |
| `--access <read\|write>` | Only list reads or writes of a field, property, event, local or parameter. References which do both, like `x++`, match either. |
| `--no-implicit` | Leave out references which don't spell out the name, like `foreach` calling `GetEnumerator`. |

```
> roslyn refs src/PeterJuhasz.Roslyn.Cli/WorkspaceLocator.cs:25:startDirectory --access write
src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:46: [write] 			startDirectory = fullPath;
```

### callers

```
roslyn callers <symbol> [-d <depth>] [-p <path>] [-f <text|json>]
```

Finds the members which call or use a symbol, with their call sites. Calls through a base or interface member are marked with `[indirect]`.

| Option | Description |
| --- | --- |
| `-d`, `--depth <depth>` | Levels of callers to follow, from 1 (default) to 10. |

### callees

```
roslyn callees <symbol> [-p <path>] [-f <text|json>]
```

Lists the methods, constructors, properties and events used in the body of a symbol, with their call sites. The symbol must be declared in source.

```
> roslyn callees PeterJuhasz.Roslyn.Cli.WorkspaceLocator.Resolve
System.IO.Path.GetFullPath(string, string)
  src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:29: var fullPath = Path.GetFullPath(explicitPath, currentDirectory);
System.IO.File.Exists(string?)
  src\PeterJuhasz.Roslyn.Cli\WorkspaceLocator.cs:30: if (File.Exists(fullPath))
...
```

### implementations

```
roslyn implementations <symbol> [-p <path>] [-f <text|json>]
```

Finds implementations and derived interfaces of an interface, derived classes of a class, implementations of an interface member, and overrides of a virtual or abstract member. Types are followed transitively.

```
> roslyn implementations PeterJuhasz.Roslyn.Cli.SymbolQuery
src\PeterJuhasz.Roslyn.Cli\SymbolResolver.cs:235: [derived class] internal sealed record DocumentationIdQuery(string Id) : SymbolQuery
...
```

### bases

```
roslyn bases <symbol> [-p <path>] [-f <text|json>]
```

The opposite of `implementations`: lists the base classes and all interfaces of a type, or the members a member overrides and implements.

```
> roslyn bases PeterJuhasz.Roslyn.Cli.DocumentationIdQuery
src\PeterJuhasz.Roslyn.Cli\SymbolResolver.cs:72: [base class] internal abstract record SymbolQuery
[base class] object (System.Runtime)
...
```

### unused

```
roslyn unused [<scope>] [--include-public] [-p <path>] [-f <text|json>]
```

Finds types and members which are not referenced in the solution, except from their own declaration. The scope is a C# file, a namespace or a type, or the whole solution by default.

Overrides, interface implementations, entry points and symbols with attributes are skipped, as these are often used implicitly. Symbols used only through reflection may still be listed, so check the results before deleting anything.

| Option | Description |
| --- | --- |
| `--include-public` | Also check public and protected symbols, which may be used outside of the solution. |

## Refactoring

### rename

```
roslyn rename <symbol> <new-name> [--include-overloads] [--in-comments] [--in-strings] [--rename-file] [--dry-run] [-p <path>] [-f <text|json>]
```

Renames a symbol declared in source with all of its references, and prints the changed lines. **Writes the files immediately, unless `--dry-run` is set.**

| Option | Description |
| --- | --- |
| `--include-overloads` | Rename all overloads of a method. |
| `--in-comments` | Also rename occurrences in comments. |
| `--in-strings` | Also rename occurrences in string literals. |
| `--rename-file` | Rename the file of a type, when its name matches the name of the type. |
| `--dry-run` | Print the changes without writing them to disk. |

```
> roslyn rename PeterJuhasz.Roslyn.Cli.CommandSupport.FormatPath DisplayPath --dry-run
src\PeterJuhasz.Roslyn.Cli\CommandSupport.cs:112: 	public static string DisplayPath(string path)
src\PeterJuhasz.Roslyn.Cli\CommandSupport.cs:140: 			Path: DisplayPath(tree.FilePath),
...
Would rename M:PeterJuhasz.Roslyn.Cli.CommandSupport.FormatPath(System.String) to 'DisplayPath': 7 line(s) in 4 file(s).
```
