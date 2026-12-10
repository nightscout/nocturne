using System.Diagnostics.CodeAnalysis;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     The value a connector sends in a request header: visible ASCII and spaces alone. That is the
///     field value of RFC 9110 section 5.5 without the tab, which the section allows only as
///     whitespace between visible characters, and without the octets above ASCII, which it keeps
///     only for older senders.
/// </summary>
/// <remarks>
///     A setting a person types that is sent as typed declares it
///     (<see cref="Extensions.ConnectorPropertyAttribute.SentInHeader"/>). It is saved and bound
///     without the whitespace around it (<see cref="Trim"/>, through
///     <see cref="Services.ConnectorConfigurationBinder"/>), a save refuses a value that is then
///     outside the rule, and a sync does not start with one. A connector client sends no request
///     that holds a value outside the rule, whatever supplied it
///     (<see cref="Services.HeaderValueGuardHandler"/>).
/// </remarks>
public static class ConnectorHeaderValue
{
    /// <summary>What a person does about a setting outside the rule, for a message they read.</summary>
    public const string Remedy =
        "Use only the letters A to Z, digits, spaces and the symbols on a US keyboard. Remove tabs and line breaks.";

    /// <summary>The refusal of a saved setting outside the rule, shown below that setting.</summary>
    public const string SaveRefusal = "This value has a character that Nocturne cannot send. " + Remedy;

    public static bool Carries(ReadOnlySpan<char> value) => !value.ContainsAnyExceptInRange(' ', '~');

    /// <summary>
    ///     <paramref name="value"/> without the spaces, tabs and line breaks around it. A paste or a
    ///     script adds them, and they are no part of a credential.
    /// </summary>
    [return: NotNullIfNotNull(nameof(value))]
    public static string? Trim(string? value) => value?.Trim(' ', '\t', '\r', '\n');
}
