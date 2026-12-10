using System.CommandLine;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PeterJuhasz.Roslyn.Cli;

internal static class SymbolAtCommand
{
	private const int MaxExpressionLength = 200;

	public static Command Create()
	{
		var locationArgument = new Argument<string>("location")
		{
			Description = "Source position: 'path:line:column', 'path:line:name', 'path(line,column)', or 'path:line' for the symbol declared or used on that line.",
		};
		var projectOption = CommandSupport.CreateProjectOption();
		var formatOption = CommandSupport.CreateFormatOption();

		var command = new Command("symbol-at", "Show the symbol at a source position, like the exact overload called or the type behind 'var', and the type and conversion of the expression there. Prints the symbol's ID, which all commands accept.")
		{
			locationArgument,
			projectOption,
			formatOption,
		};

		command.SetSolutionAction(projectOption, async (parseResult, solution, cancellationToken) =>
		{
			var text = parseResult.GetValue(locationArgument)!;
			if (!SourcePosition.TryParse(text, out var position))
			{
				throw new CliException($"'{text}' is not a source position, expected 'path:line:column'.");
			}

			var match = await PositionResolver.ResolveAsync(solution, position, requireSymbol: false, cancellationToken);
			var expression = GetExpressionInfo(match, cancellationToken);
			var details = match.Symbol is { } symbol ? await DescribeCommand.BuildAsync(symbol, solution, cancellationToken) : null;
			if (details is null && expression is null)
			{
				throw new CliException($"No symbol or expression at {position} ('{match.Token.Text}').");
			}

			if (parseResult.GetValue(formatOption) is CommandSupport.JsonFormat)
			{
				CommandSupport.WriteJson(new SymbolAtResult(Symbol: details, Expression: expression), CliJsonContext.Output.SymbolAtResult);
				return;
			}

			if (expression is not null)
			{
				Console.WriteLine($"expression: {expression.Expression}");
				WriteIfNotNull("type", expression.Type);
				WriteIfNotNull("converted type", expression.ConvertedType);
				WriteIfNotNull("conversion", expression.Conversion);
				if (expression.CandidateReason is not null)
				{
					Console.WriteLine($"unresolved ({expression.CandidateReason}), candidates:");
					foreach (var candidate in expression.Candidates)
					{
						Console.WriteLine($"  {candidate.Name}");
					}
				}
			}

			if (details is not null)
			{
				if (expression is not null)
				{
					Console.WriteLine();
				}

				DescribeCommand.Write(details);
			}

			static void WriteIfNotNull(string label, string? value)
			{
				if (value is not null)
				{
					Console.WriteLine($"{label}: {value}");
				}
			}
		});

		return command;
	}

	private static ExpressionInfo? GetExpressionInfo(PositionMatch match, CancellationToken cancellationToken)
	{
		// widen from a name to the expression it is part of, like a member access, an invocation or an object creation
		var node = match.Token.Parent;
		while (node is { Parent: { } parent } && parent switch
		{
			MemberAccessExpressionSyntax access => access.Name == node,
			InvocationExpressionSyntax invocation => invocation.Expression == node,
			ObjectCreationExpressionSyntax creation => creation.Type == node,
			_ => false,
		})
		{
			node = parent;
		}

		if (node is not ExpressionSyntax expression)
		{
			return null;
		}

		var model = match.Model;
		var typeInfo = model.GetTypeInfo(expression, cancellationToken);
		var conversion = model.GetConversion(expression, cancellationToken);
		var symbolInfo = model.GetSymbolInfo(expression, cancellationToken);

		var text = String.Join(' ', expression.ToString().Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
		if (text.Length > MaxExpressionLength)
		{
			text = text[..MaxExpressionLength] + "…";
		}

		return new ExpressionInfo(
			Expression: text,
			Type: typeInfo.Type?.ToDisplayString(SymbolFormats.TypeName),
			ConvertedType: typeInfo.ConvertedType is { } converted && !SymbolEqualityComparer.IncludeNullability.Equals(typeInfo.Type, converted) ? converted.ToDisplayString(SymbolFormats.TypeName) : null,
			Conversion: conversion is { Exists: true, IsIdentity: false } ? DescribeConversion(conversion) : null,
			CandidateReason: symbolInfo is { Symbol: null, CandidateReason: not CandidateReason.None } ? symbolInfo.CandidateReason.ToString() : null,
			Candidates: [.. symbolInfo.CandidateSymbols.Select(CommandSupport.Describe)]
		);
	}

	private static string DescribeConversion(Microsoft.CodeAnalysis.CSharp.Conversion conversion)
	{
		var kind = conversion switch
		{
			{ IsUserDefined: true, MethodSymbol: { } method } => $"user-defined ({method.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)})",
			{ IsBoxing: true } => "boxing",
			{ IsUnboxing: true } => "unboxing",
			{ IsNullable: true } => "nullable",
			{ IsNumeric: true } => "numeric",
			{ IsEnumeration: true } => "enumeration",
			{ IsReference: true } => "reference",
			{ IsNullLiteral: true } => "null literal",
			{ IsDefaultLiteral: true } => "default literal",
			{ IsConstantExpression: true } => "constant expression",
			{ IsInterpolatedString: true } => "interpolated string",
			{ IsInterpolatedStringHandler: true } => "interpolated string handler",
			{ IsCollectionExpression: true } => "collection expression",
			{ IsTupleLiteralConversion: true } or { IsTupleConversion: true } => "tuple",
			{ IsAnonymousFunction: true } => "anonymous function",
			{ IsMethodGroup: true } => "method group",
			{ IsDynamic: true } => "dynamic",
			{ IsSwitchExpression: true } => "switch expression",
			{ IsConditionalExpression: true } => "conditional expression",
			{ IsPointer: true } => "pointer",
			{ IsStackAlloc: true } => "stackalloc",
			_ => "other",
		};

		return $"{(conversion.IsImplicit ? "implicit" : "explicit")} {kind}";
	}
}
