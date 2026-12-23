using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>Reads the text of a connector setting, from a section or an environment variable.</summary>
public static class ConnectorSettingText
{
    /// <summary>
    ///     Reads a setting's text as <paramref name="type"/>: a floating-point number by
    ///     <see cref="SourceNumber.TryParse"/>, any other type as <see cref="ConfigurationBinder"/>
    ///     converts it, but only to a defined member of an enum.
    /// </summary>
    public static bool TryRead(Type type, string text, out object? value)
    {
        value = null;
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target.IsEnum)
            return Enum.TryParse(target, text, ignoreCase: true, out value) && Enum.IsDefined(target, value);

        if (IsFloatingPoint(target))
        {
            if (!SourceNumber.TryParse(text, out var number))
                return false;

            text = number.ToString(CultureInfo.InvariantCulture);
        }

        var converter = TypeDescriptor.GetConverter(target);
        if (!converter.IsValid(text))
            return false;

        value = converter.ConvertFromInvariantString(text);
        return true;
    }

    /// <summary>Whether <paramref name="type"/>, or the type it is the nullable of, is a floating-point number.</summary>
    internal static bool IsFloatingPoint(Type type) =>
        (Nullable.GetUnderlyingType(type) ?? type) is var target
        && (target == typeof(double) || target == typeof(float) || target == typeof(decimal));
}
