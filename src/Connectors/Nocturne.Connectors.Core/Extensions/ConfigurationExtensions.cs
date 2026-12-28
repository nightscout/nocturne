using System.ComponentModel;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Attribute to map configuration properties to environment variables
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class EnvironmentVariableAttribute(string name) : Attribute
{
    /// <summary>
    ///     The environment variable name to bind from
    /// </summary>
    public string Name { get; } = name;
}

/// <summary>
///     Extension methods for simplified connector configuration binding
/// </summary>
public static class ConfigurationExtensions
{
    /// <summary>
    ///     Binds environment variables to properties marked with [EnvironmentVariable] attribute
    /// </summary>
    private static void BindEnvironmentVariables(IConfiguration configuration, SettingWriter settings)
    {
        foreach (var property in settings.Properties)
        {
            var envVarAttribute = property.GetCustomAttribute<EnvironmentVariableAttribute>();
            if (envVarAttribute == null)
                continue;

            settings.Set(property, envVarAttribute.Name, configuration[envVarAttribute.Name]);
        }
    }

    /// <summary>
    ///     Binds configuration section values to properties using [AspireParameter] or [ConnectorProperty] attributes.
    ///     This handles the mapping between JSON keys (e.g., "Username") and C# property names (e.g., "LibreUsername").
    /// </summary>
    private static void BindFromAttributes(IConfigurationSection section, SettingWriter settings)
    {
        if (!section.Exists())
            return;

        foreach (var property in settings.Properties)
        {
            string? configKey = null;
            string? defaultValue = null;

            // Check for new [ConnectorProperty] attribute first
            var connectorProp = property.GetCustomAttribute<ConnectorPropertyAttribute>();
            if (connectorProp != null)
            {
                configKey = connectorProp.GetKeyName();
                defaultValue = connectorProp.DefaultValue;
            }
            else
            {
                // Fall back to legacy [AspireParameter] attribute
                var aspireAttr = property.GetCustomAttribute<AspireParameterAttribute>();
                if (aspireAttr != null)
                {
                    configKey = aspireAttr.ConfigPath;
                    defaultValue = aspireAttr.DefaultValue;
                }
            }

            if (configKey == null)
                continue;

            var configValue = section[configKey];

            // Use default value if config value is empty
            if (string.IsNullOrEmpty(configValue) && !string.IsNullOrEmpty(defaultValue))
                configValue = defaultValue;

            settings.Set(property, section.GetSection(configKey).Path, configValue);
        }
    }

    /// <summary>
    ///     The prefixes of the <c>CONNECT_{prefix}_*</c> variables that are bound, the one that wins first: the
    ///     <see cref="ConnectorRegistrationAttribute.EnvironmentPrefix"/> the settings schema names, or one read off
    ///     the name of a connector without a registration, then the
    ///     <see cref="ConnectorRegistrationAttribute.LegacyEnvironmentPrefix"/>.
    /// </summary>
    private static string[] VariablePrefixes(ConnectorRegistrationAttribute? registration, string connectorName)
    {
        var prefix = registration?.EnvironmentPrefix
            ?? connectorName.ToUpperInvariant()
                .Replace("LINKUP", "")  // LibreLinkUp -> LIBRE
                .Replace(" ", "_");
        return registration?.LegacyEnvironmentPrefix is { } legacy ? [prefix, legacy] : [prefix];
    }

    private static readonly PropertyInfo EnabledProperty =
        typeof(BaseConnectorConfiguration).GetProperty(nameof(BaseConnectorConfiguration.Enabled))!;

    /// <summary>The variables that turn a connector on or off, the one that wins first (<see cref="VariablePrefixes"/>).</summary>
    private static IEnumerable<string> EnabledVariables(string connectorName)
    {
        var property = EnabledProperty.GetCustomAttribute<ConnectorPropertyAttribute>()!;
        return VariablePrefixes(ConnectorMetadataService.GetRegistrationByConnectorId(connectorName), connectorName)
            .Select(property.GetFullEnvVarName);
    }

