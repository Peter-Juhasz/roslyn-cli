using Microsoft.CodeAnalysis;

namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// Display formats of symbols.
/// </summary>
internal static class SymbolFormats
{
	/// <summary>
	/// The full declaration of a symbol with fully qualified types, like <c>public static int N.C.M(string? s, int x = 1)</c>.
	/// </summary>
	public static readonly SymbolDisplayFormat Signature = Create(SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces, includeContainingType: true);

	/// <summary>
	/// The declaration of a member within its type, with types qualified by their containing types only.
	/// </summary>
	public static readonly SymbolDisplayFormat Member = Create(SymbolDisplayTypeQualificationStyle.NameAndContainingTypes, includeContainingType: false);

	/// <summary>
	/// The name of a type, qualified with its namespace.
	/// </summary>
	public static readonly SymbolDisplayFormat TypeName = new(
		globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
		typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
		genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
		miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
	);

	private static SymbolDisplayFormat Create(SymbolDisplayTypeQualificationStyle typeQualificationStyle, bool includeContainingType) => new(
		globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
		typeQualificationStyle: typeQualificationStyle,
		genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints | SymbolDisplayGenericsOptions.IncludeVariance,
		memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility
			| SymbolDisplayMemberOptions.IncludeModifiers
			| SymbolDisplayMemberOptions.IncludeType
			| SymbolDisplayMemberOptions.IncludeParameters
			| SymbolDisplayMemberOptions.IncludeExplicitInterface
			| SymbolDisplayMemberOptions.IncludeConstantValue
			| SymbolDisplayMemberOptions.IncludeRef
			| (includeContainingType ? SymbolDisplayMemberOptions.IncludeContainingType : SymbolDisplayMemberOptions.None),
		delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
		extensionMethodStyle: SymbolDisplayExtensionMethodStyle.StaticMethod,
		parameterOptions: SymbolDisplayParameterOptions.IncludeExtensionThis
			| SymbolDisplayParameterOptions.IncludeParamsRefOut
			| SymbolDisplayParameterOptions.IncludeType
			| SymbolDisplayParameterOptions.IncludeName
			| SymbolDisplayParameterOptions.IncludeDefaultValue,
		propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
		localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeRef | SymbolDisplayLocalOptions.IncludeConstantValue,
		kindOptions: SymbolDisplayKindOptions.IncludeNamespaceKeyword | SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword,
		miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
	);
}
