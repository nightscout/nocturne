using Nocturne.Core.Models;

namespace Nocturne.API.Services.Glucose;

/// <summary>There is no forecast because the profile does not set <see cref="Missing"/>.</summary>
public sealed class NoForecastException(MissingTherapySetting missing, string message)
    : InvalidOperationException(message)
{
    public MissingTherapySetting Missing { get; } = missing;
}
