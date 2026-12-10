using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// A resolved symbol.
/// </summary>
internal sealed record SymbolDescription(string Name, string Kind, string? DocumentationId);

/// <summary>
/// A line of source code, at a 1-based line and column.
/// </summary>
internal sealed record SourceLine(string Path, int Line, int Column, string Text, string Kind);

/// <summary>
/// A file that was renamed together with the symbol.
/// </summary>
internal sealed record RenamedFile(string OldPath, string NewPath);

internal sealed record FindReferencesResult(IReadOnlyList<SymbolDescription> Symbols, IReadOnlyList<SourceLine> References);

internal sealed record RenameResult(SymbolDescription Symbol, string NewName, bool DryRun, IReadOnlyList<string> ChangedFiles, IReadOnlyList<RenamedFile> RenamedFiles, IReadOnlyList<SourceLine> ChangedLines);

/// <summary>
/// A named part of a documentation comment, like a parameter.
/// </summary>
internal sealed record NamedText(string Name, string Text);

/// <summary>
/// The documentation comment of a symbol, as plain text.
/// </summary>
internal sealed record Documentation(string? Summary, IReadOnlyList<NamedText> TypeParameters, IReadOnlyList<NamedText> Parameters, string? Returns, string? Remarks, IReadOnlyList<NamedText> Exceptions);

/// <summary>
/// Everything known about a symbol.
/// </summary>
internal sealed record SymbolDetails(
	string Signature,
	string Kind,
	string? DocumentationId,
	string? Assembly,
	string? AssemblyPath,
	IReadOnlyList<SourceLine> Declarations,
	string? BaseType,
	IReadOnlyList<string> Interfaces,
	IReadOnlyList<string> Attributes,
	Documentation? Documentation,
	IReadOnlyList<SymbolDescription> Overloads
);

/// <summary>
/// The semantics of the expression at a source position.
/// </summary>
internal sealed record ExpressionInfo(string Expression, string? Type, string? ConvertedType, string? Conversion, string? CandidateReason, IReadOnlyList<SymbolDescription> Candidates);

internal sealed record SymbolAtResult(SymbolDetails? Symbol, ExpressionInfo? Expression);

/// <summary>
/// A member of a type.
/// </summary>
internal sealed record MemberEntry(string Signature, string Kind, string? DocumentationId, string ContainingType, string? Path, int? Line, bool IsInherited, bool IsExtension);

internal sealed record MembersResult(SymbolDescription Symbol, IReadOnlyList<MemberEntry> Members);

/// <summary>
/// A declaration in a file, with 1-based line range.
/// </summary>
internal sealed record OutlineEntry(string Path, int StartLine, int EndLine, int Depth, string Kind, string Signature);

/// <summary>
/// The source code of a declaration, with 1-based line range.
/// </summary>
internal sealed record SourceBlock(string Path, int StartLine, int EndLine, string Text);

internal sealed record SourceResult(SymbolDescription Symbol, IReadOnlyList<SourceBlock> Declarations);

/// <summary>
/// A symbol related to another one, like an implementation or a base type.
/// </summary>
internal sealed record RelatedSymbol(SymbolDescription Symbol, string Relation, SourceLine? Declaration, string? Assembly);

internal sealed record RelatedSymbolsResult(SymbolDescription Symbol, IReadOnlyList<RelatedSymbol> Results);

/// <summary>
/// A caller of a symbol, with its call sites and its own callers.
/// </summary>
internal sealed record CallerNode(SymbolDescription Symbol, bool IsDirect, IReadOnlyList<SourceLine> CallSites, IReadOnlyList<CallerNode> Callers);

internal sealed record CallersResult(SymbolDescription Symbol, IReadOnlyList<CallerNode> Callers);

/// <summary>
/// A symbol called by another one, with its call sites.
/// </summary>
internal sealed record CalleeEntry(SymbolDescription Symbol, IReadOnlyList<SourceLine> CallSites);

internal sealed record CalleesResult(SymbolDescription Symbol, IReadOnlyList<CalleeEntry> Callees);

/// <summary>
/// A symbol without references.
/// </summary>
internal sealed record UnusedSymbol(SymbolDescription Symbol, SourceLine Declaration);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FindReferencesResult))]
[JsonSerializable(typeof(RenameResult))]
[JsonSerializable(typeof(SymbolAtResult))]
[JsonSerializable(typeof(IReadOnlyList<SymbolDetails>))]
[JsonSerializable(typeof(MembersResult))]
[JsonSerializable(typeof(IReadOnlyList<OutlineEntry>))]
[JsonSerializable(typeof(IReadOnlyList<SourceResult>))]
[JsonSerializable(typeof(RelatedSymbolsResult))]
[JsonSerializable(typeof(CallersResult))]
[JsonSerializable(typeof(CalleesResult))]
[JsonSerializable(typeof(IReadOnlyList<UnusedSymbol>))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
	/// <summary>
	/// Keeps source code readable in the output, instead of escaping characters like <c>&lt;</c> and <c>&gt;</c>.
	/// </summary>
	public static CliJsonContext Output { get; } = new(new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	});
}
