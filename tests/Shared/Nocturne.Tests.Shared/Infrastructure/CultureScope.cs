using System.Globalization;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>Runs the rest of a test under the named culture and restores the one before it.</summary>
public sealed class CultureScope : IDisposable
{
    private readonly CultureInfo _before = CultureInfo.CurrentCulture;

    public CultureScope(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

    public void Dispose() => CultureInfo.CurrentCulture = _before;
}
