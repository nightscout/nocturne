namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Unified attribute for connector configuration properties.
///     Combines environment variable mapping, Aspire parameters, and validation
///     into a single attribute.
/// </summary>
/// <remarks>
///     This attribute replaces the need for multiple attributes:
///     - [EnvironmentVariable]
///     - [AspireParameter]
///     - [Required]
///     - [Secret]
///     - [ConfigSchema]
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public class ConnectorPropertyAttribute : Attribute
{
    /// <summary>
    ///     Sentinel value indicating that MinValue or MaxValue is not set.
    /// </summary>
    private const int NotSet = int.MinValue;

    /// <summary>
    ///     Creates a new ConnectorPropertyAttribute with the configuration key.
    /// </summary>
    /// <param name="key">
    ///     The configuration key used for identification and JSON binding.
    /// </param>
    public ConnectorPropertyAttribute(ConnectorPropertyKey key)
    {
        Key = key;
    }

    /// <summary>
    ///     The configuration key enum value.
    /// </summary>
    public ConnectorPropertyKey Key { get; }

    /// <summary>
    ///     The environment variable name suffix (without CONNECT_ prefix).
    ///     If not specified, derived from Key enum name in SCREAMING_SNAKE_CASE.
    ///     Example: "USERNAME" becomes CONNECT_{CONNECTOR}_USERNAME
    /// </summary>
    public string? EnvVarSuffix { get; set; }

    /// <summary>
    ///     Whether this property is required. Defaults to false.
    /// </summary>
    public bool Required { get; set; }

    /// <summary>
    ///     Whether this property contains sensitive data (passwords, tokens, etc.).
    ///     Secret properties are encrypted when stored and masked in logs.
    /// </summary>
    public bool Secret { get; set; }

    /// <summary>
    ///     Whether this property is hidden from the configuration UI. Hidden properties are still
    ///     bound from config and usable as an advanced override, but are not rendered as a form
    ///     field — used for values the connector derives automatically (e.g. an auto-discovered id).
    /// </summary>
    public bool Hidden { get; set; }

    /// <summary>
    ///     The property whose value decides whether this one applies, named by its key. Set together
    ///     with <see cref="VisibleWhenValues"/>: the property is shown, and if <see cref="Required"/>
    ///     is demanded, only while the master property holds one of those values. A connector whose
    ///     regions or modes need different credentials declares each credential against the mode it
    ///     belongs to instead of asking for all of them at once.
    /// </summary>
    public ConnectorPropertyKey VisibleWhen { get; set; }

    /// <summary>The master property values (compared without case) under which this property applies.</summary>
    public string[]? VisibleWhenValues { get; set; }

    /// <summary>Whether this property applies only under some values of another.</summary>
    public bool HasVisibilityCondition => VisibleWhenValues is { Length: > 0 };

    /// <summary>
    ///     Whether the property applies given the master property's current value. A property
    ///     without a condition always applies; with one, a null master value never satisfies it.
    /// </summary>
    public bool AppliesFor(object? masterValue)
    {
        if (!HasVisibilityCondition) return true;
        var text = masterValue?.ToString();
        return text is not null && VisibleWhenValues!.Any(v => string.Equals(v, text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Default value if not specified in configuration.
    /// </summary>
    public string? DefaultValue { get; set; }

    /// <summary>
    ///     Allowed enum values for string properties.
    ///     Example: new[] { "US", "EU" }
    /// </summary>
    public string[]? AllowedValues { get; set; }

    /// <summary>
    ///     The only values a numeric property takes, offered as a choice in place of a free number.
    /// </summary>
    public int[]? AllowedNumbers { get; set; }

    /// <summary>
    ///     Minimum value for numeric properties. Use NotSet if not applicable.
    /// </summary>
    public int MinValue { get; set; } = NotSet;

    /// <summary>
    ///     Maximum value for numeric properties. Use NotSet if not applicable.
    /// </summary>
    public int MaxValue { get; set; } = NotSet;

    /// <summary>
    ///     Helper to check if MinValue is set.
    /// </summary>
    public bool HasMinValue => MinValue != NotSet;

    /// <summary>
    ///     Helper to check if MaxValue is set.
    /// </summary>
    public bool HasMaxValue => MaxValue != NotSet;

    /// <summary>
    ///     Format hint for string validation (e.g., "uri", "email").
    /// </summary>
    public string? Format { get; set; }

    /// <summary>
    ///     Whether turning this boolean on makes Nocturne send the tenant's records to the
    ///     connector's destination. A delegated credential may not turn it on
    ///     (<see cref="Services.DelegatedConfigurationGuard"/>).
    /// </summary>
    public bool SendsRecords { get; set; }

    /// <summary>
    ///     The name of the secret property this property does nothing without. A form says so when this
    ///     property is on and that secret is not stored.
    /// </summary>
    public string? NeedsSecret { get; set; }

    /// <summary>
    ///     Whether the connector sends this value in a request header, which holds it to
    ///     <see cref="Utilities.ConnectorHeaderValue"/>.
    /// </summary>
    public bool SentInHeader { get; set; }

    /// <summary>
    ///     Whether the value is bound without the spaces, tabs and line breaks around it
    ///     (<see cref="Utilities.ConnectorHeaderValue.Trim"/>). <see cref="SentInHeader"/> implies it.
    ///     Set alone on a value the connector sends in a header that no person types, so no save
    ///     refuses it.
    /// </summary>
    public bool TrimmedWhenBound { get; set; }

    /// <summary>
    ///     Whether the connector, given a blank address here, uses another address the tenant named. A
    ///     stored address Nocturne cannot read is then read as blank. Without it the connector stops
    ///     (<see cref="Models.BaseConnectorConfiguration.UnreadableAddresses"/>), because a blank can
    ///     send it to a host the tenant did not name.
    /// </summary>
    public bool BlankFallsBackToTenantAddress { get; set; }

    public string GetKeyName() => Key.ToString();

    /// <summary>
    ///     <see cref="EnvVarSuffix"/> when set, else <see cref="Key"/> in SCREAMING_SNAKE_CASE.
    /// </summary>
    public string GetEnvVarSuffix()
    {
        if (!string.IsNullOrEmpty(EnvVarSuffix))
            return EnvVarSuffix;

        return ToScreamingSnakeCase(Key.ToString());
    }

    /// <returns>e.g. <c>CONNECT_DEXCOM_USERNAME</c> for <c>DEXCOM</c>.</returns>
    public string GetFullEnvVarName(string connectorPrefix)
    {
        return $"CONNECT_{connectorPrefix}_{GetEnvVarSuffix()}";
    }

    /// <param name="connectorPrefix">Lowercase, e.g. <c>dexcom</c>.</param>
    /// <returns>e.g. <c>dexcom-username</c>.</returns>
    public string GetAspireParameterName(string connectorPrefix)
    {
        return $"{connectorPrefix}-{Key.ToString().ToLowerInvariant()}";
    }

    private static string ToScreamingSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = new System.Text.StringBuilder();
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (char.IsUpper(c) && i > 0)
                result.Append('_');
            result.Append(char.ToUpperInvariant(c));
        }
        return result.ToString();
    }
}
