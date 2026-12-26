using Nocturne.API.Models;
using Nocturne.API.Services.Health;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;

namespace Nocturne.API.Integration.Tests.Health;

/// <summary>An <see cref="IHealthSourceRule"/> that shows every record, for tests that are not about the sources.</summary>
internal sealed class NoHiddenSources : IHealthSourceRule
{
    public Task<HiddenSourceSpans> HiddenAsync(HealthMetric metric, DateTime? from, DateTime? to, CancellationToken ct = default) =>
        Task.FromResult(HiddenSourceSpans.None);

    public Task<HealthSourceList> ListAsync(HealthMetric metric, CancellationToken ct = default) =>
        Task.FromResult(new HealthSourceList { Sources = [] });
}
