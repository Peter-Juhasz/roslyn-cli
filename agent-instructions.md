For C# code, prefer the `roslyn` CLI over text search and manual renames. `<symbol>`: `'N.C.M(int)'`, `'M:N.C.M(System.Int32)'`, `path:line` (of its declaration), `path:line:name` or `path:line:column`. All but `outline` accept `-p <sln|csproj>` (default: nearest).

- `roslyn outline <file|dir>...` – declarations with line ranges
- `roslyn source <symbol>` – source code
- `roslyn describe <symbol>` – signature, docs, overloads; also for referenced assemblies
- `roslyn members <type|namespace> [--inherited] [--at path:line]` – members; `--at`: accessible there, with extensions
- `roslyn symbol-at <path:line:name>` – resolved overload, expression type
- `roslyn refs <symbol> [--access read|write] [--include-declarations] [--no-implicit]` – references
- `roslyn callers <symbol> [-d <1-10>]` – callers, as a tree
- `roslyn callees <symbol>` – what it calls
- `roslyn implementations <symbol>` – implementations, derived types, overrides
- `roslyn bases <symbol>` – base types, overridden and implemented members
- `roslyn unused [file|namespace|type] [--include-public]` – unreferenced symbols
- `roslyn rename <symbol> <new-name> [--dry-run] [--include-overloads] [--rename-file] [--in-comments] [--in-strings]` – rename everywhere, writes files
