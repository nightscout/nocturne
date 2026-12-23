using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>The supersession as <paramref name="repository"/> has it, with every rule's channels working.</summary>
internal sealed class StoredSupersession(IAlertRepository repository) : IAlertSupersessionReader
{
    /// <summary>A reader of one fixed supersession.</summary>
    public static IAlertSupersessionReader Of(AlertSupersession supersession) => new Fixed(supersession);

    public Task<AlertSupersession> ReadAsync(IEnumerable<Guid> opening, CancellationToken ct) =>
        repository.GetSupersessionAsync(ct);

    private sealed class Fixed(AlertSupersession supersession) : IAlertSupersessionReader
    {
        public Task<AlertSupersession> ReadAsync(IEnumerable<Guid> opening, CancellationToken ct) =>
            Task.FromResult(supersession);
    }
}
