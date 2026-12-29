using Nocturne.API.Multitenancy;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="IOnlySite"/> with one answer.</summary>
internal sealed class FixedOnlySite(bool only) : IOnlySite
{
    public static readonly FixedOnlySite Yes = new(true);
    public static readonly FixedOnlySite No = new(false);

    public Task<bool> IsAsync(CancellationToken ct) => Task.FromResult(only);
}