    /// <summary>A variable's flag, or <c>null</c> when it is absent, empty or no flag, which leaves the sections in charge.</summary>
    private static bool? VariableFlag(string? text) =>
        !string.IsNullOrEmpty(text) && ConnectorSettingText.TryRead(typeof(bool), text, out var value) ? value is true : null;

    /// <summary>
    ///     Binds environment variables to properties using [ConnectorProperty] attribute.
    /// </summary>
    private static void BindFromConnectorProperties(IConfiguration configuration, SettingWriter settings, string connectorPrefix)
    {
        foreach (var property in settings.Properties)
        {
            var connectorProp = property.GetCustomAttribute<ConnectorPropertyAttribute>();
            if (connectorProp == null)
                continue;

            // Build full environment variable name: CONNECT_{PREFIX}_{SUFFIX}
            var envVarName = connectorProp.GetFullEnvVarName(connectorPrefix);
            settings.Set(property, envVarName, configuration[envVarName]);
        }
    }

    /// <summary>
    ///     Writes settings onto a configuration. A text its property cannot take leaves the property as
    ///     it was and puts the setting's key in <see cref="Refused"/>. An empty text is no setting.
    /// </summary>
    private sealed class SettingWriter(BaseConnectorConfiguration config)
    {
        private readonly HashSet<string> _refused = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<string> Refused => _refused;

        /// <summary>The settings of the connector's own type, whatever type the caller holds it as.</summary>
        public PropertyInfo[] Properties { get; } =
            config.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);

        public void Set(PropertyInfo property, string key, string? text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            var type = property.PropertyType;
            if (type == typeof(string))
                property.SetValue(config, ConnectorConfigurationBinder.Bound(property, text));
            else if (type == typeof(int) || type == typeof(bool) || type == typeof(double) || type.IsEnum)
            {
                if (ConnectorSettingText.TryRead(type, text, out var value))
                    property.SetValue(config, value);
                else
                    _refused.Add(key);
            }
        }

