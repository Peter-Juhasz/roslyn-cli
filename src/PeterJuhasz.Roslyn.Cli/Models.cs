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

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FindReferencesResult))]
[JsonSerializable(typeof(RenameResult))]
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
