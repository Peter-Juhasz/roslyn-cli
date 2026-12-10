namespace PeterJuhasz.Roslyn.Cli;

/// <summary>
/// An expected failure which is reported to the user as an error message, without a stack trace.
/// </summary>
internal sealed class CliException(string message) : Exception(message);