        /// <summary>
        ///     Binds <paramref name="section"/> with <see cref="ConfigurationBinder"/>, which throws on a
        ///     text it cannot convert and reads no decimal comma. It is given such a setting's readable
        ///     form instead: the number, or the value the property already has. It binds a copy of the
        ///     section, because a configuration chained to it drops its nulls and stays subscribed to its
        ///     reloads.
        /// </summary>
        public void BindSection(IConfigurationSection section)
        {
            var readable = new Dictionary<string, string?>();
            foreach (var property in Properties)
            {
                var type = property.PropertyType;
                var converter = TypeDescriptor.GetConverter(type);
                if (property.GetMethod is not { IsPublic: true }
                    || !converter.CanConvertFrom(typeof(string))
                    || section[property.Name] is not { } text
                    || (text.Length == 0 && Nullable.GetUnderlyingType(type) is not null))
                    continue;

                if (!ConnectorSettingText.TryRead(type, text, out var value))
                {
                    value = property.Name == nameof(BaseConnectorConfiguration.Enabled) && SectionFlag(text) is { } flag
                        ? flag
                        : property.GetValue(config);
                    if (text.Length > 0)
                        _refused.Add(section.GetSection(property.Name).Path);
                }
                else if (!ConnectorSettingText.IsFloatingPoint(type))
                    continue;

                readable[property.Name] = converter.ConvertToInvariantString(value);
            }

            var source = new ConfigurationBuilder()
                .AddInMemoryCollection(section.AsEnumerable(makePathsRelative: true))
                .AddInMemoryCollection(readable)
                .Build();
            try
            {
                source.Bind(config);
            }
            catch (InvalidOperationException)
            {
                // The binder's message quotes the text, which can be a secret.
                throw new InvalidOperationException($"A nested setting of {section.Path} cannot be read.");
            }
        }
    }

    /// <summary>
    ///     A section's <c>Enabled</c>, or <c>null</c> when it is absent or empty. It is how an instance
    ///     turns a connector off, so a text that is no flag counts as <c>false</c>.
    /// </summary>
    private static bool? SectionFlag(string? text) =>
        string.IsNullOrEmpty(text) ? null : ConnectorSettingText.TryRead(typeof(bool), text, out var value) && value is true;

    extension(IConfiguration configuration)
    {
        /// <summary>
        ///     The <c>Connectors:{<paramref name="name"/>}</c> section, preferring the
        ///     <c>Parameters:</c>-prefixed copy Aspire writes.
        /// </summary>
        /// <param name="name">A connector name, or <c>Settings</c> for the shared defaults</param>
        public IConfigurationSection ConnectorSection(string name)
        {
            var parameterised = configuration.GetSection($"Parameters:Connectors:{name}");
            return parameterised.Exists()
                ? parameterised
                : configuration.GetSection($"Connectors:{name}");
        }

        /// <summary>
        ///     The defaults every connector inherits before its own section is applied.
        /// </summary>
        public IConfigurationSection GlobalConnectorSettings => configuration.ConnectorSection("Settings");

        /// <summary>
        ///     Whether configuration enables the named connector, or <c>null</c> when neither its
        ///     variable, its own section nor the shared defaults say so: the value
        ///     <see cref="BindConnectorConfiguration"/> binds. Callers own the default: installation and
        ///     polling treat silence as enabled, the health surface reports it as unconfigured.
        /// </summary>
        public bool? ConnectorEnabled(string name) =>
            EnabledVariables(name)
                .Select(variable => VariableFlag(configuration[variable]))
                .FirstOrDefault(flag => flag is not null)
            ?? SectionFlag(configuration.ConnectorSection(name)["Enabled"])
            ?? SectionFlag(configuration.GlobalConnectorSettings["Enabled"]);

        /// <summary>
        ///     Binds connector configuration in increasing order of precedence: the defaults every
        ///     connector shares (<c>Connectors:Settings</c>), the connector's own section, then
        ///     environment variables.
        /// </summary>
        /// <param name="config">The configuration the sections are bound onto.</param>
        /// <param name="connectorName">The connector name (e.g., "Glooko", "Dexcom")</param>
        /// <returns>
        ///     The keys of the settings whose text the connector cannot read, for the caller to log
        ///     (<see cref="RefusedConnectorSettings"/>). Each is left as it was, but a section's
        ///     <c>Enabled</c>, which becomes <c>false</c>.
        /// </returns>
        public IReadOnlyCollection<string> BindConnectorConfiguration(BaseConnectorConfiguration config, string connectorName)
        {
            var enabled = configuration.ConnectorEnabled(connectorName) ?? config.Enabled;
            var settings = new SettingWriter(config);
            settings.BindSection(configuration.GlobalConnectorSettings);

            var section = configuration.ConnectorSection(connectorName);

            // First use standard Bind for properties with matching names
            settings.BindSection(section);

            // Then use [ConnectorProperty] or [AspireParameter] attributes for properties
            // with different names (e.g., JSON "Username" → C# property "LibreUsername")
            BindFromAttributes(section, settings);

            // Bind TimezoneOffset from environment variable (set by Aspire)
            settings.Set(
                typeof(BaseConnectorConfiguration).GetProperty(nameof(BaseConnectorConfiguration.TimezoneOffset))!,
                "TimezoneOffset",
                configuration["TimezoneOffset"]);

            // Bind connector-specific environment variables using [ConnectorProperty] attribute; the later prefix wins
            var registration = ConnectorRegistrationAttribute.Find(config.GetType());
            foreach (var prefix in VariablePrefixes(registration, connectorName).Reverse())
                BindFromConnectorProperties(configuration, settings, prefix);

            // Also support legacy [EnvironmentVariable] attribute
            BindEnvironmentVariables(configuration, settings);

            // The binder reads a null in a section as false, and a null says nothing.
            config.Enabled = enabled;

            return settings.Refused;
        }
    }
}
