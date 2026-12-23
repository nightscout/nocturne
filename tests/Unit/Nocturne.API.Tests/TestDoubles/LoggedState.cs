namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// The text of a log call's state, for a <c>Mock&lt;ILogger&gt;</c> matcher. Moq hands the matcher a state it
/// types as nullable, and a matcher is an expression tree, which cannot use <c>?.</c>.
/// </summary>
internal static class LoggedState
{
    public static string Text(object? state) => state?.ToString() ?? string.Empty;
}
